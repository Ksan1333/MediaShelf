//! 目標枚数モードの実行ループ。
//!
//! 焼き上がりが目標枚数そろうか、試行の上限に達するか、中止されるまで1枚ずつ焼く。
//! 別のタスクで GPU 温度を見張り、熱くなれば投入を止め、危険な温度なら実行中の生成も中断する。

use std::{
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use kiln_core::{
    comfy::{ComfyClient, ComfyError},
    gate::{self, Evidence, GateConfig, Reason, Verdict},
    run::{RunStatus, TargetRun},
    store::{Counts, NewImage},
    thermal::{ThermalAction, ThermalConfig, ThermalGuard, ThermalState},
    workflow::{GenParams, Workflow},
};
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};

use crate::{AppState, gpu::GpuReading};

pub fn now_secs() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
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
    fn config(self) -> GateConfig {
        match self {
            GatePreset::Strict => GateConfig::strict(),
            GatePreset::Standard => GateConfig::default(),
            GatePreset::Lenient => GateConfig::lenient(),
        }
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
    pub thermal: Option<ThermalConfig>,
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
    /// firing / paused / done / gave_up / cancelled / error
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

fn update(run_id: i64, run: &TargetRun, phase: &'static str, last: Option<LastImage>, message: Option<String>) -> RunUpdate {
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
    if state.running.swap(true, Ordering::SeqCst) {
        return Err("すでに焼成中です".into());
    }
    state.cancel.store(false, Ordering::SeqCst);

    let seed0 = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_nanos() as u64).unwrap_or(1);
    let run = TargetRun::new(req.target, req.max_attempts, seed0);
    let run_id = match state.store.lock().unwrap().create_run(&req.params.positive, run.target, run.max_attempts, now_secs()) {
        Ok(id) => id,
        Err(e) => {
            state.running.store(false, Ordering::SeqCst);
            return Err(e.to_string());
        }
    };

    let handle = app.clone();
    tauri::async_runtime::spawn(async move {
        drive(handle.clone(), req, run, run_id).await;
        handle.state::<AppState>().running.store(false, Ordering::SeqCst);
    });
    Ok(run_id)
}

async fn fire(client: &ComfyClient, wf: &Workflow, params: &GenParams) -> Result<Vec<u8>, ComfyError> {
    let id = client.queue_prompt(&wf.apply(params)).await?;
    let images = client.wait_for_images(&id, Duration::from_millis(800), Duration::from_secs(900)).await?;
    client.fetch_image(&images[0]).await
}

fn thermal_config(app: &AppHandle, req: &RunRequest) -> ThermalConfig {
    if let Some(cfg) = req.thermal.clone().filter(|c| c.validate().is_ok()) {
        return cfg;
    }
    let slowdown = app.state::<AppState>().gpu.lock().unwrap().read().and_then(|r| r.slowdown_c);
    slowdown.map(ThermalConfig::from_slowdown).filter(|c| c.validate().is_ok()).unwrap_or_default()
}

/// GPU の温度を2秒ごとに見張る。
fn spawn_heat_watch(app: AppHandle, client: ComfyClient, guard: Arc<Mutex<ThermalGuard>>, cfg: ThermalConfig, stop: Arc<AtomicBool>) {
    tauri::async_runtime::spawn(async move {
        let started = Instant::now();
        while !stop.load(Ordering::SeqCst) {
            let reading = app.state::<AppState>().gpu.lock().unwrap().read();
            if let Some(reading) = reading {
                let (action, state) = {
                    let mut g = guard.lock().unwrap();
                    (g.observe(reading.temp_c, started.elapsed().as_secs()), g.state())
                };
                if action == ThermalAction::Interrupt {
                    let _ = client.interrupt().await;
                }
                let _ = app.emit("heat-update", HeatUpdate { reading, state, config: cfg.clone() });
            }
            tokio::time::sleep(Duration::from_secs(2)).await;
        }
    });
}

async fn drive(app: AppHandle, req: RunRequest, mut run: TargetRun, run_id: i64) {
    let client = ComfyClient::new(&req.base_url, "kiln");
    let wf = Workflow::default_txt2img();
    let gate_cfg = req.gate.config();
    let dir: PathBuf = app.state::<AppState>().images_dir.join(format!("run-{run_id}"));
    let emit = |u: RunUpdate| {
        let _ = app.emit("run-update", u);
    };
    if let Err(e) = std::fs::create_dir_all(&dir) {
        emit(update(run_id, &run, "error", None, Some(format!("保存先を作れません: {e}"))));
        return;
    }

    let cfg = thermal_config(&app, &req);
    let guard = Arc::new(Mutex::new(ThermalGuard::new(cfg.clone()).unwrap_or_else(|_| {
        ThermalGuard::new(ThermalConfig::default()).expect("既定値は常に正しい")
    })));
    let stop = Arc::new(AtomicBool::new(false));
    spawn_heat_watch(app.clone(), client.clone(), guard.clone(), cfg, stop.clone());

    let mut error_message = None;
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
            emit(update(run_id, &run, "paused", None, Some("窯が熱くなったため、冷めるのを待っています".into())));
            tokio::time::sleep(Duration::from_secs(3)).await;
            continue;
        }

        emit(update(run_id, &run, "firing", None, None));
        let mut params = req.params.clone();
        params.seed = run.next_seed();
        params.filename_prefix = format!("kiln/run-{run_id}");

        match fire(&client, &wf, &params).await {
            Ok(bytes) => {
                let ev = Evidence { luminance_std: gate::png_luminance_std(&bytes), ..Default::default() };
                let verdict = gate::evaluate(&params.positive, &req.key_tags, &ev, &gate_cfg);
                run.record(&verdict);
                let kind = gate::verdict_kind(&verdict);
                let reasons = gate::verdict_reasons(&verdict);
                let path = dir.join(format!("{:04}-{kind}.png", run.attempts()));
                if let Err(e) = std::fs::write(&path, &bytes) {
                    error_message = Some(format!("画像を保存できません: {e}"));
                    break "error";
                }
                let path_str = path.display().to_string();
                let id = app.state::<AppState>().store.lock().unwrap().add_image(&NewImage {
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
                });
                match id {
                    Ok(id) => emit(update(
                        run_id,
                        &run,
                        "firing",
                        Some(LastImage { id, path: path_str, verdict: kind.into(), reasons }),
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
                let v = Verdict::Cracked { reasons: vec![Reason::Failed { detail: e.to_string() }] };
                run.record(&v);
                emit(update(run_id, &run, "firing", None, Some(e.to_string())));
            }
        }
    };

    stop.store(true, Ordering::SeqCst);
    let counts = Counts { fired: run.fired, cracked: run.cracked, bisque: run.bisque };
    let _ = app.state::<AppState>().store.lock().unwrap().finish_run(run_id, final_phase, counts, now_secs());
    emit(update(run_id, &run, final_phase, None, error_message));
}
