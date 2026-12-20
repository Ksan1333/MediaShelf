//! ろくろ（画像から動画）を挽く。
//!
//! 焼成と同じ窯（`state.running`）を使い、同時に 1 つだけ動かす。1 つの仕事は画像いくつかで、
//! 画像ごとに「挽き上がりが N 本そろうか、試行の上限（N×3）に届くまで」挽く。
//!
//! - 温度の見張りと GPU のメモリの待ちは焼成と同じ（要る量はろくろの設定）
//! - 動きの指示が空の画像は、挽き始める前に Vision LLM に案を頼み、1 つ目を使う（焼成の後に自動で掛けたとき）。頼み終えたら LLM を降ろす
//! - 動画・最初と最後のコマを `videos\job-<id>\` に置き、見本のコマで判定して DB に記録する
//! - 続き（親の動画がある）は、挽けたら ComfyUI で前の動画とつないで、つないだ動画も残す

use std::{
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};

use kiln_core::{
    clip_gate::{self, Thumb},
    clips::{self, Clip, NewClip},
    comfy::{ComfyClient, ComfyError, NodeOutput},
    rokuro::{self, ClipParams, Size, Tier},
    settings::Settings,
    thermal::{ThermalConfig, ThermalGuard},
};
use serde::{Deserialize, Serialize};
use crate::host::AppHandle;

use crate::{
    AppState, progress,
    runner::{describe_failure, now_secs, spawn_heat_watch, thermal_config, vram_wait},
};

/// 動かす画像 1 枚。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RokuroItem {
    /// image（窯出し）・ref（作例）・file（手持ちのファイル）・clip（続き。画像は前の動画の最後のコマ）
    pub source_kind: String,
    #[serde(default)]
    pub source_id: Option<i64>,
    /// 画像のファイル（PNG・JPEG・WebP）
    pub source_path: String,
    /// 元のプロンプト（動きの案を頼むときに渡す）
    #[serde(default)]
    pub source_prompt: Option<String>,
    /// 続きのときの前の動画
    #[serde(default)]
    pub parent_clip_id: Option<i64>,
    /// 英語の動きのプロンプト。空なら Vision LLM の案の 1 つ目（なければ控えめな既定の動き）
    #[serde(default)]
    pub motion: String,
}

/// ろくろの仕事（キューの 1 件）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RokuroRequest {
    pub items: Vec<RokuroItem>,
    #[serde(default)]
    pub tier: Tier,
    /// コマ数（None なら段の既定）
    #[serde(default)]
    pub frames: Option<u32>,
    /// 1 枚につき、挽き上がりが何本そろうまで
    #[serde(default = "one")]
    pub count: u32,
    /// 決めたシード（None なら毎回変える）
    #[serde(default)]
    pub seed: Option<u64>,
    #[serde(default)]
    pub steps: Option<u32>,
    #[serde(default)]
    pub cfg: Option<f32>,
    /// 速く挽く（高画質の段だけ）
    #[serde(default)]
    pub fast: bool,
    /// ネガティブ（None なら設定の値）
    #[serde(default)]
    pub negative: Option<String>,
    /// 文だけから挽く（source_kind が text）ときの構図: landscape・portrait・square（None なら横長）
    #[serde(default)]
    pub orientation: Option<String>,
}

fn one() -> u32 {
    1
}

/// 画面への知らせ（rokuro-update）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RokuroUpdate {
    pub job_id: i64,
    /// preparing（準備）/ suggesting（動きの案）/ throwing（挽いている）/ joining（つないでいる）/ paused / notice / clip（1 本できた）/
    /// done / gave_up / cancelled / error
    pub phase: &'static str,
    /// 何枚目の画像か（0 から）と、全部で何枚か
    pub item: usize,
    pub items: usize,
    /// 今の画像の挽き上がり・試行
    pub shaped: u32,
    pub attempts: u32,
    pub count: u32,
    pub max_attempts: u32,
    /// 1 本の時間の目安（ミリ秒。覚えていれば）
    pub estimate_ms: Option<i64>,
    pub clip: Option<Clip>,
    pub message: Option<String>,
}

/// 今挽いている仕事の id（窯出しやろくろの画面が、開き直したときに知るため）。
static CURRENT: Mutex<Option<i64>> = Mutex::new(None);

/// 動きの指示がないときの、控えめな既定の動き。
pub const FALLBACK_MOTION: &str =
    "The camera slowly pushes in. Subtle natural movement, soft wind, gentle light changes.";

