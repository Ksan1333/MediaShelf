//! ろくろ（画像から動画）の画面から呼ぶコマンド。

use std::{path::Path, sync::atomic::Ordering};

use kiln_core::{
    clips::{self, Clip, ClipFilter},
    llm::MotionIdea,
    rokuro::{self, Crop, Size, Tier},
};
use serde::Serialize;
use tauri::{AppHandle, Emitter, Manager, State};

use crate::{
    AppState,
    rokuro::{self as run, RokuroRequest},
    rokuro_setup::{self, Set, SetupStatus},
    runner::now_secs,
};

/// すぐ挽く（窯が使われていればエラー）。返すのは仕事の id。
#[tauri::command]
pub fn rokuro_start(app: AppHandle, req: RokuroRequest, label: Option<String>) -> Result<i64, String> {
    let label = label.filter(|l| !l.trim().is_empty()).unwrap_or_else(|| run::default_label(&req));
    run::start(app, req, &label)
}

/// 予約に入れる（窯が空いたら挽く）。返すのはキューの id。
#[tauri::command]
pub fn rokuro_enqueue(
    app: AppHandle,
    req: RokuroRequest,
    label: Option<String>,
    scheduled_at: Option<i64>,
) -> Result<i64, String> {
    if req.items.is_empty() {
        return Err("動かす画像がありません".into());
    }
    let label = label.filter(|l| !l.trim().is_empty()).unwrap_or_else(|| run::default_label(&req));
    let raw = serde_json::to_string(&req).map_err(|e| e.to_string())?;
    let id = app
        .state::<AppState>()
        .store
        .lock()
        .unwrap()
        .enqueue_kind("rokuro", &label, req.items.len() as u32, &raw, scheduled_at, now_secs())
        .map_err(|e| e.to_string())?;
    let _ = app.emit("queue-update", ());
    Ok(id)
}

/// 今挽いている仕事の id（なければ None）。
#[tauri::command]
pub fn rokuro_current() -> Option<i64> {
    run::current_job()
}

/// 画像を見て、動きの案を 3 つ出す（Vision LLM。焼成・ろくろの間は断る）。
#[tauri::command]
pub async fn rokuro_suggest(state: State<'_, AppState>, path: String, prompt: Option<String>) -> Result<Vec<MotionIdea>, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err("窯が空くと使えます（挽いている間は、LLM と動画の生成が GPU のメモリを取り合うため）".into());
    }
    let settings = state.store.lock().unwrap().settings().unwrap_or_default();
    if settings.vision_model.trim().is_empty() {
        return Err("画像を読める LLM が設定されていません（設定の「接続」の「画像を読む LLM」）。動きは手で書くか、チップで足してください".into());
    }
    let bytes = std::fs::read(&path).map_err(|e| format!("画像を読めません: {e}"))?;
    let png = kiln_core::export::decode(&bytes)
        .and_then(|img| kiln_core::export::encode_png(&img, &[]))
        .map_err(|e| e.to_string())?;
    kiln_core::llm::suggest_motions(&settings.llm, &settings.vision_model, prompt.as_deref().unwrap_or(""), &png)
        .await
        .map_err(|e| e.to_string())
}

/// 日本語の動きの指示を英語にする（本文づくりの LLM）。
#[tauri::command]
pub async fn rokuro_translate(state: State<'_, AppState>, text: String) -> Result<MotionIdea, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err("窯が空くと使えます（挽いている間は、LLM と動画の生成が GPU のメモリを取り合うため）".into());
    }
    let settings = state.store.lock().unwrap().settings().unwrap_or_default();
    kiln_core::llm::translate_motion(&settings.llm, &text).await.map_err(|e| e.to_string())
}

/// 画像を挽く大きさと、切り抜く範囲。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Plan {
    pub source_width: u32,
    pub source_height: u32,
    pub size: Size,
    pub crop: Crop,
    pub frames: u32,
    pub fps: u32,
    /// 1 本の時間の目安（ミリ秒。覚えていれば）
    pub estimate_ms: Option<i64>,
}

