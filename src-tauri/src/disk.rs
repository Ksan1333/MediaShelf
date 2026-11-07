//! ディスク管理: 画像フォルダなどの使用量と、棄却した画像の片付け（ごみ箱へ）。

use std::path::Path;

use kiln_core::disk::{self, Bucket};
use serde::Serialize;
use tauri::{AppHandle, Manager};

use crate::{AppState, runner::now_secs};

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Usage {
    pub fired: Bucket,
    pub rejected: Bucket,
    pub upscaled: Bucket,
    pub tryout: Bucket,
    pub exports: Bucket,
    pub backups: Bucket,
    /// 画像フォルダ全体（記録にないファイルも含む）
    pub images_total: Bucket,
    pub images_dir: String,
}

pub fn usage(app: &AppHandle) -> Result<Usage, String> {
    let state = app.state::<AppState>();
    let (files, settings) = {
        let store = state.store.lock().unwrap();
        (
            store.image_files().map_err(|e| e.to_string())?,
            store.settings().map_err(|e| e.to_string())?,
        )
    };
    let fired = disk::files_size(
        files
            .iter()
            .filter(|f| f.0 == "fired")
            .map(|f| f.1.as_str()),
    );
    let rejected = disk::files_size(
        files
            .iter()
            .filter(|f| f.0 != "fired")
            .map(|f| f.1.as_str()),
    );
    let upscaled = disk::files_size(files.iter().filter_map(|f| f.2.as_deref()));
    let mut tryout = Bucket::default();
    if let Ok(rd) = std::fs::read_dir(&state.images_dir()) {
        for e in rd.flatten() {
            if e.file_name().to_string_lossy().starts_with("xy-") {
                let b = disk::dir_size(&e.path());
                tryout.files += b.files;
                tryout.bytes += b.bytes;
            }
        }
    }
    let exports = disk::dir_size(&crate::postproc::export_dir(app, &settings.export_dir));
    let backups = disk::dir_size(&if settings.backup_dir.trim().is_empty() {
        kiln_core::backup::default_root(&state.work_dir())
    } else {
        settings.backup_dir.trim().into()
    });
    Ok(Usage {
        fired,
        rejected,
        upscaled,
        tryout,
        exports,
        backups,
        images_total: disk::dir_size(&state.images_dir()),
        images_dir: state.images_dir().display().to_string(),
    })
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Cleanup {
    pub images: u32,
    pub files: u64,
    pub bytes: u64,
    pub failed: Vec<String>,
}

/// `days` 日より前に焼いた、★なしの棄却画像。`apply` が false なら数えるだけ。
pub fn clean_rejected(app: &AppHandle, days: u32, apply: bool) -> Result<Cleanup, String> {
    let state = app.state::<AppState>();
    if apply && state.running.load(std::sync::atomic::Ordering::SeqCst) {
        return Err("焼成中は片付けられません".into());
    }
    let before = now_secs() - i64::from(days) * 86_400;
    let rows = state
        .store
        .lock()
        .unwrap()
        .deletable_rejected(before)
        .map_err(|e| e.to_string())?;
    let mut out = Cleanup {
        images: 0,
        files: 0,
        bytes: 0,
        failed: Vec::new(),
    };
    let mut done = Vec::new();
    for (id, path, upscaled) in rows {
        let paths: Vec<String> = std::iter::once(path).chain(upscaled).collect();
        // 画像フォルダの外のファイルには触れない
        let inside = paths
            .iter()
            .all(|p| Path::new(p).starts_with(&state.images_dir()));
        if !inside {
            out.failed.push(format!(
                "画像フォルダの外にあるため残しました: {}",
                paths[0]
            ));
            continue;
        }
        let size = disk::files_size(paths.iter().map(String::as_str));
        if apply {
            let existing: Vec<&String> = paths.iter().filter(|p| Path::new(p).exists()).collect();
            if !existing.is_empty() {
                if let Err(e) = trash::delete_all(&existing) {
                    out.failed.push(format!("{}: {e}", paths[0]));
                    continue;
                }
            }
            done.push(id);
        }
        out.images += 1;
        out.files += size.files;
        out.bytes += size.bytes;
    }
    if apply {
        state
            .store
            .lock()
            .unwrap()
            .mark_files_deleted(&done)
            .map_err(|e| e.to_string())?;
    }
    Ok(out)
}
