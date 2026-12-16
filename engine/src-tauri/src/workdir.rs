//! 作業フォルダ: 焼いた画像・書き出し・バックアップを置く場所。設定で変えられる。
//! DB と設定そのものは、場所を探せるようにアプリのデータフォルダに置いたまま。

use std::path::{Path, PathBuf};

use serde::Serialize;
use tauri::{AppHandle, Manager};

use crate::AppState;

/// 設定の値から作業フォルダを決める。空か、作れない場所ならアプリのデータフォルダ。
pub fn resolve(configured: &str, data_dir: &Path) -> PathBuf {
    let c = configured.trim();
    if c.is_empty() {
        return data_dir.to_path_buf();
    }
    let p = PathBuf::from(c);
    if std::fs::create_dir_all(p.join("images")).is_ok() {
        p
    } else {
        data_dir.to_path_buf()
    }
}

/// 画面で画像を表示できるように、作業フォルダの images を許可する（設定の asset の範囲は既定の場所だけのため）。
pub fn allow_assets(app: &AppHandle, work_dir: &Path) {
    let _ = app
        .asset_protocol_scope()
        .allow_directory(work_dir.join("images"), true);
    // ろくろの動画（窯出し・ろくろの画面で再生する）
    let _ = app.asset_protocol_scope().allow_directory(work_dir.join("videos"), true);
}

/// 記録にある画像の置き場もすべて表示を許可する（作業フォルダを変えて、画像を移さなかった場合のため）。
/// 許可するのは images フォルダ（その下に run-N などがあるもの）だけ。
pub fn allow_recorded(app: &AppHandle, roots: &[PathBuf]) {
    for r in roots {
        if r.file_name().is_some_and(|n| n == "images") && r.is_dir() {
            let _ = app.asset_protocol_scope().allow_directory(r, true);
        }
    }
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Changed {
    pub work_dir: String,
    pub moved: u32,
    /// 移し先に同じ名前があったため、元の場所に残したファイルの数
    pub left: usize,
    pub paths_rebased: usize,
}

pub fn change(app: &AppHandle, path: &str, move_images: bool) -> Result<Changed, String> {
    let state = app.state::<AppState>();
    let new_dir = if path.trim().is_empty() {
        state.data_dir.clone()
    } else {
        PathBuf::from(path.trim())
    };
    if !new_dir.is_absolute() {
        return Err(
            "作業フォルダは、ドライブから始まる場所（例: D:\\Kiln）で指定してください".into(),
        );
    }
    if state
        .running
        .swap(true, std::sync::atomic::Ordering::SeqCst)
    {
        return Err("焼成中は作業フォルダを変えられません".into());
    }
    let result = (|| {
        let new_images = new_dir.join("images");
        std::fs::create_dir_all(&new_images).map_err(|e| format!("フォルダを作れません: {e}"))?;
        let probe = new_images.join(".kiln-write-test");
        std::fs::write(&probe, b"ok")
            .and_then(|_| std::fs::remove_file(&probe))
            .map_err(|e| format!("このフォルダには書き込めません: {e}"))?;

        let old_images = state.images_dir();
        // 移し先が今の画像フォルダの中（またはその逆）だと、移す途中で自分自身を移すことになる
        let canon = |p: &Path| p.canonicalize().unwrap_or_else(|_| p.to_path_buf());
        let (a, b) = (canon(&old_images), canon(&new_images));
        if a != b && (b.starts_with(&a) || a.starts_with(&b)) {
            return Err("今の画像フォルダの中（または外側）は、作業フォルダにできません".into());
        }

        let (mut moved, mut left, mut paths_rebased) = (0, 0, 0);
        if move_images && a != b {
            let (m, skipped) = kiln_core::backup::move_tree(&old_images, &new_images)
                .map_err(|e| format!("画像を移せません: {e}"))?;
            moved = m;
            left = skipped.len();
            let store = state.store.lock().unwrap();
            paths_rebased = store
                .rebase_image_paths(
                    &old_images.display().to_string(),
                    &new_images.display().to_string(),
                )
                .map_err(|e| e.to_string())?;
            // 移せずに元の場所に残したものは、記録も元の場所に戻す
            for old in &skipped {
                if let Ok(rel) = old.strip_prefix(&old_images) {
                    let _ = store.rebase_image_paths(
                        &new_images.join(rel).display().to_string(),
                        &old.display().to_string(),
                    );
                }
            }
        }

        // ろくろの動画も一緒に移す（画像と同じ決まり）
        let old_videos = state.work_dir().join("videos");
        let new_videos = new_dir.join("videos");
        if move_images && old_videos.is_dir() && canon(&old_videos) != canon(&new_videos) {
            let (m, skipped) = kiln_core::backup::move_tree(&old_videos, &new_videos)
                .map_err(|e| format!("動画を移せません: {e}"))?;
            moved += m;
            left += skipped.len();
            let store = state.store.lock().unwrap();
            paths_rebased += store
                .rebase_clip_paths(&old_videos.display().to_string(), &new_videos.display().to_string())
                .map_err(|e| e.to_string())?;
            for old in &skipped {
                if let Ok(rel) = old.strip_prefix(&old_videos) {
                    let _ = store.rebase_clip_paths(&new_videos.join(rel).display().to_string(), &old.display().to_string());
                }
            }
        }

        {
            let store = state.store.lock().unwrap();
            let mut s = store.settings().map_err(|e| e.to_string())?;
            s.work_dir = if new_dir == state.data_dir {
                String::new()
            } else {
                new_dir.display().to_string()
            };
            store.save_settings(&s).map_err(|e| e.to_string())?;
        }
        *state.work_dir.write().unwrap() = new_dir.clone();
        allow_assets(app, &new_dir);
        Ok(Changed {
            work_dir: new_dir.display().to_string(),
            moved,
            left,
            paths_rebased,
        })
    })();
    state
        .running
        .store(false, std::sync::atomic::Ordering::SeqCst);
    result
}