/// 画像を挽く大きさと切り抜く範囲を決め、画面で見られるようにする（ファイルを表示の許可に入れる）。
#[tauri::command]
pub fn rokuro_plan(
    app: AppHandle,
    state: State<'_, AppState>,
    path: String,
    tier: Tier,
    frames: Option<u32>,
    fast: bool,
) -> Result<Plan, String> {
    let p = Path::new(path.trim());
    if !p.is_file() {
        return Err(format!("ファイルが見つかりません: {}", p.display()));
    }
    let (w, h) = kiln_core::export::image_size(p).ok_or("画像として読めません（PNG・JPEG・WebP のファイルにしてください）")?;
    let _ = app.asset_protocol_scope().allow_file(p);
    let size = rokuro::pick_size(tier, w, h);
    let spec = tier.spec();
    let frames = rokuro::normalize_frames(tier, frames.unwrap_or(spec.frames));
    let estimate_ms = state
        .store
        .lock()
        .unwrap()
        .clip_time_estimate(tier.key(), size.width, size.height, frames, fast)
        .ok()
        .flatten();
    Ok(Plan {
        source_width: w,
        source_height: h,
        size,
        crop: rokuro::center_crop(w, h, size),
        frames,
        fps: spec.fps,
        estimate_ms,
    })
}

#[tauri::command]
pub async fn rokuro_setup_status(app: AppHandle) -> Result<SetupStatus, String> {
    Ok(rokuro_setup::status(&app).await)
}

/// standard・high・fast のモデルを入れる（ダウンロードの進み具合は download-update）。
#[tauri::command]
pub fn rokuro_setup_install(app: AppHandle, set: String) -> Result<Vec<String>, String> {
    let set = Set::from_key(&set).ok_or("入れるものの名前が違います")?;
    rokuro_setup::install_models(&app, set)
}

/// 拡張ノード ComfyUI-GGUF を入れる（数分かかる）。
#[tauri::command]
pub async fn rokuro_install_gguf(app: AppHandle) -> Result<String, String> {
    tauri::async_runtime::spawn_blocking(move || rokuro_setup::install_gguf_node(&app))
        .await
        .map_err(|e| e.to_string())?
}

// ---- 窯出しの動画 ----

