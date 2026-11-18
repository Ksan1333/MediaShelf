//! 後処理: アップスケール（ComfyUI のアップスケールモデル）と書き出し。

use std::{
    path::{Path, PathBuf},
    sync::atomic::Ordering,
    time::Duration,
};

use kiln_core::{
    comfy::ComfyClient,
    export::{self, ExportOptions},
    settings::Settings,
    store::ImageRecord,
    thermal::ThermalConfig,
    workflow,
};
use serde::Serialize;
use tauri::{AppHandle, Manager};

use crate::AppState;

/// 焼成用の「実行中」フラグを、関数を抜けるときに必ず下ろす。
struct Busy<'a>(&'a std::sync::atomic::AtomicBool);
impl Drop for Busy<'_> {
    fn drop(&mut self) {
        self.0.store(false, Ordering::SeqCst);
    }
}

fn stem_of(path: &Path) -> String {
    path.file_stem()
        .map(|s| s.to_string_lossy().into_owned())
        .unwrap_or_else(|| "kiln".into())
}

/// 画像1枚をアップスケールし、元の画像の隣に保存して記録する。
pub async fn upscale(app: &AppHandle, base_url: &str, id: i64) -> Result<ImageRecord, String> {
    let state = app.state::<AppState>();
    let (img, settings) = {
        let store = state.store.lock().unwrap();
        (
            store
                .image(id)
                .map_err(|e| e.to_string())?
                .ok_or("画像が見つかりません")?,
            store.settings().map_err(|e| e.to_string())?,
        )
    };
    // 窯がすでに熱いときは始めない（アップスケールは短いので、途中での見張りはしない）
    let pause_c = settings
        .thermal
        .clone()
        .unwrap_or_else(ThermalConfig::default)
        .pause_c;
    if let Some(r) = state.gpu.lock().unwrap().read() {
        if r.temp_c >= pause_c {
            return Err(format!(
                "窯が熱いため（{:.0}°C）、冷めてからアップスケールしてください",
                r.temp_c
            ));
        }
    }
    if state.running.swap(true, Ordering::SeqCst) {
        return Err("焼成中はアップスケールできません".into());
    }
    let _busy = Busy(&state.running);

    let client = ComfyClient::new(base_url, "kiln");
    upscale_saved(app, &client, &settings, id, &img.path).await?;
    let store = state.store.lock().unwrap();
    store
        .image(id)
        .map_err(|e| e.to_string())?
        .ok_or_else(|| "画像が見つかりません".into())
}

