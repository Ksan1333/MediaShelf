//! 目標枚数モードの実行ループ。
//!
//! 焼き上がりが目標枚数そろうか、試行の上限に達するか、中止されるまで1枚ずつ焼く。
//! 別のタスクで GPU 温度を見張り、熱くなれば投入を止め、危険な温度なら実行中の生成も中断する。

use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use kiln_core::{
    comfy::{ComfyClient, ComfyError},
    crack,
    gate::{self, Evidence, GateConfig, Reason, Verdict},
    run::{RunStatus, TargetRun},
    store::{Counts, NewImage},
    template,
    thermal::{ThermalAction, ThermalConfig, ThermalGuard, ThermalState},
    workflow::{GenParams, ModelKind, TaggerOptions, Workflow},
};
use kiln_core::{models, parts};
use serde::{Deserialize, Serialize};
use crate::host::AppHandle;

use crate::{AppState, gpu::GpuReading, gpu_proc, progress};
use kiln_core::settings::Settings;

pub fn now_secs() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

#[derive(Debug, Clone, Copy, Default, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum GatePreset {
    Strict,
    #[default]
    Standard,
    Lenient,
}

impl GatePreset {
    /// 「標準」は設定画面の基準値をそのまま使い、厳しめ・ゆるめはそこから一定量ずらす。
    fn config(self, base: &GateConfig) -> GateConfig {
        let clamp = |v: f32| v.clamp(0.0, 1.0);
        match self {
            GatePreset::Standard => base.clone(),
            GatePreset::Strict => GateConfig {
                min_match_rate: clamp(base.min_match_rate + 0.1),
                max_broken_score: clamp(base.max_broken_score - 0.1),
                ..base.clone()
            },
            GatePreset::Lenient => GateConfig {
                min_match_rate: clamp(base.min_match_rate - 0.1),
                max_broken_score: clamp(base.max_broken_score + 0.15),
                ..base.clone()
            },
        }
    }
}

/// ワイルドカード用の乱数（splitmix64）。シードから決まるので再現できる。
/// LoRA の名前を、フォルダーと拡張子を除いた短い名前にする（お知らせ用）

pub(crate) fn rng(seed: u64) -> impl FnMut() -> u64 {
    let mut s = seed;
    move || {
        s = s.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = s;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^ (z >> 31)
    }
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RunRequest {
    pub base_url: String,
    /// シードは毎回払い出すので、ここに入っている値は使わない
    pub params: GenParams,
    pub target: u32,
    pub max_attempts: Option<u32>,
    #[serde(default)]
    pub gate: GatePreset,
    #[serde(default)]
    pub key_tags: Vec<String>,
    /// None のときは設定画面の値、それもなければ GPU の減速温度から決める
    pub thermal: Option<ThermalConfig>,
    /// テンプレート変数 `{名前}` の値
    #[serde(default)]
    pub variables: HashMap<String, String>,
    /// 指定すると毎回このシードで焼く（「同じ設定で再生成」用）
    #[serde(default)]
    pub fixed_seed: Option<u64>,
    /// 読み込んだ自作ワークフローの id（None なら同梱の標準 txt2img）
    #[serde(default)]
    pub workflow_id: Option<i64>,
    /// 焼き上がった画像を、そのつど設定の「後処理」のアップスケールモデル・倍率で大きくする（窯出しの「アップスケール」と同じ）
    #[serde(default)]
    pub upscale: bool,
    /// 焼き終えたら、焼き上がりをろくろの予約に入れる（焼成の途中には挟まない）
    #[serde(default)]
    pub rokuro: Option<AfterFire>,
    /// 夜なべ: 1 枚ごとに LoRA・強さ・言葉の組み合わせを変えて焼き、組み合わせを画像に残す
    #[serde(default)]
    pub explore: Option<kiln_core::explore::Explore>,
    /// ほかのアプリ（Deneb など）の依頼。できた画像は窯出しに入れず、別の場所に置く
    #[serde(default)]
    pub app: Option<AppJob>,
}

/// 頼んだアプリの名前と、受け付けの番号（英数字）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct AppJob {
    pub name: String,
    pub job: String,
}

impl AppJob {
    /// フォルダの名前に使うので、決まった形だけを通す
    pub fn check(&self) -> Result<(), String> {
        let name = self.name.trim();
        if self.job.is_empty() || self.job.len() > 64 || !self.job.bytes().all(|b| b.is_ascii_alphanumeric()) {
            return Err("受け付けの番号が正しくありません".into());
        }
        if name.is_empty() || name.len() > 40 || !name.bytes().all(|b| b.is_ascii_alphanumeric() || b == b' ' || b == b'-' || b == b'_') {
            return Err("アプリの名前は、英数字・空白・-・_ で 40 文字までにしてください".into());
        }
        Ok(())
    }
}

/// 7 日たったほかのアプリの依頼を、画像ごと消す（記録にあるファイルだけ。空になったフォルダも）。
pub fn forget_app_jobs(store: &kiln_core::store::Store) {
    for path in store.forget_app_jobs(now_secs() - kiln_core::store::APP_KEEP_SECS).unwrap_or_default() {
        let path = Path::new(&path);
        let _ = std::fs::remove_file(path);
        if let Some(dir) = path.parent() {
            let _ = std::fs::remove_dir(dir); // 空のときだけ消える
        }
    }
}

/// 焼成の後に自動でろくろに掛ける設定。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AfterFire {
    #[serde(default)]
    pub tier: kiln_core::rokuro::Tier,
    #[serde(default = "one_clip")]
    pub count: u32,
    /// すべての画像に同じ動き（テンプレート）。空なら画像ごとに Vision LLM の案の 1 つ目
    #[serde(default)]
    pub motion: String,
    #[serde(default)]
    pub fast: bool,
}

fn one_clip() -> u32 {
    1
}

