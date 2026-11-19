//! 試し焼き（X/Y 比較）の実行。マスを1つずつ焼き、品質ゲートは通さずにそのまま並べる。
//! 焼成（目標枚数モード）と同じく、GPU の温度を見張って熱くなれば止める。

use std::{
    collections::HashMap,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};

use kiln_core::{
    comfy::{ComfyClient, ComfyError},
    template,
    thermal::{ThermalConfig, ThermalGuard},
    workflow::Workflow,
    xy::XyPlan,
};
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};

use crate::{
    AppState,
    runner::{self, now_secs},
};

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct XyRequest {
    pub base_url: String,
    pub plan: XyPlan,
    /// テンプレート変数 `{名前}` の値
    #[serde(default)]
    pub variables: HashMap<String, String>,
    /// 読み込んだ自作ワークフローの id（None なら標準）
    #[serde(default)]
    pub workflow_id: Option<i64>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct XyCellUpdate {
    pub xi: usize,
    pub yi: usize,
    pub path: Option<String>,
    pub error: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct XyUpdate {
    pub xy_id: i64,
    /// firing / paused / done / cancelled / error
    pub phase: &'static str,
    pub done: usize,
    pub total: usize,
    pub cell: Option<XyCellUpdate>,
    pub message: Option<String>,
    /// もとの画像から焼いている（img2img）。焼成の画面のタブの印をどちらに出すかに使う
    pub img2img: bool,
}

/// 試し焼きを始める。計画に誤りがあれば焼く前に返す。戻り値は xy_id。
pub fn start(app: AppHandle, req: XyRequest) -> Result<i64, String> {
    let mut plan = req.plan.clone();
    plan.base.positive = template::fill_variables(&plan.base.positive, &req.variables);
    // 先に全マスを作ってみて、誤りがあれば焼き始めない
    let mut cells = plan.cells().map_err(|e| e.to_string())?;

    let wf = runner::load_workflow(&app, req.workflow_id)?;
    runner::check_init_image(&wf, &plan.base)?;
    // 別に読み込むテキストエンコーダー・VAE は、焼成の画面で選んでいるモデルのためのもの。モデルを変えるマスでは、
    // そのモデルに入っていない（要る）ときだけ使う。そのうえで、どのモデルも足りているかを焼く前に確かめる
    let mut contents: HashMap<String, Option<kiln_core::parts::Contents>> = HashMap::new();
    for c in cells.iter_mut() {
        if let (Some(ckpt), Some(_)) = (c.params.checkpoint.clone(), c.params.parts.as_ref()) {
            let found = *contents.entry(ckpt.clone()).or_insert_with(|| runner::model_contents(&app, &ckpt));
            if found.is_some_and(|x| !x.needs_parts()) {
                c.params.parts = None;
            }
        }
    }
    let mut checked = std::collections::HashSet::new();
    for c in &cells {
        if checked.insert(c.params.checkpoint.clone()) {
            runner::check_model_parts(&app, &wf, &c.params)?;
        }
    }
    let state = app.state::<AppState>();
    if state.running.swap(true, Ordering::SeqCst) {
        return Err("すでに焼成中です".into());
    }
    state.cancel.store(false, Ordering::SeqCst);
    let xy_id = match state.store.lock().unwrap().create_xy(&plan, now_secs()) {
        Ok(id) => id,
        Err(e) => {
            state.running.store(false, Ordering::SeqCst);
            return Err(e.to_string());
        }
    };

    let handle = app.clone();
    tauri::async_runtime::spawn(async move {
        drive(handle.clone(), req.base_url, wf, cells, xy_id).await;
        handle
            .state::<AppState>()
            .running
            .store(false, Ordering::SeqCst);
        crate::queue::wake(&handle);
    });
    Ok(xy_id)
}

async fn drive(
    app: AppHandle,
    base_url: String,
    wf: Workflow,
    cells: Vec<kiln_core::xy::Cell>,
    xy_id: i64,
) {
    // 進み具合（ステップ）を受け取るため、試し焼きごとに別の client_id で送る
    let client_id = crate::progress::client_id("xy", xy_id);
    let client = ComfyClient::new(&base_url, client_id.clone());
    let total = cells.len();
    let img2img = cells.iter().any(|c| c.params.init_image.is_some());
    let names = runner::ModelNames::fetch(&client).await;
    let mut cells = cells;
    let mut resolved: Result<(), String> = cells
        .iter_mut()
        .try_for_each(|c| names.resolve(&mut c.params));
    // img2img のもとの画像は、最初に 1 回だけ ComfyUI に上げる（全マスで同じ画像）
    let mut uploaded = HashMap::new();
    for c in cells.iter_mut() {
        if resolved.is_err() {
            break;
        }
        resolved = runner::upload_init_image(&client, &mut c.params, &mut uploaded).await;
    }
    let emit =
        |phase: &'static str, done: usize, cell: Option<XyCellUpdate>, message: Option<String>| {
            let _ = app.emit(
                "xy-update",
                XyUpdate {
                    xy_id,
                    phase,
                    done,
                    total,
                    cell,
                    message,
                    img2img,
                },
            );
        };
    let (settings, lists) = {
        let state = app.state::<AppState>();
        let store = state.store.lock().unwrap();
        let lists: HashMap<String, Vec<String>> = store
            .wildcards()
            .unwrap_or_default()
            .into_iter()
            .map(|w| (w.name, w.items))
            .collect();
        (store.settings().unwrap_or_default(), lists)
    };
    let dir = app
        .state::<AppState>()
        .images_dir()
        .join(format!("xy-{xy_id}"));
    if let Err(e) = std::fs::create_dir_all(&dir) {
        emit("error", 0, None, Some(format!("保存先を作れません: {e}")));
        let _ = app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .finish_xy(xy_id, "error");
        return;
    }

    if let Err(message) = resolved {
        emit("error", 0, None, Some(message));
        let _ = app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .finish_xy(xy_id, "error");
        return;
    }

    let cfg = runner::thermal_config(&app, None, settings.thermal.clone());
    let guard = Arc::new(Mutex::new(ThermalGuard::new(cfg.clone()).unwrap_or_else(
        |_| ThermalGuard::new(ThermalConfig::default()).expect("既定値は常に正しい"),
    )));
    let stop = Arc::new(AtomicBool::new(false));
    runner::spawn_heat_watch(
        app.clone(),
        client.clone(),
        guard.clone(),
        cfg,
        stop.clone(),
    );

    let mut done = 0;
    let mut message = None;
    let mut queue = cells.into_iter();
    // 今のマスの進み具合（ステップ）を画面に知らせる。試し焼きが終わると止まる
    let watch = crate::progress::Watch::start(app.clone(), &base_url, &client_id, "xy-progress", xy_id);
    let mut current = queue.next();
    // GPU のメモリが足りないときに、Kiln が持っているものを空けたか（足りたら戻す）
    let mut vram_tried = false;
    let final_phase: &'static str = loop {
        if app.state::<AppState>().cancel.load(Ordering::SeqCst) {
            break "cancelled";
        }
        let Some(cell) = current.clone() else {
            break "done";
        };
        if guard.lock().unwrap().is_blocked() {
            let message = guard.lock().unwrap().blocked_message();
            emit("paused", done, None, Some(message.into()));
            tokio::time::sleep(Duration::from_secs(3)).await;
            continue;
        }
        if let Some(message) = runner::vram_wait(&app, &client, &settings, &mut vram_tried).await {
            emit("paused", done, None, Some(message));
            tokio::time::sleep(Duration::from_secs(3)).await;
            continue;
        }
        emit("firing", done, None, None);

        let mut params = cell.params.clone();
        params.filename_prefix = format!("kiln/xy-{xy_id}");
        // ワイルドカードはシードで選ぶので、シードが同じマスどうしでは同じ語になる
        params.positive =
            template::expand_wildcards(&params.positive, &lists, &mut runner::rng(params.seed));

        let result = runner::fire(&client, &wf, &params, None, Some((&watch, done as u32))).await;
        let (path, error) = match result {
            Ok((bytes, _)) => {
                let path = kiln_core::export::unique_path(
                    &dir,
                    &format!("x{}-y{}", cell.xi, cell.yi),
                    "png",
                );
                match std::fs::write(&path, &bytes) {
                    Ok(()) => (Some(path.display().to_string()), None),
                    Err(e) => {
                        message = Some(format!("画像を保存できません: {e}"));
                        break "error";
                    }
                }
            }
            Err(e @ (ComfyError::Unreachable(_) | ComfyError::NotResponding(_) | ComfyError::Rejected(_) | ComfyError::MissingModel { .. })) => {
                message = Some(e.to_string());
                break "error";
            }
            // 温度による緊急中断なら、冷めてからこのマスを焼き直す
            Err(_) if guard.lock().unwrap().is_blocked() => continue,
            Err(e) => (None, Some(runner::describe_failure(&e).0)),
        };
        let _ = app.state::<AppState>().store.lock().unwrap().add_xy_cell(
            xy_id,
            cell.xi,
            cell.yi,
            path.as_deref(),
            error.as_deref(),
        );
        done += 1;
        emit(
            "firing",
            done,
            Some(XyCellUpdate {
                xi: cell.xi,
                yi: cell.yi,
                path,
                error,
            }),
            None,
        );
        current = queue.next();
    };

    stop.store(true, Ordering::SeqCst);
    drop(watch);
    let _ = app
        .state::<AppState>()
        .store
        .lock()
        .unwrap()
        .finish_xy(xy_id, final_phase);
    emit(final_phase, done, None, message);
}