/// 動画の置き場（作業フォルダの videos）。
pub fn videos_dir(app: &AppHandle) -> PathBuf {
    app.state::<AppState>().work_dir().join("videos")
}

/// 仕事を始める（キューからも呼ぶ）。窯が使われていればエラー。
pub fn start(app: AppHandle, req: RokuroRequest, label: &str) -> Result<i64, String> {
    if req.items.is_empty() {
        return Err("動かす画像がありません".into());
    }
    if req.fast && !rokuro::supports_fast(req.tier) {
        return Err("高速は、高画質の段だけで使えます".into());
    }
    for item in &req.items {
        if item.source_kind == rokuro::TEXT_SOURCE {
            if !rokuro::supports_text(req.tier) {
                return Err("文から動画（txt2vid）は、試しと標準の段だけで作れます（高画質の段は画像が要ります）".into());
            }
            if item.motion.trim().is_empty() {
                return Err("どんな動画にするかを書いてください".into());
            }
            continue;
        }
        if !Path::new(&item.source_path).is_file() {
            return Err(format!("画像が見つかりません: {}", item.source_path));
        }
    }
    let state = app.state::<AppState>();
    if state.running.swap(true, Ordering::SeqCst) {
        return Err("すでに生成中です（動画も同じ GPU を使います）".into());
    }
    state.cancel.store(false, Ordering::SeqCst);
    let raw = serde_json::to_string(&req).unwrap_or_default();
    let job_id = match state.store.lock().unwrap().create_rokuro_job(label, &raw, now_secs()) {
        Ok(id) => id,
        Err(e) => {
            state.running.store(false, Ordering::SeqCst);
            return Err(e.to_string());
        }
    };
    *CURRENT.lock().unwrap() = Some(job_id);
    let handle = app.clone();
    crate::host::async_runtime::spawn(async move {
        let (status, message) = drive(&handle, &req, job_id).await;
        let state = handle.state::<AppState>();
        let _ = state
            .store
            .lock()
            .unwrap()
            .finish_rokuro_job(job_id, status, message.as_deref(), now_secs());
        *CURRENT.lock().unwrap() = None;
        state.running.store(false, Ordering::SeqCst);
        crate::queue::wake(&handle);
        let _ = handle.emit(
            "rokuro-update",
            RokuroUpdate {
                job_id,
                phase: status,
                item: req.items.len(),
                items: req.items.len(),
                shaped: 0,
                attempts: 0,
                count: req.count,
                max_attempts: rokuro::max_attempts(req.count),
                estimate_ms: None,
                clip: None,
                message,
            },
        );
    });
    Ok(job_id)
}

/// 予約の名前（「ろくろ 3 枚・標準」など）。
pub fn default_label(req: &RokuroRequest) -> String {
    let what = if req.items.iter().any(|i| i.parent_clip_id.is_some()) {
        "続きを作く".to_string()
    } else if req.items.iter().all(|i| i.source_kind == rokuro::TEXT_SOURCE) {
        format!("文から動画 {} 本", req.items.len() as u32 * req.count.max(1))
    } else {
        format!("動画 {} 枚", req.items.len())
    };
    format!("{what}・{}{}", req.tier.label(), if req.fast { "（速く）" } else { "" })
}

/// GPU のメモリ不足か。
fn is_oom(e: &ComfyError) -> bool {
    matches!(e, ComfyError::ExecutionFailed(m) if {
        let m = m.to_ascii_lowercase();
        m.contains("out of memory") || m.contains("allocation on device")
    })
}

/// つながらない・応答がない（続けても無駄）か。
fn is_down(e: &ComfyError) -> bool {
    matches!(e, ComfyError::Unreachable(_) | ComfyError::NotResponding(_) | ComfyError::Lost)
}

struct Emitter2<'a> {
    app: &'a AppHandle,
    job_id: i64,
    items: usize,
    count: u32,
}

impl Emitter2<'_> {
    #[allow(clippy::too_many_arguments)]
    fn send(
        &self,
        phase: &'static str,
        item: usize,
        shaped: u32,
        attempts: u32,
        estimate_ms: Option<i64>,
        clip: Option<Clip>,
        message: Option<String>,
    ) {
        let _ = self.app.emit(
            "rokuro-update",
            RokuroUpdate {
                job_id: self.job_id,
                phase,
                item,
                items: self.items,
                shaped,
                attempts,
                count: self.count,
                max_attempts: rokuro::max_attempts(self.count),
                estimate_ms,
                clip,
                message,
            },
        );
    }
}