/// 焼き終えたあと、焼き上がりをろくろの予約に入れる。入れたらキューの id。
fn enqueue_after_fire(app: &AppHandle, after: &AfterFire, run_id: i64) -> Option<i64> {
    let state = app.state::<AppState>();
    let store = state.store.lock().unwrap();
    let images = store.fired_images_of_run(run_id).ok()?;
    if images.is_empty() {
        return None;
    }
    let req = crate::rokuro::RokuroRequest {
        items: images
            .into_iter()
            .map(|(id, path, positive)| crate::rokuro::RokuroItem {
                source_kind: "image".into(),
                source_id: Some(id),
                source_path: path,
                source_prompt: Some(positive),
                parent_clip_id: None,
                motion: after.motion.trim().to_string(),
            })
            .collect(),
        tier: after.tier,
        frames: None,
        count: after.count.clamp(1, 10),
        seed: None,
        steps: None,
        cfg: None,
        fast: after.fast && kiln_core::rokuro::supports_fast(after.tier),
        negative: None,
        orientation: None,
    };
    let label = format!("生成 {run_id} の採用を{}", crate::rokuro::default_label(&req));
    let raw = serde_json::to_string(&req).ok()?;
    store.enqueue_kind("rokuro", &label, req.items.len() as u32, &raw, None, now_secs()).ok()
}

