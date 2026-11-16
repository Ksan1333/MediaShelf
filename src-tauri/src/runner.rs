//! 目標枚数モードの実行ループ。
//!
//! 焼き上がりが目標枚数そろうか、試行の上限に達するか、中止されるまで1枚ずつ焼く。
//! 別のタスクで GPU 温度を見張り、熱くなれば投入を止め、危険な温度なら実行中の生成も中断する。

use std::{
    collections::HashMap,
    path::PathBuf,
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
    workflow::{GenParams, TaggerOptions, Workflow},
};
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};

use crate::{AppState, gpu::GpuReading, gpu_proc};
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
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct HeatUpdate {
    pub reading: GpuReading,
    pub state: ThermalState,
    pub config: ThermalConfig,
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
    }
}

/// 焼成を始め、実行ループを裏で動かす。戻り値は run_id。
pub fn start(app: AppHandle, req: RunRequest) -> Result<i64, String> {
    let state = app.state::<AppState>();
    let wf = load_workflow(&app, req.workflow_id)?;
    if state.running.swap(true, Ordering::SeqCst) {
        return Err("すでに焼成中です".into());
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

    let handle = app.clone();
    tauri::async_runtime::spawn(async move {
        drive(handle.clone(), req, wf, run, run_id).await;
        handle
            .state::<AppState>()
            .running
            .store(false, Ordering::SeqCst);
    });
    Ok(run_id)
}

/// 1枚焼いて、画像のバイト列とタガーの出力（タガーを使った場合）を返す。
pub(crate) async fn fire(
    client: &ComfyClient,
    wf: &Workflow,
    params: &GenParams,
    tagger: Option<&TaggerOptions>,
) -> Result<(Vec<u8>, Option<Vec<String>>), ComfyError> {
    let graph = match tagger {
        Some(t) => wf.apply_with_tagger(params, t),
        None => wf.apply(params),
    };
    let result = client
        .run_to_completion(&graph, Duration::from_millis(800), Duration::from_secs(900))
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
        Some(pid) => tauri::async_runtime::spawn_blocking(move || {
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
    let url = tauri::Url::parse(base).ok()?;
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
async fn unload_kiln_llm(settings: &Settings) -> bool {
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
    tauri::async_runtime::spawn(async move {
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
                    "LoRA「{}」が ComfyUI に見つかりません。ダウンロード中なら終わるのを待つか、焼成の画面で外してください",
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
    let client = ComfyClient::new(&req.base_url, "kiln");
    // 名前の書き方を ComfyUI に合わせる（見つからなければ、何度も拒否される前にここで止める）
    if let Err(message) = ModelNames::fetch(&client).await.resolve(&mut req.params) {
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
            update(run_id, &run, "error", None, Some(message)),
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
    let dir: PathBuf = app
        .state::<AppState>()
        .images_dir()
        .join(format!("run-{run_id}"));
    let emit = |u: RunUpdate| {
        let _ = app.emit("run-update", u);
    };
    if let Err(e) = std::fs::create_dir_all(&dir) {
        emit(update(
            run_id,
            &run,
            "error",
            None,
            Some(format!("保存先を作れません: {e}")),
        ));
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
                    Some("ComfyUI に WD14 Tagger ノードが見つからないため、タグ判定（素焼き）なしで焼きます".into()),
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
    let final_phase: &'static str = loop {
        if app.state::<AppState>().cancel.load(Ordering::SeqCst) {
            break "cancelled";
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
        let seed = run.next_seed();
        params.seed = req.fixed_seed.unwrap_or(seed);
        params.filename_prefix = format!("kiln/run-{run_id}");
        // ワイルドカードは1枚ごとに選び直す（判定にも展開後の本文を使う）
        params.positive =
            template::expand_wildcards(&positive_template, &wildcard_lists, &mut rng(params.seed));

        match fire(&client, &wf, &params, tagger.as_ref()).await {
            Ok((bytes, tags)) => {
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
                    });
                match id {
                    Ok(id) => emit(update(
                        run_id,
                        &run,
                        "firing",
                        Some(LastImage {
                            id,
                            path: path_str,
                            verdict: kind.into(),
                            reasons,
                        }),
                        None,
                    )),
                    Err(e) => {
                        error_message = Some(e.to_string());
                        break "error";
                    }
                }
            }
            // 接続できない・投入を拒否された場合は、続けても同じなので止める
            Err(e @ (ComfyError::Unreachable(_) | ComfyError::Rejected(_))) => {
                error_message = Some(e.to_string());
                break "error";
            }
            Err(e) => {
                // 温度による緊急中断で失敗した1枚は数えない
                if guard.lock().unwrap().is_blocked() {
                    continue;
                }
                let v = Verdict::Cracked {
                    reasons: vec![Reason::Failed {
                        detail: e.to_string(),
                    }],
                };
                run.record(&v);
                emit(update(run_id, &run, "firing", None, Some(e.to_string())));
            }
        }
    };

    stop.store(true, Ordering::SeqCst);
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
}