/// 仕事を進める。返すのは（終わりの状態、ひとこと）。
async fn drive(app: &AppHandle, req: &RokuroRequest, job_id: i64) -> (&'static str, Option<String>) {
    let settings: Settings = app.state::<AppState>().store.lock().unwrap().settings().unwrap_or_default();
    let ev = Emitter2 { app, job_id, items: req.items.len(), count: req.count.max(1) };
    let client_id = progress::client_id("rokuro", job_id);
    let client = ComfyClient::new(&settings.comfy_url, client_id.clone());

    // 要るノードがあるか（拡張ノードを入れていない・ComfyUI が古い）
    ev.send("preparing", 0, 0, 0, None, None, None);
    // ComfyUI が動いていなければ、ここで起動して受け付けを始めるのを待つ（必要なときに起動する設定のとき）
    let cancelled = || app.state::<AppState>().cancel.load(Ordering::SeqCst);
    if let Err(e) = crate::comfy_demand::ensure_ready(app, std::time::Duration::from_secs(300), cancelled).await {
        return if cancelled() { ("cancelled", None) } else { ("error", Some(e)) };
    }
    let mut need: Vec<&str> = rokuro::required_nodes(req.tier).to_vec();
    if req.items.iter().any(|i| i.parent_clip_id.is_some()) {
        need.extend(rokuro::JOIN_NODES);
    }
    match client.missing_nodes(&need).await {
        Ok(missing) if !missing.is_empty() => {
            return (
                "error",
                Some(format!(
                    "ComfyUI に {} のノードがありません。生成の画面の img2vid のタブの「動画の準備をする」で入れてから（拡張ノードは ComfyUI の再起動も）動画にしてください",
                    missing.join("・")
                )),
            );
        }
        Ok(_) => {}
        Err(e) => return ("error", Some(format!("ComfyUI に接続できません: {e}"))),
    }
    // モデルのファイル（この PC の ComfyUI なら。OFF・ないものを先に知らせる）
    if let Some(root) = settings.models_root() {
        let mut files = rokuro::tier_files(req.tier);
        if req.fast {
            files.extend(rokuro::fast_files());
        }
        let missing: Vec<&str> = files
            .iter()
            .filter(|f| !root.join(f.folder).join(f.name).is_file())
            .map(|f| f.name)
            .collect();
        if !missing.is_empty() {
            return (
                "error",
                Some(format!(
                    "動画のモデル（{}）が ComfyUI の models にありません。生成の画面の img2vid のタブの「動画の準備をする」で入れるか、モデルの画面で ON にしてください",
                    missing.join("・")
                )),
            );
        }
    }

    // 動きの指示がない画像は、先に Vision LLM に案を頼む（動画のモデルを読む前に、まとめて）
    let mut items = req.items.clone();
    if items.iter().any(|i| i.motion.trim().is_empty()) {
        ev.send("suggesting", 0, 0, 0, None, None, Some("動きの指示を Vision LLM に頼んでいます".into()));
        for item in items.iter_mut().filter(|i| i.motion.trim().is_empty() && i.source_kind != rokuro::TEXT_SOURCE) {
            if cancelled() {
                return ("cancelled", None);
            }
            item.motion = match std::fs::read(&item.source_path) {
                Ok(bytes) if !settings.vision_model.trim().is_empty() => {
                    let png = kiln_core::export::decode(&bytes)
                        .ok()
                        .and_then(|img| kiln_core::export::encode_png(&img, &[]).ok())
                        .unwrap_or(bytes);
                    let _turn = crate::vram::llm(&settings).await;
                    kiln_core::llm::suggest_motions(
                        &settings.llm,
                        &settings.vision_model,
                        item.source_prompt.as_deref().unwrap_or(""),
                        &png,
                    )
                    .await
                    .ok()
                    .and_then(|v| v.into_iter().next())
                    .map(|m| m.motion)
                    .unwrap_or_else(|| FALLBACK_MOTION.to_string())
                }
                _ => FALLBACK_MOTION.to_string(),
            };
        }
    }

    // 温度の見張り
    let cfg = thermal_config(app, None, settings.thermal.clone());
    let guard = Arc::new(Mutex::new(
        ThermalGuard::new(cfg.clone())
            .unwrap_or_else(|_| ThermalGuard::new(ThermalConfig::default()).expect("既定値は常に正しい")),
    ));
    let stop = Arc::new(AtomicBool::new(false));
    spawn_heat_watch(app.clone(), client.clone(), guard.clone(), cfg, stop.clone());
    let watch = progress::Watch::start(app.clone(), &settings.comfy_url, &client_id, "rokuro-progress", job_id);
    // GPU のメモリはろくろの量で確かめる
    let mut vram_settings = settings.clone();
    vram_settings.min_vram_gb = settings.rokuro.min_vram_gb;
    let negative = req
        .negative
        .clone()
        .filter(|n| !n.trim().is_empty())
        .unwrap_or_else(|| settings.rokuro.negative_or_default());
    let dir = videos_dir(app).join(format!("job-{job_id}"));
    if let Err(e) = std::fs::create_dir_all(&dir) {
        stop.store(true, Ordering::SeqCst);
        return ("error", Some(format!("動画の置き場を作れません: {e}")));
    }

    let mut ctx = Ctx {
        app,
        ev: &ev,
        client: &client,
        settings: &settings,
        vram_settings: &vram_settings,
        guard: &guard,
        watch: &watch,
        req,
        negative: &negative,
        dir: &dir,
        job_id,
        serial: 0,
        total_attempts: 0,
    };
    let mut all_done = true;
    let mut outcome: Option<(&'static str, Option<String>)> = None;
    for (index, item) in items.iter().enumerate() {
        match ctx.throw_item(index, item).await {
            ItemEnd::Done => {}
            ItemEnd::GaveUp => all_done = false,
            ItemEnd::Cancelled => {
                outcome = Some(("cancelled", None));
                break;
            }
            ItemEnd::Stop(message) => {
                outcome = Some(("error", Some(message)));
                break;
            }
        }
    }
    stop.store(true, Ordering::SeqCst);
    drop(watch);
    outcome.unwrap_or(if all_done { ("done", None) } else { ("gave_up", None) })
}

enum ItemEnd {
    Done,
    GaveUp,
    Cancelled,
    /// 仕事ごと止める（ComfyUI につながらないなど）
    Stop(String),
}

struct Ctx<'a> {
    app: &'a AppHandle,
    ev: &'a Emitter2<'a>,
    client: &'a ComfyClient,
    settings: &'a Settings,
    vram_settings: &'a Settings,
    guard: &'a Arc<Mutex<ThermalGuard>>,
    watch: &'a progress::Watch,
    req: &'a RokuroRequest,
    negative: &'a str,
    dir: &'a Path,
    job_id: i64,
    /// この仕事で保存した動画の連番
    serial: u32,
    /// 進み具合の試行の番号（仕事の中で通し）
    total_attempts: u32,
}