/// 焼き上がった 1 枚のアップスケールの知らせ（run-upscale）
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpscaleUpdate {
    pub run_id: i64,
    pub id: i64,
    /// "start"・"done"・"error"
    pub state: &'static str,
    /// アップスケールした画像（done のとき）
    pub path: Option<String>,
    pub message: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct LastImage {
    pub id: i64,
    pub path: String,
    pub verdict: String,
    pub reasons: Vec<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RunUpdate {
    pub run_id: i64,
    /// firing / paused / notice（お知らせのみ） / done / gave_up / cancelled / error
    pub phase: &'static str,
    pub fired: u32,
    pub cracked: u32,
    pub bisque: u32,
    pub target: u32,
    pub max_attempts: u32,
    pub last: Option<LastImage>,
    pub message: Option<String>,
    /// もとの画像から焼いている（img2img）。焼成の画面のタブの印をどちらに出すかに使う
    pub img2img: bool,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct HeatUpdate {
    pub reading: GpuReading,
    pub state: ThermalState,
    pub config: ThermalConfig,
}

/// 焼き上がった 1 枚をアップスケールし、画面に知らせる（run-upscale）。
/// 続けてよければ true。アップスケールモデルがないなど、失敗したら false（この焼成ではもうしない）。
async fn upscale_fired(
    app: &AppHandle,
    client: &ComfyClient,
    settings: &Settings,
    guard: &Arc<Mutex<ThermalGuard>>,
    run_id: i64,
    id: i64,
    path: &str,
) -> bool {
    let send = |state: &'static str, path: Option<String>, message: Option<String>| {
        let _ = app.emit(
            "run-upscale",
            UpscaleUpdate {
                run_id,
                id,
                state,
                path,
                message,
            },
        );
    };
    if app.state::<AppState>().cancel.load(Ordering::SeqCst) {
        return true;
    }
    if guard.lock().unwrap().is_blocked() {
        send(
            "error",
            None,
            Some("GPU が熱いため、この 1 枚はアップスケールしませんでした（生成結果で、あとからできます）".into()),
        );
        return true;
    }
    send("start", None, None);
    match crate::postproc::upscale_saved(app, client, settings, id, path).await {
        Ok(out) => {
            send("done", Some(out), None);
            true
        }
        Err(e) => {
            send("error", None, Some(e));
            false
        }
    }
}

fn update(
    run_id: i64,
    run: &TargetRun,
    phase: &'static str,
    last: Option<LastImage>,
    message: Option<String>,
) -> RunUpdate {
    RunUpdate {
        run_id,
        phase,
        fired: run.fired,
        cracked: run.cracked,
        bisque: run.bisque,
        target: run.target,
        max_attempts: run.max_attempts,
        last,
        message,
        img2img: false,
    }
}

/// 焼成を始め、実行ループを裏で動かす。戻り値は run_id。
pub fn start(app: AppHandle, mut req: RunRequest) -> Result<i64, String> {
    let state = app.state::<AppState>();
    let wf = load_workflow(&app, req.workflow_id)?;
    check_init_image(&wf, &req.params)?;
    req.params.kind = check_model_parts(&app, &wf, &req.params)?;
    if let Some(a) = &req.app {
        a.check()?;
        (req.upscale, req.rokuro, req.explore) = (false, None, None);
    }
    if state.running.swap(true, Ordering::SeqCst) {
        return Err("すでに生成中です".into());
    }
    state.cancel.store(false, Ordering::SeqCst);

    let seed0 = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(1);
    let run = TargetRun::new(req.target, req.max_attempts, seed0);
    let run_id = match state.store.lock().unwrap().create_run(
        &req.params.positive,
        run.target,
        run.max_attempts,
        now_secs(),
    ) {
        Ok(id) => id,
        Err(e) => {
            state.running.store(false, Ordering::SeqCst);
            return Err(e.to_string());
        }
    };
    if let Some(a) = &req.app {
        let _ = state.store.lock().unwrap().note_app_job(&a.job, Some(run_id), None);
    }

    let handle = app.clone();
    crate::host::async_runtime::spawn(async move {
        drive(handle.clone(), req, wf, run, run_id).await;
        handle
            .state::<AppState>()
            .running
            .store(false, Ordering::SeqCst);
        // 予約の次を始められるよう、キューの見張り役を起こす
        crate::queue::wake(&handle);
    });
    Ok(run_id)
}

/// 選んだモデルのファイルに、テキストエンコーダー（CLIP）・VAE が入っているかを確かめる。入っていなくて、別に読み込むもの
/// （焼成の画面の「別に読み込むもの」）も選んでいなければ焼かない（ComfyUI に送ると、1 枚ごとに同じ失敗を繰り返すため）。
/// ファイルがこの PC にない（別の PC の ComfyUI・OFF にした）・safetensors でない・モデルを読むノードのないワークフローでは確かめない。
/// モデルに要る版より ComfyUI が古いときも焼かない。戻り値は、組み立て方を変えるモデルの種類。
pub(crate) fn check_model_parts(app: &AppHandle, wf: &Workflow, params: &GenParams) -> Result<ModelKind, String> {
    let (Some(_), Some(ckpt)) = (wf.checkpoint_node(), params.checkpoint.as_deref().filter(|c| !c.trim().is_empty())) else {
        return Ok(ModelKind::Standard);
    };
    let settings = app.state::<AppState>().store.lock().unwrap().settings().unwrap_or_default();
    let Some(root) = settings.models_root() else {
        return Ok(ModelKind::Standard);
    };
    let file = root.join("checkpoints").join(ckpt);
    let Some(contents) = parts::inspect(&file) else {
        return Ok(ModelKind::Standard);
    };
    let base = models::read_sidecar(&file).map(|s| s.base_model);
    let family = parts::family_of(&contents, base.as_deref(), ckpt);
    let have = root.parent().and_then(crate::comfy_setup::version_at);
    if let Some(need) = family.and_then(|f| f.min_comfy).filter(|need| parts::too_old(have.as_deref(), Some(need))) {
        return Err(format!("このモデルには ComfyUI の更新が要ります（今は {}、要るのは {need} 以上）。生成の画面の「モデル」の下から更新できます", have.unwrap_or_default()));
    }
    let missing = parts::missing(&contents, params.parts.as_ref());
    if missing.is_empty() {
        return Ok(ModelKind::of(&contents, family, ckpt));
    }
    Err(parts::missing_message(ckpt, family, &missing))
}

/// ComfyUI の失敗を、焼成の画面に出す文にする（原因が分かれば日本語の説明を先に。ComfyUI の文は 1 行目だけ）。
/// 2 つ目は、何度焼いても同じになる失敗か。
/// models からの場所が同じファイルか（区切りの \ と /、大文字・小文字の違いは同じとみなす。Windows のファイル名と同じ）
pub(crate) fn same_model_file(a: &str, b: &str) -> bool {
    let key = |s: &str| s.trim().replace('/', "\\").to_lowercase();
    key(a) == key(b)
}

pub(crate) fn describe_failure(e: &ComfyError) -> (String, bool) {
    let text = e.to_string();
    let first = text.lines().next().unwrap_or_default().trim().to_string();
    match e {
        ComfyError::ExecutionFailed(m) => match kiln_core::comfy::explain_failure(m) {
            Some(h) => (format!("{}（ComfyUI: {first}）", h.text), h.fatal),
            None => (first, false),
        },
        _ => (first, false),
    }
}

/// img2img のもとの画像として使える形式なら、上げるときの拡張子。
pub(crate) fn init_image_ext(path: &Path) -> Option<&'static str> {
    match path.extension()?.to_str()?.to_ascii_lowercase().as_str() {
        "png" => Some("png"),
        "jpg" | "jpeg" => Some("jpg"),
        "webp" => Some("webp"),
        _ => None,
    }
}

/// img2img のもとの画像を、焼き始める前に確かめる（ファイルがない・使えない形式・このワークフローではできない）。
pub(crate) fn check_init_image(wf: &Workflow, params: &GenParams) -> Result<(), String> {
    let Some(init) = &params.init_image else {
        return Ok(());
    };
    let path = Path::new(&init.path);
    if init_image_ext(path).is_none() {
        return Err("img2img のもとの画像は PNG・JPEG・WebP のファイルにしてください".into());
    }
    if !path.is_file() {
        return Err(format!(
            "img2img のもとの画像が見つかりません（消すか移した可能性があります）: {}",
            init.path
        ));
    }
    if wf.img2img_vae().is_none() {
        return Err("このワークフローでは img2img ができません（もとの画像を潜在に変える VAE が見つかりません）。同梱の標準ワークフローに戻すか、VAEDecode のあるワークフローを使ってください".into());
    }
    Ok(())
}

/// img2img のもとの画像を ComfyUI の input フォルダ（kiln）に上げ、上げた名前を覚える（焼成の最初に 1 回だけ）。
/// ファイルの名前は中身のハッシュなので、同じ画像を何度上げても 1 つのファイルになる。`cache` はもとの画像のパス → 上げた名前。
pub(crate) async fn upload_init_image(
    client: &ComfyClient,
    params: &mut GenParams,
    cache: &mut HashMap<String, String>,
) -> Result<(), String> {
    let Some(init) = params.init_image.as_mut() else {
        return Ok(());
    };
    if init.uploaded.is_some() {
        return Ok(());
    }
    if let Some(name) = cache.get(&init.path) {
        init.uploaded = Some(name.clone());
        return Ok(());
    }
    let path = PathBuf::from(&init.path);
    let ext = init_image_ext(&path).ok_or("img2img のもとの画像は PNG・JPEG・WebP のファイルにしてください")?;
    let read = path.clone();
    let bytes = crate::host::async_runtime::spawn_blocking(move || std::fs::read(read))
        .await
        .map_err(|e| e.to_string())?
        .map_err(|e| format!("img2img のもとの画像を読めません（{}）: {e}", init.path))?;
    use sha2::{Digest, Sha256};
    let hash: String = Sha256::digest(&bytes)[..8].iter().map(|b| format!("{b:02x}")).collect();
    let name = client
        .upload_image(bytes, &format!("init-{hash}.{ext}"), "kiln")
        .await
        .map_err(|e| format!("img2img のもとの画像を ComfyUI に渡せませんでした: {e}"))?;
    cache.insert(init.path.clone(), name.clone());
    init.uploaded = Some(name);
    Ok(())
}

/// 1枚焼いて、画像のバイト列とタガーの出力（タガーを使った場合）を返す。
/// `progress` を渡すと、その 1 枚の進み具合（ステップ）を画面に知らせる（2 つ目は何枚目の試行か）。
pub(crate) async fn fire(
    client: &ComfyClient,
    wf: &Workflow,
    params: &GenParams,
    tagger: Option<&TaggerOptions>,
    progress: Option<(&progress::Watch, u32)>,
) -> Result<(Vec<u8>, Option<Vec<String>>), ComfyError> {
    let graph = match tagger {
        Some(t) => wf.apply_with_tagger(params, t),
        None => wf.apply(params),
    };
    if let Some((watch, attempt)) = progress {
        watch.begin(attempt, &graph);
    }
    let result = client
        .run_to_completion_with(&graph, Duration::from_millis(800), Duration::from_secs(900), |prompt_id| {
            if let Some((watch, _)) = progress {
                watch.queued(prompt_id);
            }
        })
        .await?;
    // プレビュー（一時ファイル）より、保存ノードの出力を優先する
    let image = result
        .images
        .iter()
        .find(|i| i.kind == "output")
        .unwrap_or(&result.images[0]);
    let bytes = client.fetch_image(image).await?;
    Ok((bytes, result.tags))
}

pub(crate) fn thermal_config(
    app: &AppHandle,
    requested: Option<ThermalConfig>,
    saved: Option<ThermalConfig>,
) -> ThermalConfig {
    if let Some(cfg) = requested.or(saved).filter(|c| c.validate().is_ok()) {
        return cfg;
    }
    let slowdown = app
        .state::<AppState>()
        .gpu
        .lock()
        .unwrap()
        .read()
        .and_then(|r| r.slowdown_c);
    slowdown
        .map(ThermalConfig::from_slowdown)
        .filter(|c| c.validate().is_ok())
        .unwrap_or_default()
}

/// 焼き始める前に、GPU のメモリが足りるかを確かめる。足りなければ待つ理由を返す（ComfyUI に聞けなければ待たない）。
///
/// - ComfyUI のプロセスが持っている VRAM は使える側に数える（[`kiln_core::vram::usable_bytes`]）。
///   焼いたあとに ComfyUI が持ったままのモデル（DynamicVRAM で PyTorch の外にあるものも）で待ち続けない
/// - 足りなければ一度だけ、Kiln が持っているものを空けてから確かめ直す（`tried`。足りたら戻す）。
///   Kiln の LLM（Ollama）に読み込まれた Kiln のモデルを降ろす。ComfyUI のプロセスが分からないとき
///   （別の PC の ComfyUI など）は、ComfyUI にもモデルを降ろしてもらう
pub(crate) async fn vram_wait(
    app: &AppHandle,
    client: &ComfyClient,
    settings: &Settings,
    tried: &mut bool,
) -> Option<String> {
    if settings.min_vram_gb <= 0.0 {
        return None;
    }
    let (reason, comfy_known) = vram_check(app, client, settings.min_vram_gb).await;
    let Some(reason) = reason else {
        *tried = false;
        return None;
    };
    if *tried {
        return Some(reason);
    }
    *tried = true;
    let mut freed = unload_kiln_llm(settings).await;
    if !comfy_known && client.free_models().await.is_ok() {
        freed = true;
    }
    if !freed {
        return Some(reason);
    }
    // ComfyUI・Ollama が降ろし終えるのを少し待ってから確かめ直す
    tokio::time::sleep(Duration::from_secs(2)).await;
    let (again, _) = vram_check(app, client, settings.min_vram_gb).await;
    if again.is_none() {
        *tried = false;
    }
    again
}

/// GPU のメモリが足りるか。返すのは（待つ理由、ComfyUI のプロセスの持ち分が分かったか）。
async fn vram_check(app: &AppHandle, client: &ComfyClient, need_gb: f32) -> (Option<String>, bool) {
    let Ok(stats) = client.system_stats().await else {
        return (None, false);
    };
    let share = match comfy_pid(app, client.base()) {
        Some(pid) => crate::host::async_runtime::spawn_blocking(move || {
            let share = gpu_proc::share_of(&gpu_proc::per_process(), pid)?;
            // 同じ GPU を多く使っているほかのプロセス（256MB 以上の 3 つまで）の名前。
            // 名前が読めないもの・Windows 自身のもの（dwm.exe など）は、閉じられないので出さない
            let heavy: Vec<(String, u64)> = share
                .others
                .iter()
                .filter(|(_, bytes)| *bytes >= 256 << 20)
                .filter_map(|&(p, bytes)| {
                    let name = gpu_proc::process_name(p)?;
                    (!gpu_proc::is_system_process(&name)).then_some((name, bytes))
                })
                .take(3)
                .collect();
            Some((share.own, heavy))
        })
        .await
        .ok()
        .flatten(),
        None => None,
    };
    let (own, heavy) = match share {
        Some((own, heavy)) => (Some(own), heavy),
        None => (None, Vec::new()),
    };
    let usable = kiln_core::vram::usable_bytes(&stats, own);
    (kiln_core::vram::wait_reason(usable, need_gb, &heavy), own.is_some())
}

/// この PC の ComfyUI のプロセス（接続先のポートを待ち受けているもの。分からなければ Kiln が起動したもの）。
/// 別の PC の ComfyUI なら None。
fn comfy_pid(app: &AppHandle, base: &str) -> Option<u32> {
    let url = reqwest::Url::parse(base).ok()?;
    let host = url.host_str()?;
    let local = host.eq_ignore_ascii_case("localhost")
        || host
            .trim_matches(['[', ']'])
            .parse::<std::net::IpAddr>()
            .is_ok_and(|ip| ip.is_loopback() || ip.is_unspecified());
    if !local {
        return None;
    }
    let port = url.port_or_known_default()?;
    gpu_proc::listener_pid(port).or_else(|| app.state::<AppState>().comfy.status().pid)
}

/// Kiln の LLM（Ollama）に読み込まれている Kiln のモデル（本文の道具・画像を見るモデル）を VRAM から降ろす。降ろしたら true。
pub(crate) async fn unload_kiln_llm(settings: &Settings) -> bool {
    let models: Vec<String> = [&settings.llm.model, &settings.vision_model]
        .into_iter()
        .filter(|m| !m.trim().is_empty())
        .cloned()
        .collect();
    kiln_core::llm::unload_loaded(&settings.llm, &models)
        .await
        .is_ok_and(|done| !done.is_empty())
}

/// GPU の温度を2秒ごとに見張る。
pub(crate) fn spawn_heat_watch(
    app: AppHandle,
    client: ComfyClient,
    guard: Arc<Mutex<ThermalGuard>>,
    cfg: ThermalConfig,
    stop: Arc<AtomicBool>,
) {
    crate::host::async_runtime::spawn(async move {
        let started = Instant::now();
        let settings = app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .settings()
            .unwrap_or_default();
        let mut rest = kiln_core::thermal::RestSchedule::new(
            u64::from(settings.blind_work_minutes) * 60,
            u64::from(settings.blind_rest_minutes) * 60,
        );
        while !stop.load(Ordering::SeqCst) {
            let reading = app.state::<AppState>().gpu.lock().unwrap().read();
            // 温度を読めないときは、時間で区切って休む
            let resting = reading.is_none() && rest.observe(started.elapsed().as_secs());
            guard.lock().unwrap().set_resting(resting);
            if let Some(reading) = reading {
                let (action, state) = {
                    let mut g = guard.lock().unwrap();
                    (
                        g.observe(reading.temp_c, started.elapsed().as_secs()),
                        g.state(),
                    )
                };
                if action == ThermalAction::Interrupt {
                    let _ = client.interrupt().await;
                }
                let _ = app.emit(
                    "heat-update",
                    HeatUpdate {
                        reading,
                        state,
                        config: cfg.clone(),
                    },
                );
            }
            tokio::time::sleep(Duration::from_secs(2)).await;
        }
    });
}

/// モデルと LoRA の名前を、ComfyUI の一覧の書き方（Windows では `\` 区切り）に合わせる。
/// 一覧にないものがあれば、焼き始める前に理由を返す。一覧を取れないときは名前をそのまま使う。
pub(crate) struct ModelNames {
    checkpoints: Option<Vec<String>>,
    loras: Option<Vec<String>>,
    upscalers: Option<Vec<String>>,
}

impl ModelNames {
    pub(crate) async fn fetch(client: &ComfyClient) -> Self {
        let (c, l, u) = tokio::join!(client.list_checkpoints(), client.list_loras(), client.list_upscale_models());
        Self {
            checkpoints: c.ok().filter(|v| !v.is_empty()),
            loras: l.ok(),
            upscalers: u.ok(),
        }
    }

    pub(crate) fn resolve(&self, p: &mut GenParams) -> Result<(), String> {
        use kiln_core::models::resolve_name;
        if let (Some(ckpt), Some(list)) = (p.checkpoint.as_mut(), &self.checkpoints) {
            *ckpt = resolve_name(ckpt, list)
                .ok_or_else(|| format!("モデル「{ckpt}」が ComfyUI に見つかりません"))?;
        }
        if let Some(list) = &self.loras {
            let missing: Vec<&str> = p
                .loras
                .iter()
                .filter(|l| resolve_name(&l.name, list).is_none())
                .map(|l| l.name.as_str())
                .collect();
            if !missing.is_empty() {
                return Err(format!(
                    "LoRA「{}」が ComfyUI に見つかりません。ダウンロード中なら終わるのを待つか、生成の画面で外してください",
                    missing.join("」「")
                ));
            }
            for l in &mut p.loras {
                if let Some(name) = resolve_name(&l.name, list) {
                    l.name = name;
                }
            }
        }
        if let Some(h) = p.hires.as_mut() {
            if let (Some(model), Some(list)) = (h.upscale_model().map(str::to_string), &self.upscalers) {
                h.upscaler = resolve_name(&model, list).ok_or_else(|| {
                    format!("高解像度化のアップスケールモデル「{model}」が ComfyUI に見つかりません")
                })?;
            }
        }
        Ok(())
    }
}

/// 焼成に使うワークフロー。id がなければ同梱の標準 txt2img。
pub(crate) fn load_workflow(app: &AppHandle, id: Option<i64>) -> Result<Workflow, String> {
    let Some(id) = id else {
        return Ok(Workflow::default_txt2img());
    };
    let json = app
        .state::<AppState>()
        .store
        .lock()
        .unwrap()
        .workflow_json(id)
        .map_err(|e| e.to_string())?
        .ok_or("選んだワークフローが見つかりません。設定画面で読み込み直してください")?;
    let wf = Workflow::from_api_json(&json).map_err(|e| e.to_string())?;
    wf.check().map_err(|e| e.to_string())?;
    Ok(wf)
}

async fn drive(app: AppHandle, mut req: RunRequest, wf: Workflow, mut run: TargetRun, run_id: i64) {
    // 進み具合（ステップ）を受け取るため、焼成ごとに別の client_id で送る
    let client_id = progress::client_id("run", run_id);
    let client = ComfyClient::new(&req.base_url, client_id.clone());
    // 名前の書き方を ComfyUI に合わせる（見つからなければ、何度も拒否される前にここで止める）。
    // img2img のもとの画像は、ここで 1 回だけ ComfyUI に上げる
    let img2img = req.params.init_image.is_some();
    let prepared = match ModelNames::fetch(&client).await.resolve(&mut req.params) {
        Ok(()) => upload_init_image(&client, &mut req.params, &mut HashMap::new()).await,
        Err(e) => Err(e),
    };
    let app_job = req.app.clone();
    let note = |message: &Option<String>| {
        if let (Some(a), Some(m)) = (&app_job, message) {
            let _ = app.state::<AppState>().store.lock().unwrap().note_app_job(&a.job, None, Some(m));
        }
    };
    if let Err(message) = prepared {
        note(&Some(message.clone()));
        let _ = app.state::<AppState>().store.lock().unwrap().finish_run(
            run_id,
            "error",
            Counts {
                fired: 0,
                cracked: 0,
                bisque: 0,
            },
            now_secs(),
        );
        let _ = app.emit(
            "run-update",
            RunUpdate { img2img, ..update(run_id, &run, "error", None, Some(message)) },
        );
        return;
    }
    let (settings, wildcard_lists, crack_model) = {
        let state = app.state::<AppState>();
        let store = state.store.lock().unwrap();
        let lists: HashMap<String, Vec<String>> = store
            .wildcards()
            .unwrap_or_default()
            .into_iter()
            .map(|w| (w.name, w.items))
            .collect();
        (
            store.settings().unwrap_or_default(),
            lists,
            store.crack_model().ok().flatten(),
        )
    };
    let crack_model = crack_model.filter(|_| settings.use_crack_model);
    let gate_cfg = req.gate.config(&settings.gate);
    // 変数は焼成の最初に1回だけ埋める
    let positive_template = template::fill_variables(&req.params.positive, &req.variables);
    let dir: PathBuf = match &req.app {
        Some(a) => app.state::<AppState>().work_dir().join("apps").join(a.name.trim()).join(&a.job),
        None => app.state::<AppState>().images_dir().join(format!("run-{run_id}")),
    };
    let emit = |u: RunUpdate| {
        let _ = app.emit("run-update", RunUpdate { img2img, ..u });
    };
    if let Err(e) = std::fs::create_dir_all(&dir) {
        let message = Some(format!("保存先を作れません: {e}"));
        note(&message);
        let none = Counts { fired: 0, cracked: 0, bisque: 0 };
        let _ = app.state::<AppState>().store.lock().unwrap().finish_run(run_id, "error", none, now_secs());
        emit(update(run_id, &run, "error", None, message));
        return;
    }

    // タグ判定: ComfyUI に WD14 Tagger ノードがあるときだけ使う
    let tagger: Option<TaggerOptions> = if settings.tagger.enabled {
        let (available, declared) = client.tagger_spec().await.unwrap_or_default();
        match settings.tagger.pick_model(&available) {
            Some(model) => Some(TaggerOptions {
                model,
                threshold: settings.tagger.threshold,
                character_threshold: settings.tagger.character_threshold,
                declared,
            }),
            None => {
                emit(update(
                    run_id,
                    &run,
                    "notice",
                    None,
                    Some("ComfyUI に WD14 Tagger ノードが見つからないため、タグ判定（指示不足）なしで生成します".into()),
                ));
                None
            }
        }
    } else {
        None
    };

    let cfg = thermal_config(&app, req.thermal.clone(), settings.thermal.clone());
    let guard = Arc::new(Mutex::new(ThermalGuard::new(cfg.clone()).unwrap_or_else(
        |_| ThermalGuard::new(ThermalConfig::default()).expect("既定値は常に正しい"),
    )));
    let stop = Arc::new(AtomicBool::new(false));
    spawn_heat_watch(
        app.clone(),
        client.clone(),
        guard.clone(),
        cfg,
        stop.clone(),
    );

    let mut error_message = None;
    // GPU のメモリが足りないときに、Kiln が持っているものを空けたか（足りたら戻す）
    let mut vram_tried = false;
    // 直前の 1 枚の失敗（同じ失敗が続いたら止める。モデルの組み合わせの誤りなどを、試行の上限まで繰り返さない）
    let mut last_failure: Option<String> = None;
    // 今の 1 枚の進み具合（ステップ）を画面に知らせる。焼成が終わると止まる
    let watch = progress::Watch::start(app.clone(), &req.base_url, &client_id, "run-progress", run_id);
    // 焼き上がったらアップスケールする（焼成とは別の client_id で送り、1 枚の進み具合に混ぜない）。失敗したら、この焼成ではもうしない
    let upscale_client = ComfyClient::new(&req.base_url, "kiln");
    let mut upscale_on = req.upscale;
    // 夜なべ（組み合わせを 1 枚ごとに選ぶ）。前の夜なべの結果から学ぶなら、ここで読んでおく
    let mut picker = req.explore.clone().map(|cfg| {
        let state = app.state::<AppState>();
        let store = state.store.lock().unwrap();
        let history = if cfg.learn { store.explore_outcomes(None).unwrap_or_default() } else { Vec::new() };
        // 朝に「この組み合わせで焼く」ための、もとの焼き方も残す
        let saved = serde_json::json!({
            "explore": cfg,
            "base": {
                "positive": positive_template,
                "negative": req.params.negative,
                "checkpoint": req.params.checkpoint,
                "loras": req.params.loras,
                "width": req.params.width,
                "height": req.params.height,
                "steps": req.params.steps,
                "cfg": req.params.cfg,
                "sampler": req.params.sampler_name,
                "scheduler": req.params.scheduler,
            },
        });
        let _ = store.set_run_explore(run_id, &saved.to_string());
        kiln_core::explore::Picker::new(cfg, &history, run_id as u64 ^ 0x9e37_79b9_7f4a_7c15)
    });
    let explore_until = req.explore.as_ref().and_then(|e| e.until);
    let explore_cap = req.explore.as_ref().map(|e| e.cap.max(1));
    let final_phase: &'static str = loop {
        if app.state::<AppState>().cancel.load(Ordering::SeqCst) {
            break "cancelled";
        }
        // 夜なべは、決めた枚数か時刻で終える（焼き上がりの数では終えない）
        if let Some(cap) = explore_cap {
            if run.attempts() >= cap || explore_until.is_some_and(|t| now_secs() >= t) {
                break "done";
            }
        }
        match run.status() {
            RunStatus::Done => break "done",
            RunStatus::GaveUp => break "gave_up",
            RunStatus::Running => {}
        }
        if guard.lock().unwrap().is_blocked() {
            let message = guard.lock().unwrap().blocked_message();
            emit(update(run_id, &run, "paused", None, Some(message.into())));
            tokio::time::sleep(Duration::from_secs(3)).await;
            continue;
        }
        // ほかのアプリが GPU を使っていてメモリが足りない間は、焼かずに待つ
        if let Some(message) = vram_wait(&app, &client, &settings, &mut vram_tried).await {
            emit(update(run_id, &run, "paused", None, Some(message)));
            tokio::time::sleep(Duration::from_secs(3)).await;
            continue;
        }

        emit(update(run_id, &run, "firing", None, None));
        let mut params = req.params.clone();
        // シード固定でも 2 枚目からは 1 ずつ変える（同じシードでは同じ画像が並ぶ）
        params.seed = run.seed_for(req.fixed_seed);
        params.filename_prefix = format!("kiln/run-{run_id}");
        // ワイルドカードは1枚ごとに選び直す（判定にも展開後の本文を使う）
        params.positive =
            template::expand_wildcards(&positive_template, &wildcard_lists, &mut rng(params.seed));
        // 夜なべ: この 1 枚の組み合わせを選び、LoRA と言葉（トリガー語）を入れる
        let combo = picker.as_mut().map(|p| p.pick());
        if let Some(c) = &combo {
            params.positive = kiln_core::explore::apply(&params.positive, c);
            for l in &c.loras {
                if !params.loras.iter().any(|x| x.name.eq_ignore_ascii_case(&l.name)) {
                    params.loras.push(kiln_core::workflow::LoraSpec { name: l.name.clone(), strength: l.strength });
                }
            }
        }
        let turn = crate::vram::comfy(&settings, crate::vram::Owner::Image).await;
        let fired = fire(&client, &wf, &params, tagger.as_ref(), Some((&watch, run.attempts()))).await;
        drop(turn);
        match fired {
            Ok((bytes, tags)) => {
                last_failure = None;
                // 破綻を示すタグが出ていれば、それだけでひび割れにする
                let defects = tags
                    .as_deref()
                    .map(|t| crack::defect_tags_found(t, &settings.defect_tags))
                    .unwrap_or_default();
                let ev = Evidence {
                    luminance_std: gate::png_luminance_std(&bytes),
                    // タガーの出力はしきい値を超えたタグだけなので、確信度は 1.0 として扱う
                    detected_tags: tags
                        .clone()
                        .map(|t| t.into_iter().map(|tag| (tag, 1.0)).collect()),
                    broken_score: match (&crack_model, &tags) {
                        (Some(m), Some(t)) => Some(m.score(t)),
                        _ => None,
                    },
                    part_failures: if defects.is_empty() {
                        Vec::new()
                    } else {
                        vec![format!("破綻を示すタグを検出: {}", defects.join(", "))]
                    },
                };
                let verdict = gate::evaluate(&params.positive, &req.key_tags, &ev, &gate_cfg);
                run.record(&verdict);
                let kind = gate::verdict_kind(&verdict);
                let reasons = gate::verdict_reasons(&verdict);
                // 復元などで同じ番号のフォルダが既にあっても、別の画像を上書きしない
                let path = kiln_core::export::unique_path(
                    &dir,
                    &format!("{:04}-{kind}", run.attempts()),
                    "png",
                );
                if let Err(e) = std::fs::write(&path, &bytes) {
                    error_message = Some(format!("画像を保存できません: {e}"));
                    break "error";
                }
                let path_str = path.display().to_string();
                if let Some(a) = &req.app {
                    let added = app.state::<AppState>().store.lock().unwrap().add_app_image(
                        &a.job, &path_str, kind, params.seed, params.width, params.height, now_secs());
                    if let Err(e) = added {
                        error_message = Some(e.to_string());
                        break "error";
                    }
                    // 番号が窯出しの画像と別なので、画面には枚数だけを知らせる
                    emit(update(run_id, &run, "firing", None, None));
                    continue;
                }
                let lora_names: Vec<String> = params.loras.iter().map(|l| l.name.clone()).collect();
                let id = app
                    .state::<AppState>()
                    .store
                    .lock()
                    .unwrap()
                    .add_image(&NewImage {
                        run_id: Some(run_id),
                        path: &path_str,
                        verdict: kind,
                        reasons: &reasons,
                        seed: Some(params.seed),
                        positive: &params.positive,
                        negative: &params.negative,
                        checkpoint: params.checkpoint.as_deref(),
                        width: params.width,
                        height: params.height,
                        created_at: now_secs(),
                        tags: tags.as_deref(),
                        steps: Some(params.steps),
                        cfg: Some(params.cfg),
                        sampler: Some(&params.sampler_name),
                        scheduler: Some(&params.scheduler),
                        loras: &lora_names,
                        init_image: params.init_image.as_ref().map(|i| (i.path.as_str(), i.strength())),
                    });
                if let (Ok(id), Some(c)) = (&id, &combo) {
                    let _ = app.state::<AppState>().store.lock().unwrap().set_image_combo(*id, c);
                    if let Some(p) = picker.as_mut() {
                        // 焼いている途中の夜なべは、まだ見ていない（★のない焼き上がりは数えず、ひび割れだけが効く）
                        p.observe(&kiln_core::explore::Outcome { combo: c.clone(), rating: 0, verdict: kind.to_string(), reviewed: false, marks: vec![] });
                    }
                }
                match id {
                    Ok(id) => {
                        emit(update(
                            run_id,
                            &run,
                            "firing",
                            Some(LastImage {
                                id,
                                path: path_str.clone(),
                                verdict: kind.into(),
                                reasons,
                            }),
                            None,
                        ));
                        // 焼き上がったものだけ、そのつどアップスケールする（棄却したものはしない）
                        if upscale_on && kind == "fired" {
                            upscale_on = upscale_fired(&app, &upscale_client, &settings, &guard, run_id, id, &path_str).await;
                        }
                    }
                    Err(e) => {
                        error_message = Some(e.to_string());
                        break "error";
                    }
                }
            }
            // 夜なべがこの 1 枚に選んだ LoRA が ComfyUI にない（途中で素材の画面で OFF にした・消したなど）:
            // その LoRA をこの夜なべの候補から外して続ける（焼いていないので、焼き上がり・ひび割れには数えない）。
            // 元の設定に入れた LoRA や、モデルそのものがないときは、続けても同じなので下で止める
            Err(ComfyError::MissingModel { ref input, ref name })
                if input == "lora_name"
                    && combo.as_ref().is_some_and(|c| c.loras.iter().any(|l| same_model_file(&l.name, name)))
                    && !req.params.loras.iter().any(|l| same_model_file(&l.name, name))
                    && picker.as_mut().is_some_and(|p| p.drop_lora(name)) =>
            {
                let file = name.rsplit(['\\', '/']).next().unwrap_or(name);
                // 「notice」で送る（「firing」に文を付けると、焼成の画面が生成の失敗として 1 枚数えてしまう）
                emit(update(
                    run_id,
                    &run,
                    "notice",
                    None,
                    Some(format!("LoRA「{file}」が ComfyUI にありません（モデルの画面で OFF にしたなど）。この組み合わせ探索の候補から外して続けます")),
                ));
                continue;
            }
            // 接続できない・長く返事がない・投入を拒否された・モデルがない場合は、続けても同じなので止める。
            // 重い処理で返事が遅いだけなら、ComfyClient::wait_for_images が待つ（ここには来ない）
            Err(e @ (ComfyError::Unreachable(_) | ComfyError::NotResponding(_) | ComfyError::Rejected(_) | ComfyError::MissingModel { .. })) => {
                error_message = Some(e.to_string());
                break "error";
            }
            Err(e) => {
                // 温度による緊急中断で失敗した1枚は数えない
                if guard.lock().unwrap().is_blocked() {
                    continue;
                }
                let (shown, fatal) = describe_failure(&e);
                // 何度焼いても同じになる失敗と、2 回続いた同じ失敗は、ひび割れに数えずに止める
                let repeated = last_failure.as_deref() == Some(shown.as_str());
                if fatal || repeated {
                    error_message = Some(if fatal { shown } else { format!("同じ失敗が 2 回続いたので止めました: {shown}") });
                    break "error";
                }
                let v = Verdict::Cracked {
                    reasons: vec![Reason::Failed {
                        detail: shown.clone(),
                    }],
                };
                run.record(&v);
                emit(update(run_id, &run, "firing", None, Some(shown.clone())));
                last_failure = Some(shown);
            }
        }
    };

    stop.store(true, Ordering::SeqCst);
    drop(watch);
    note(&error_message);
    let counts = Counts {
        fired: run.fired,
        cracked: run.cracked,
        bisque: run.bisque,
    };
    let _ = app.state::<AppState>().store.lock().unwrap().finish_run(
        run_id,
        final_phase,
        counts,
        now_secs(),
    );
    emit(update(run_id, &run, final_phase, None, error_message));
    if let Some(after) = req.rokuro.as_ref().filter(|_| matches!(final_phase, "done" | "gave_up")) {
        if enqueue_after_fire(&app, after, run_id).is_some() {
            let _ = app.emit("queue-update", ());
            emit(update(
                run_id,
                &run,
                "notice",
                None,
                Some("採用を動画の予約に入れました（GPU が空いたら動画にします）".into()),
            ));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn explains_the_failure_with_the_first_line_of_comfyui() {
        // 拡散モデルだけのモデルを CheckpointLoaderSimple で読んだときの、ComfyUI の文（2 行目以降は ComfyUI の補足）
        let e = ComfyError::ExecutionFailed(
            "ERROR: clip input is invalid: None

If the clip is from a checkpoint loader node your checkpoint does not contain a valid clip or text encoder model.".into(),
        );
        let (shown, fatal) = describe_failure(&e);
        assert!(fatal);
        assert!(shown.starts_with("モデルにテキストエンコーダー（CLIP）が入っていません"));
        assert!(shown.ends_with("（ComfyUI: 生成が失敗しました: ERROR: clip input is invalid: None）"));

        // 分からない失敗は 1 行目だけ。止めはしない（同じ失敗が 2 回続いたら止める）
        let (shown, fatal) = describe_failure(&ComfyError::ExecutionFailed("boom
at line 2".into()));
        assert_eq!((shown.as_str(), fatal), ("生成が失敗しました: boom", false));

        // GPU のメモリ不足は、ほかのアプリが空ければ焼けるので、すぐには止めない
        let (shown, fatal) = describe_failure(&ComfyError::ExecutionFailed("CUDA out of memory. Tried to allocate 2.00 GiB".into()));
        assert!(!fatal && shown.starts_with("GPU のメモリが足りませんでした"));

        let (shown, fatal) = describe_failure(&ComfyError::NoImage);
        assert_eq!((shown.as_str(), fatal), ("生成結果に画像がありません", false));
    }
}