#[tauri::command]
pub fn list_clips(state: State<'_, AppState>, filter: ClipFilter) -> Result<Vec<Clip>, String> {
    state.store.lock().unwrap().clips(&filter).map_err(|e| e.to_string())
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ClipCounts {
    pub shaped: u32,
    pub slumped: u32,
    pub adopted: u32,
    pub failed: u32,
}

#[tauri::command]
pub fn clip_counts(state: State<'_, AppState>) -> Result<ClipCounts, String> {
    let (shaped, slumped, adopted, failed) = state.store.lock().unwrap().clip_counts().map_err(|e| e.to_string())?;
    Ok(ClipCounts { shaped, slumped, adopted, failed })
}

/// 画像ごとの動画の本数（あるものだけ）。
#[tauri::command]
pub fn clip_counts_by_image(state: State<'_, AppState>, ids: Vec<i64>) -> Result<Vec<(i64, u32)>, String> {
    state.store.lock().unwrap().clip_counts_by_image(&ids).map_err(|e| e.to_string())
}

#[tauri::command]
pub fn get_clip(state: State<'_, AppState>, id: i64) -> Result<Option<Clip>, String> {
    state.store.lock().unwrap().clip(id).map_err(|e| e.to_string())
}

/// 挽き上がり ⇔ へたり（shaped・slumped）。
#[tauri::command]
pub fn set_clip_verdict(state: State<'_, AppState>, id: i64, verdict: String) -> Result<(), String> {
    if verdict != clips::SHAPED && verdict != clips::SLUMPED {
        return Err("判定は shaped か slumped です".into());
    }
    state.store.lock().unwrap().set_clip_verdict(id, &verdict).map_err(|e| e.to_string())
}

#[tauri::command]
pub fn set_clip_adopted(state: State<'_, AppState>, id: i64, adopted: bool) -> Result<(), String> {
    state.store.lock().unwrap().set_clip_adopted(id, adopted).map_err(|e| e.to_string())
}

#[tauri::command]
pub fn set_clip_rating(state: State<'_, AppState>, id: i64, rating: u8) -> Result<(), String> {
    state.store.lock().unwrap().set_clip_rating(id, rating).map_err(|e| e.to_string())
}

fn clip_files(c: &Clip) -> Vec<std::path::PathBuf> {
    // つないだ動画のサムネイルは前の動画のもの（そちらで消す）
    let mut v = vec![c.path.clone()];
    if c.source_kind != "join" {
        v.extend(c.thumb_path.clone());
    }
    v.extend(c.last_frame_path.clone().filter(|_| c.source_kind != "join"));
    v.into_iter()
        .filter(|p| !p.is_empty())
        .map(std::path::PathBuf::from)
        .filter(|p| p.is_file())
        .collect()
}

/// 動画をごみ箱へ移す（記録は判定の見直しのために残す）。
#[tauri::command]
pub fn delete_clips(state: State<'_, AppState>, ids: Vec<i64>) -> Result<usize, String> {
    let list: Vec<Clip> = {
        let store = state.store.lock().unwrap();
        ids.iter().filter_map(|id| store.clip(*id).ok().flatten()).collect()
    };
    let files: Vec<std::path::PathBuf> = list.iter().flat_map(clip_files).collect();
    if !files.is_empty() {
        trash::delete_all(&files).map_err(|e| format!("ごみ箱へ移せませんでした: {e}"))?;
    }
    let ids: Vec<i64> = list.iter().map(|c| c.id).collect();
    state.store.lock().unwrap().mark_clips_deleted(&ids).map_err(|e| e.to_string())
}

/// へたりの動画（★も採用もないもの）をまとめてごみ箱へ。`apply` が false なら数えるだけ。
#[tauri::command]
pub fn clean_slumped_clips(state: State<'_, AppState>, apply: bool) -> Result<(usize, u64), String> {
    let rows = state.store.lock().unwrap().slumped_clip_files().map_err(|e| e.to_string())?;
    let mut bytes = 0u64;
    let mut files = Vec::new();
    for (_, path, thumb, last) in &rows {
        for p in [Some(path.clone()), thumb.clone(), last.clone()].into_iter().flatten() {
            if let Ok(m) = std::fs::metadata(&p) {
                bytes += m.len();
                files.push(std::path::PathBuf::from(p));
            }
        }
    }
    if apply {
        if !files.is_empty() {
            trash::delete_all(&files).map_err(|e| format!("ごみ箱へ移せませんでした: {e}"))?;
        }
        let ids: Vec<i64> = rows.iter().map(|r| r.0).collect();
        state.store.lock().unwrap().mark_clips_deleted(&ids).map_err(|e| e.to_string())?;
    }
    Ok((rows.len(), bytes))
}

/// 続きを挽く（`now` なら窯が空いていればすぐ、ほかは予約に入れる）。返すのは（すぐ挽いたか、仕事またはキューの id）。
#[tauri::command]
pub fn rokuro_continue(app: AppHandle, id: i64, motion: Option<String>, now: bool) -> Result<(bool, i64), String> {
    let clip = app
        .state::<AppState>()
        .store
        .lock()
        .unwrap()
        .clip(id)
        .map_err(|e| e.to_string())?
        .ok_or("動画が見つかりません")?;
    let req = run::continue_request(&clip, motion)?;
    start_or_enqueue(app, req, now)
}

/// 同じ設定で挽き直す（シードは変える）。
#[tauri::command]
pub fn rokuro_rethrow(app: AppHandle, id: i64, now: bool) -> Result<(bool, i64), String> {
    let clip = app
        .state::<AppState>()
        .store
        .lock()
        .unwrap()
        .clip(id)
        .map_err(|e| e.to_string())?
        .ok_or("動画が見つかりません")?;
    let req = run::rethrow_request(&clip)?;
    start_or_enqueue(app, req, now)
}

fn start_or_enqueue(app: AppHandle, req: RokuroRequest, now: bool) -> Result<(bool, i64), String> {
    if now && !app.state::<AppState>().running.load(Ordering::SeqCst) {
        let label = run::default_label(&req);
        return run::start(app, req, &label).map(|id| (true, id));
    }
    rokuro_enqueue(app, req, None, None).map(|id| (false, id))
}

/// ファイルがあるか（窯出しで、消えた動画を見分ける）。
#[tauri::command]
pub fn clip_file_exists(path: String) -> bool {
    Path::new(&path).is_file()
}