impl Ctx<'_> {
    fn cancelled(&self) -> bool {
        self.app.state::<AppState>().cancel.load(Ordering::SeqCst)
    }

    /// 窯が熱い・GPU のメモリが足りない間は待つ。中止されたら false。
    async fn wait_ready(&self, index: usize, shaped: u32, attempts: u32, vram_tried: &mut bool) -> bool {
        loop {
            if self.cancelled() {
                return false;
            }
            if self.guard.lock().unwrap().is_blocked() {
                let message = self.guard.lock().unwrap().blocked_message();
                self.ev.send("paused", index, shaped, attempts, None, None, Some(message.into()));
                tokio::time::sleep(Duration::from_secs(3)).await;
                continue;
            }
            if let Some(message) = vram_wait(self.app, self.client, self.vram_settings, vram_tried).await {
                self.ev.send("paused", index, shaped, attempts, None, None, Some(message));
                tokio::time::sleep(Duration::from_secs(3)).await;
                continue;
            }
            return true;
        }
    }

    async fn throw_item(&mut self, index: usize, item: &RokuroItem) -> ItemEnd {
        let count = if item.parent_clip_id.is_some() { 1 } else { self.req.count.max(1) };
        let max_attempts = rokuro::max_attempts(count);
        // 文だけから挽く（txt2vid）: 画像を上げず、構図から大きさを決める
        let text_only = item.source_kind == rokuro::TEXT_SOURCE;
        let bytes = if text_only { Ok(Vec::new()) } else { std::fs::read(&item.source_path) };
        let bytes = match bytes {
            Ok(b) => b,
            Err(e) => {
                self.ev.send("notice", index, 0, 0, None, None, Some(format!("画像を読めません（{e}）。この画像は飛ばします")));
                return ItemEnd::GaveUp;
            }
        };
        let dims = kiln_core::export::decode(&bytes)
            .map(|img| (img.width(), img.height()))
            .unwrap_or((0, 0));
        // 続きは前の動画と同じ大きさにする
        let parent: Option<Clip> = item
            .parent_clip_id
            .and_then(|id| self.app.state::<AppState>().store.lock().unwrap().clip(id).ok().flatten());
        let size = match &parent {
            Some(p) => Size { width: p.width, height: p.height },
            None if text_only => rokuro::size_for(self.req.tier, self.req.orientation.as_deref().unwrap_or("landscape")),
            None => rokuro::pick_size(self.req.tier, dims.0, dims.1),
        };
        let (image_name, source_thumb) = if text_only {
            (String::new(), None)
        } else {
            let Some((png, _, _)) = rokuro::prepare_image(&bytes, size) else {
                self.ev.send("notice", index, 0, 0, None, None, Some("画像を読めません。この画像は飛ばします".into()));
                return ItemEnd::GaveUp;
            };
            let source_thumb = Thumb::from_bytes(&png);
            let upload_name = format!("job-{}-{}.png", self.job_id, index);
            match self.client.upload_image(png, &upload_name, "kiln-rokuro").await {
                Ok(n) => (n, source_thumb),
                Err(e) => return ItemEnd::Stop(format!("画像を ComfyUI に渡せません: {e}")),
            }
        };
        let spec = self.req.tier.spec();
        let frames = rokuro::normalize_frames(self.req.tier, self.req.frames.unwrap_or(spec.frames));
        let estimate = self
            .app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .clip_time_estimate(self.req.tier.key(), size.width, size.height, frames, self.req.fast)
            .ok()
            .flatten();

        let (mut shaped, mut attempts, mut fails_in_row) = (0u32, 0u32, 0u32);
        let mut vram_tried = false;
        let mut last_failure: Option<String> = None;
        while shaped < count && attempts < max_attempts {
            if !self.wait_ready(index, shaped, attempts, &mut vram_tried).await {
                return ItemEnd::Cancelled;
            }
            let seed = match self.req.seed {
                Some(s) => s.wrapping_add(u64::from(attempts)),
                None => random_seed(),
            };
            let mut p = ClipParams::for_tier(self.req.tier, image_name.clone(), item.motion.clone(), size, seed);
            p.frames = frames;
            p.negative = self.negative.to_string();
            p.fast = self.req.fast;
            if let Some(s) = self.req.steps.filter(|s| (1..=100).contains(s)) {
                p.steps = s;
            }
            if let Some(c) = self.req.cfg.filter(|c| (0.0..=30.0).contains(c)) {
                p.cfg = c;
            }
            p.filename_prefix = format!("kiln-rokuro/job-{}", self.job_id);
            let graph = rokuro::build_clip_graph(&p);
            self.ev.send("throwing", index, shaped, attempts, estimate, None, None);
            self.watch.begin(self.total_attempts, &graph);
            self.total_attempts += 1;
            attempts += 1;
            let turn = crate::vram::comfy(self.settings, crate::vram::Owner::Video).await;
            let started = Instant::now();
            let result = self
                .client
                .run_collect(&graph, Duration::from_millis(1500), Duration::from_secs(3 * 3600), |id| {
                    self.watch.queued(id)
                })
                .await;
            let elapsed_ms = started.elapsed().as_millis() as i64;
            // 生成が終わったら、すぐ番を手放す（持ったままだと、下の join が同じ番を待って止まる）
            drop(turn);
            let outputs = match result {
                Ok((_, outputs)) => outputs,
                Err(e) => {
                    if self.cancelled() {
                        return ItemEnd::Cancelled;
                    }
                    // 温度の緊急停止で中断した 1 本は、失敗に数えない（冷めたら作り直す）
                    if self.guard.lock().unwrap().is_blocked() {
                        attempts -= 1;
                        continue;
                    }
                    if is_down(&e) {
                        return ItemEnd::Stop(format!("ComfyUI に届きません: {e}"));
                    }
                    let (text, fatal) = describe_failure(&e);
                    let oom = is_oom(&e);
                    let message = if oom {
                        format!(
                            "GPU のメモリが足りませんでした（失敗にしました）。段を下げる（{}）か、長さを短くしてみてください",
                            match self.req.tier {
                                Tier::High => "標準",
                                _ => "試し",
                            }
                        )
                    } else {
                        text.clone()
                    };
                    self.record_failed(item, &p, size, frames, &message, elapsed_ms);
                    fails_in_row += 1;
                    let same = last_failure.as_deref() == Some(text.as_str());
                    last_failure = Some(text);
                    if fatal || fails_in_row >= 2 || same {
                        self.ev.send(
                            "notice",
                            index,
                            shaped,
                            attempts,
                            None,
                            None,
                            Some(format!("{message}。続けて失敗したので、この画像は止めました")),
                        );
                        return ItemEnd::GaveUp;
                    }
                    self.ev.send("notice", index, shaped, attempts, None, None, Some(message));
                    continue;
                }
            };
            fails_in_row = 0;
            last_failure = None;
            match self.save_clip(item, &p, size, frames, &outputs, source_thumb.as_ref(), elapsed_ms, parent.as_ref()).await {
                Ok(clip) => {
                    let ok = clip.verdict == clips::SHAPED;
                    if ok {
                        shaped += 1;
                    }
                    self.ev.send("clip", index, shaped, attempts, estimate, Some(clip.clone()), None);
                    // 続きは、挽き上がったら前の動画とつなぐ
                    if ok {
                        if let Some(prev) = &parent {
                            self.ev.send("joining", index, shaped, attempts, None, None, None);
                            match self.join(prev, &clip).await {
                                Ok(joined) => self.ev.send("clip", index, shaped, attempts, None, Some(joined), None),
                                Err(m) => self.ev.send(
                                    "notice",
                                    index,
                                    shaped,
                                    attempts,
                                    None,
                                    None,
                                    Some(format!("前の動画とつなげませんでした（続きの動画は残してあります）: {m}")),
                                ),
                            }
                        }
                    }
                }
                Err(m) => {
                    self.ev.send("notice", index, shaped, attempts, None, None, Some(m));
                }
            }
        }
        if shaped >= count { ItemEnd::Done } else { ItemEnd::GaveUp }
    }

    fn record_failed(&self, item: &RokuroItem, p: &ClipParams, size: Size, frames: u32, message: &str, elapsed_ms: i64) {
        let c = NewClip {
            job_id: Some(self.job_id),
            source_kind: item.source_kind.clone(),
            source_id: item.source_id,
            source_path: Some(item.source_path.clone()).filter(|p| !p.is_empty()),
            parent_clip_id: item.parent_clip_id,
            path: String::new(),
            width: size.width,
            height: size.height,
            frames,
            fps: p.fps,
            tier: p.tier.key().into(),
            model: Some(model_name(p.tier)),
            motion: p.motion.clone(),
            negative: Some(p.negative.clone()),
            seed: Some(p.seed),
            steps: Some(p.steps),
            cfg: Some(p.cfg),
            fast: p.fast,
            segments: 1,
            verdict: clips::FAILED.into(),
            reasons: vec![message.to_string()],
            elapsed_ms: Some(elapsed_ms),
            created_at: now_secs(),
            ..Default::default()
        };
        let _ = self.app.state::<AppState>().store.lock().unwrap().add_clip(&c);
    }

    /// 動画と見本のコマを受け取り、判定して保存する。
    #[allow(clippy::too_many_arguments)]
    async fn save_clip(
        &mut self,
        item: &RokuroItem,
        p: &ClipParams,
        size: Size,
        frames: u32,
        outputs: &[NodeOutput],
        source: Option<&Thumb>,
        elapsed_ms: i64,
        parent: Option<&Clip>,
    ) -> Result<Clip, String> {
        let video = outputs
            .iter()
            .find(|o| o.node == rokuro::SAVE_NODE)
            .ok_or("ComfyUI から動画が返りませんでした")?;
        let bytes = self.client.fetch_image(&video.file).await.map_err(|e| format!("動画を受け取れません: {e}"))?;
        let mut samples: Vec<(usize, Vec<u8>)> = Vec::new();
        for o in outputs {
            if let Some(i) = o.node.strip_prefix(rokuro::PREVIEW_PREFIX).and_then(|n| n.parse::<usize>().ok()) {
                if let Ok(b) = self.client.fetch_image(&o.file).await {
                    samples.push((i, b));
                }
            }
        }
        samples.sort_by_key(|(i, _)| *i);
        let thumbs: Vec<Thumb> = samples.iter().filter_map(|(_, b)| Thumb::from_bytes(b)).collect();
        let metrics = clip_gate::measure(&thumbs, source);
        let reasons = if thumbs.len() >= 2 {
            clip_gate::evaluate(&metrics, &self.settings.rokuro.gate)
        } else {
            Vec::new()
        };
        self.serial += 1;
        let n = self.serial;
        let path = self.dir.join(format!("{n}.mp4"));
        std::fs::write(&path, &bytes).map_err(|e| format!("動画を保存できません: {e}"))?;
        let first = samples.first().map(|(_, b)| b.clone());
        let last = samples.last().map(|(_, b)| b.clone());
        let thumb_path = first.and_then(|b| {
            let p = self.dir.join(format!("{n}-first.png"));
            std::fs::write(&p, b).ok().map(|_| p)
        });
        let last_path = last.and_then(|b| {
            let p = self.dir.join(format!("{n}-last.png"));
            std::fs::write(&p, b).ok().map(|_| p)
        });
        let c = NewClip {
            job_id: Some(self.job_id),
            source_kind: item.source_kind.clone(),
            source_id: item.source_id,
            source_path: Some(item.source_path.clone()).filter(|p| !p.is_empty()),
            parent_clip_id: parent.map(|p| p.id),
            path: path.display().to_string(),
            thumb_path: thumb_path.map(|p| p.display().to_string()),
            last_frame_path: last_path.map(|p| p.display().to_string()),
            width: size.width,
            height: size.height,
            frames,
            fps: p.fps,
            tier: p.tier.key().into(),
            model: Some(model_name(p.tier)),
            motion: p.motion.clone(),
            negative: Some(p.negative.clone()),
            seed: Some(p.seed),
            steps: Some(if p.fast { rokuro::FAST_STEPS } else { p.steps }),
            cfg: Some(if p.fast { rokuro::FAST_CFG } else { p.cfg }),
            fast: p.fast,
            segments: 1,
            verdict: if reasons.is_empty() { clips::SHAPED } else { clips::SLUMPED }.into(),
            reasons: reasons.iter().map(|r| r.label().to_string()).collect(),
            metrics: serde_json::to_string(&metrics).ok(),
            elapsed_ms: Some(elapsed_ms),
            created_at: now_secs(),
        };
        let store = self.app.state::<AppState>();
        let store = store.store.lock().unwrap();
        let id = store.add_clip(&c).map_err(|e| e.to_string())?;
        store.clip(id).map_err(|e| e.to_string())?.ok_or_else(|| "記録が見つかりません".into())
    }

    /// 前の動画と続きをつなぐ。
    async fn join(&mut self, prev: &Clip, next: &Clip) -> Result<Clip, String> {
        let client = self.client;
        let upload = async |path: &str, name: String| -> Result<String, String> {
            let bytes = std::fs::read(path).map_err(|e| format!("動画を読めません: {e}"))?;
            client
                .upload_file(bytes, &name, "kiln-rokuro", "video/mp4")
                .await
                .map_err(|e| e.to_string())
        };
        let prev_name = upload(&prev.path, format!("join-{}-a.mp4", next.id)).await?;
        let next_name = upload(&next.path, format!("join-{}-b.mp4", next.id)).await?;
        let graph = rokuro::build_join_graph(&prev_name, &next_name, next.frames, &format!("kiln-rokuro/job-{}-join", self.job_id));
        let _turn = crate::vram::comfy(&self.settings, crate::vram::Owner::Video).await;
        let (_, outputs) = self
            .client
            .run_collect(&graph, Duration::from_millis(1000), Duration::from_secs(1800), |_| {})
            .await
            .map_err(|e| e.to_string())?;
        let video = outputs
            .iter()
            .find(|o| o.node == rokuro::SAVE_NODE)
            .ok_or("つないだ動画が返りませんでした")?;
        let bytes = self.client.fetch_image(&video.file).await.map_err(|e| e.to_string())?;
        self.serial += 1;
        let path = self.dir.join(format!("{}-joined.mp4", self.serial));
        std::fs::write(&path, &bytes).map_err(|e| format!("動画を保存できません: {e}"))?;
        let c = NewClip {
            job_id: Some(self.job_id),
            source_kind: "join".into(),
            source_id: Some(next.id),
            source_path: prev.source_path.clone(),
            parent_clip_id: Some(prev.id),
            path: path.display().to_string(),
            thumb_path: prev.thumb_path.clone(),
            last_frame_path: next.last_frame_path.clone(),
            width: prev.width,
            height: prev.height,
            frames: prev.frames + next.frames.saturating_sub(1),
            fps: prev.fps,
            tier: next.tier.clone(),
            model: next.model.clone(),
            motion: next.motion.clone(),
            negative: next.negative.clone(),
            seed: next.seed.map(|s| s as u64),
            steps: next.steps,
            cfg: next.cfg.map(|c| c as f32),
            fast: next.fast,
            segments: prev.segments + 1,
            verdict: clips::SHAPED.into(),
            reasons: Vec::new(),
            metrics: None,
            elapsed_ms: None,
            created_at: now_secs(),
        };
        let state = self.app.state::<AppState>();
        let store = state.store.lock().unwrap();
        let id = store.add_clip(&c).map_err(|e| e.to_string())?;
        store.clip(id).map_err(|e| e.to_string())?.ok_or_else(|| "記録が見つかりません".into())
    }
}