/// 画像1枚を ComfyUI のアップスケールモデルで大きくし、元の画像の隣に保存して記録する。保存したファイルのパスを返す。
/// 窯出しの「アップスケール」と、焼成の「焼き上がったらアップスケールする」で使う（焼成中の旗と窯の温度は呼ぶ側で見る）。
/// 焼成の中から呼ぶときは、焼成とは別の client_id の `client` を渡す（焼成の 1 枚の進み具合に混ざらないように）。
pub async fn upscale_saved(
    app: &AppHandle,
    client: &ComfyClient,
    settings: &Settings,
    id: i64,
    path: &str,
) -> Result<String, String> {
    let models = client
        .list_upscale_models()
        .await
        .map_err(|e| e.to_string())?;
    let model = if settings.upscale_model.is_empty() {
        models
            .first()
            .cloned()
            .ok_or("ComfyUI の upscale_models フォルダにアップスケールモデルがありません。サイトの画面の Hugging Face・Civitai で、アップスケーラー（4x-UltraSharp など）を入れてください（種類は「Upscaler」）")?
    } else if models.contains(&settings.upscale_model) {
        settings.upscale_model.clone()
    } else {
        return Err(format!(
            "アップスケールモデル「{}」が ComfyUI に見つかりません",
            settings.upscale_model
        ));
    };

    let original_path = PathBuf::from(path);
    let original =
        std::fs::read(&original_path).map_err(|e| format!("元の画像を読めません: {e}"))?;
    let name = client
        .upload_image(original.clone(), &format!("{id}.png"), "kiln")
        .await
        .map_err(|e| e.to_string())?;
    let graph = workflow::upscale_graph(&name, &model, "kiln/upscale");
    let result = client
        .run_to_completion(&graph, Duration::from_millis(800), Duration::from_secs(900))
        .await
        .map_err(|e| e.to_string())?;
    let first = result
        .images
        .first()
        .ok_or("アップスケールの結果に画像がありません")?;
    let upscaled = client.fetch_image(first).await.map_err(|e| e.to_string())?;

    let factor = settings.upscale_factor;
    let png = tauri::async_runtime::spawn_blocking(move || {
        export::finish_upscale(&original, &upscaled, factor)
    })
    .await
    .map_err(|e| e.to_string())?
    .map_err(|e| e.to_string())?;
    let dir = original_path.parent().ok_or("保存先がわかりません")?;
    let out = export::unique_path(
        dir,
        &format!("{}-up{}x", stem_of(&original_path), factor),
        "png",
    );
    std::fs::write(&out, png).map_err(|e| format!("画像を保存できません: {e}"))?;
    let out = out.display().to_string();
    app.state::<AppState>()
        .store
        .lock()
        .unwrap()
        .set_upscaled(id, &out)
        .map_err(|e| e.to_string())?;
    Ok(out)
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ExportResult {
    pub dir: String,
    pub written: Vec<String>,
    /// 書き出せなかったもの（ファイル名: 理由）
    pub failed: Vec<String>,
}

pub fn export_dir(app: &AppHandle, configured: &str) -> PathBuf {
    if configured.trim().is_empty() {
        app.state::<AppState>().work_dir().join("exports")
    } else {
        PathBuf::from(configured.trim())
    }
}

/// 画像をまとめて書き出す。`opts` を省略すると設定画面の値を使う。
pub async fn export_images(
    app: &AppHandle,
    ids: Vec<i64>,
    opts: Option<ExportOptions>,
) -> Result<ExportResult, String> {
    let state = app.state::<AppState>();
    let (images, settings) = {
        let store = state.store.lock().unwrap();
        (
            store.images_by_ids(&ids).map_err(|e| e.to_string())?,
            store.settings().map_err(|e| e.to_string())?,
        )
    };
    if images.is_empty() {
        return Err("書き出す画像がありません".into());
    }
    let opts = opts.unwrap_or(settings.export.clone());
    opts.validate().map_err(|e| e.to_string())?;
    let dir = export_dir(app, &settings.export_dir);
    std::fs::create_dir_all(&dir).map_err(|e| format!("書き出し先を作れません: {e}"))?;

    let dir2 = dir.clone();
    tauri::async_runtime::spawn_blocking(move || {
        let mut written = Vec::new();
        let mut failed = Vec::new();
        for img in images {
            let original = PathBuf::from(&img.path);
            let source = match (&img.upscaled, opts.prefer_upscaled) {
                (Some(up), true) if Path::new(up).exists() => PathBuf::from(up),
                _ => original.clone(),
            };
            // 同じ名前が別の焼成にもあるので、焼成の番号を頭に付ける
            let stem = match img.run_id {
                Some(run) => format!("run{run}-{}", stem_of(&source)),
                None => stem_of(&source),
            };
            let step = || -> Result<PathBuf, String> {
                let src = std::fs::read(&source).map_err(|e| e.to_string())?;
                let meta = if source != original {
                    std::fs::read(&original).ok()
                } else {
                    None
                };
                let bytes = export::export_bytes(&src, meta.as_deref(), &opts)
                    .map_err(|e| e.to_string())?;
                let out = export::unique_path(&dir2, &stem, opts.format.extension());
                std::fs::write(&out, bytes).map_err(|e| e.to_string())?;
                Ok(out)
            };
            match step() {
                Ok(out) => written.push(out.display().to_string()),
                Err(e) => failed.push(format!("{stem}: {e}")),
            }
        }
        Ok(ExportResult {
            dir: dir2.display().to_string(),
            written,
            failed,
        })
    })
    .await
    .map_err(|e| e.to_string())?
}
