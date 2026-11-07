//! Kiln のアプリ本体。画面（React）から呼ばれるコマンドを定義する。
//! 処理の中身は `kiln-core` にあり、ここでは受け渡しだけを行う。

use std::time::Duration;

use base64::Engine;
use kiln_core::{
    comfy::{ComfyClient, SystemStats},
    metadata::{self, Summary},
    prompt::{self, BaseModel, Composed, Orientation},
    workflow::{GenParams, Workflow},
};
use serde::{Deserialize, Serialize};
use tauri::Manager;

/// ComfyUI に接続できるか確認し、GPU の情報を返す。
#[tauri::command]
async fn comfy_status(base_url: String) -> Result<SystemStats, String> {
    ComfyClient::new(base_url, "kiln").system_stats().await.map_err(|e| e.to_string())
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

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct FireRequest {
    base_url: String,
    params: GenParams,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct FiredImage {
    prompt_id: String,
    path: String,
    data_url: String,
    summary: Option<Summary>,
}

/// 1枚焼く: 投入 → 完了待ち → 画像取得 → 保存 → メタデータ読み取り。
#[tauri::command]
async fn fire_once(app: tauri::AppHandle, req: FireRequest) -> Result<FiredImage, String> {
    let client = ComfyClient::new(&req.base_url, "kiln");
    let graph = Workflow::default_txt2img().apply(&req.params);
    let prompt_id = client.queue_prompt(&graph).await.map_err(|e| e.to_string())?;
    let images = client
        .wait_for_images(&prompt_id, Duration::from_millis(800), Duration::from_secs(900))
        .await
        .map_err(|e| e.to_string())?;
    let first = &images[0];
    let bytes = client.fetch_image(first).await.map_err(|e| e.to_string())?;

    let dir = app.path().app_data_dir().map_err(|e| e.to_string())?.join("fired");
    std::fs::create_dir_all(&dir).map_err(|e| format!("保存先を作れません: {e}"))?;
    let path = dir.join(&first.filename);
    std::fs::write(&path, &bytes).map_err(|e| format!("画像を保存できません: {e}"))?;

    let summary = metadata::extract(&bytes)
        .ok()
        .and_then(|m| m.comfy_prompt)
        .and_then(|p| metadata::summarize_comfy(&p));
    let data_url =
        format!("data:image/png;base64,{}", base64::engine::general_purpose::STANDARD.encode(&bytes));

    Ok(FiredImage { prompt_id, path: path.display().to_string(), data_url, summary })
}

/// 実行中の生成を中断する。
#[tauri::command]
async fn comfy_interrupt(base_url: String) -> Result<(), String> {
    ComfyClient::new(base_url, "kiln").interrupt().await.map_err(|e| e.to_string())
}

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .invoke_handler(tauri::generate_handler![
            comfy_status,
            compose_prompt,
            recommended_size,
            fire_once,
            comfy_interrupt
        ])
        .run(tauri::generate_context!())
        .expect("Kiln の起動に失敗しました");
}