fn model_name(tier: Tier) -> String {
    match tier.family() {
        rokuro::Family::Ti2v5b => rokuro::TI2V_5B.name.into(),
        rokuro::Family::I2vA14bGguf => "Wan2.2-I2V-A14B-Q4_K_M.gguf".into(),
    }
}

fn random_seed() -> u64 {
    let nanos = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(1);
    let mut next = crate::runner::rng(nanos);
    next() >> 1
}

/// 続きを挽けるか（つないだ本数が上限に届いていない）。届いていれば理由。
pub fn continue_block(clip: &Clip) -> Option<String> {
    if clip.verdict == clips::FAILED || clip.path.is_empty() {
        return Some("失敗した動画からは続きを作けません".into());
    }
    if clip.segments > rokuro::MAX_CONTINUES {
        return Some(format!("続きは {} 回（約 20 秒）までです", rokuro::MAX_CONTINUES));
    }
    match &clip.last_frame_path {
        Some(p) if Path::new(p).is_file() => None,
        _ => Some("最後のコマの画像が見つかりません".into()),
    }
}

/// 動画の続きを挽く依頼（最後のコマから。段・長さ・動きは前のまま、`motion` で直せる）。
pub fn continue_request(clip: &Clip, motion: Option<String>) -> Result<RokuroRequest, String> {
    if let Some(why) = continue_block(clip) {
        return Err(why);
    }
    let tier = Tier::from_key(&clip.tier).unwrap_or_default();
    Ok(RokuroRequest {
        items: vec![RokuroItem {
            source_kind: "clip".into(),
            source_id: Some(clip.id),
            source_path: clip.last_frame_path.clone().unwrap_or_default(),
            source_prompt: None,
            parent_clip_id: Some(clip.id),
            motion: motion.filter(|m| !m.trim().is_empty()).unwrap_or_else(|| clip.motion.clone()),
        }],
        tier,
        frames: Some(clip.frames.min(tier.spec().frames)),
        count: 1,
        seed: None,
        steps: None,
        cfg: None,
        fast: clip.fast,
        negative: clip.negative.clone(),
        orientation: None,
    })
}

