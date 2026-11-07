//! Kiln のアプリ本体。画面（React）から呼ばれるコマンドを定義する。
//! 処理の中身は `kiln-core` にあり、ここでは受け渡しと実行の管理だけを行う。

mod gpu;
mod runner;

use std::{
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
};

use kiln_core::{
    comfy::{ComfyClient, SystemStats},
    prompt::{self, BaseModel, Composed, Orientation},
    store::{Counts, ImageFilter, ImageRecord, Store},
};
use tauri::{AppHandle, Manager, State};

use gpu::{GpuMonitor, GpuReading};
use runner::RunRequest;

pub struct AppState {
    pub store: Mutex<Store>,
    pub gpu: Mutex<GpuMonitor>,
    pub cancel: Arc<AtomicBool>,
    pub running: AtomicBool,
    pub images_dir: PathBuf,
}

/// ComfyUI に接続できるか確認し、GPU の情報を返す。
#[tauri::command]
async fn comfy_status(base_url: String) -> Result<SystemStats, String> {
    ComfyClient::new(base_url, "kiln").system_stats().await.map_err(|e| e.to_string())
}

/// ComfyUI に置かれているチェックポイントの一覧。
#[tauri::command]
async fn list_checkpoints(base_url: String) -> Result<Vec<String>, String> {
    ComfyClient::new(base_url, "kiln").list_checkpoints().await.map_err(|e| e.to_string())
}

/// 本文に品質タグとネガティブプロンプトを補う。
#[tauri::command]
fn compose_prompt(body: String, base_model: BaseModel) -> Composed {
    prompt::compose(&body, base_model, &[])
}

/// ベースモデルと構図に合う推奨解像度。
#[tauri::command]
fn recommended_size(base_model: BaseModel, orientation: Orientation) -> (u32, u32) {
    base_model.resolution(orientation)
}

/// 目標枚数モードで焼成を始める。
#[tauri::command]
fn start_run(app: AppHandle, req: RunRequest) -> Result<i64, String> {
    runner::start(app, req)
}

/// 焼成を中止する。実行中の1枚も中断する。
#[tauri::command]
async fn cancel_run(state: State<'_, AppState>, base_url: String) -> Result<(), String> {
    state.cancel.store(true, Ordering::SeqCst);
    let _ = ComfyClient::new(base_url, "kiln").interrupt().await;
    Ok(())
}

#[tauri::command]
fn is_running(state: State<'_, AppState>) -> bool {
    state.running.load(Ordering::SeqCst)
}

#[tauri::command]
fn list_images(state: State<'_, AppState>, filter: ImageFilter, limit: u32, offset: u32) -> Result<Vec<ImageRecord>, String> {
    state.store.lock().unwrap().list_images(filter, limit.min(500), offset).map_err(|e| e.to_string())
}

#[tauri::command]
fn image_counts(state: State<'_, AppState>) -> Result<Counts, String> {
    state.store.lock().unwrap().counts().map_err(|e| e.to_string())
}

/// 判定を手動で直す（誤判定の訂正）。
#[tauri::command]
fn set_image_verdict(state: State<'_, AppState>, id: i64, verdict: String) -> Result<bool, String> {
    if !["fired", "cracked", "bisque"].contains(&verdict.as_str()) {
        return Err("判定の値が正しくありません".into());
    }
    state.store.lock().unwrap().set_verdict(id, &verdict).map_err(|e| e.to_string())
}

#[tauri::command]
fn set_image_rating(state: State<'_, AppState>, id: i64, rating: u8) -> Result<bool, String> {
    state.store.lock().unwrap().set_rating(id, rating).map_err(|e| e.to_string())
}

/// GPU の現在値。NVIDIA 以外や取得できない環境では null。
#[tauri::command]
fn gpu_status(state: State<'_, AppState>) -> Option<GpuReading> {
    state.gpu.lock().unwrap().read()
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .setup(|app| {
            let data_dir = app.path().app_data_dir()?;
            let images_dir = data_dir.join("images");
            std::fs::create_dir_all(&images_dir)?;
            let store = Store::open(&data_dir.join("kiln.db"))?;
            app.manage(AppState {
                store: Mutex::new(store),
                gpu: Mutex::new(GpuMonitor::new()),
                cancel: Arc::new(AtomicBool::new(false)),
                running: AtomicBool::new(false),
                images_dir,
            });
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            comfy_status,
            list_checkpoints,
            compose_prompt,
            recommended_size,
            start_run,
            cancel_run,
            is_running,
            list_images,
            image_counts,
            set_image_verdict,
            set_image_rating,
            gpu_status
        ])
        .run(tauri::generate_context!())
        .expect("Kiln の起動に失敗しました");
}