/// 同じ設定で挽き直す依頼（元の画像から。シードは変える）。
pub fn rethrow_request(clip: &Clip) -> Result<RokuroRequest, String> {
    let tier = Tier::from_key(&clip.tier).unwrap_or_default();
    // 文だけから挽いたものは、同じ文・同じ構図で
    if clip.source_kind == rokuro::TEXT_SOURCE {
        let orientation = if clip.width > clip.height {
            "landscape"
        } else if clip.width < clip.height {
            "portrait"
        } else {
            "square"
        };
        return Ok(RokuroRequest {
            items: vec![RokuroItem {
                source_kind: rokuro::TEXT_SOURCE.into(),
                source_id: None,
                source_path: String::new(),
                source_prompt: None,
                parent_clip_id: None,
                motion: clip.motion.clone(),
            }],
            tier,
            frames: Some(clip.frames),
            count: 1,
            seed: None,
            steps: clip.steps,
            cfg: clip.cfg.map(|c| c as f32),
            fast: false,
            negative: clip.negative.clone(),
            orientation: Some(orientation.into()),
        });
    }
    let path = clip.source_path.clone().ok_or("元の画像が分かりません")?;
    if !Path::new(&path).is_file() {
        return Err(format!("元の画像が見つかりません: {path}"));
    }
    let tier = Tier::from_key(&clip.tier).unwrap_or_default();
    let (kind, id) = if clip.source_kind == "join" {
        ("file".to_string(), None)
    } else {
        (clip.source_kind.clone(), clip.source_id)
    };
    Ok(RokuroRequest {
        items: vec![RokuroItem {
            source_kind: kind,
            source_id: id,
            source_path: path,
            source_prompt: None,
            parent_clip_id: None,
            motion: clip.motion.clone(),
        }],
        tier,
        frames: Some(clip.frames),
        count: 1,
        seed: None,
        steps: clip.steps.filter(|_| !clip.fast),
        cfg: clip.cfg.map(|c| c as f32).filter(|_| !clip.fast),
        fast: clip.fast,
        negative: clip.negative.clone(),
        orientation: None,
    })
}
