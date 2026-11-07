//! 素材（モデル・LoRA）: Civitai の検索とダウンロード、手持ちの一覧と照合、API トークンの保存。
//!
//! トークンは DB や設定ファイルではなく、OS の資格情報ストア（Windows 資格情報マネージャーなど）に保存する。

use std::{
    collections::HashMap,
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::Instant,
};

use kiln_core::{
    civitai::{self, CivitaiClient, CivitaiError, CivitaiModel, SearchPage, SearchQuery},
    models::{self, LocalModel, Sidecar},
    settings::Settings,
};
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};
use tokio::sync::Semaphore;

use crate::AppState;

const KEYRING_SERVICE: &str = "Kiln";
const KEYRING_USER: &str = "civitai-api-token";

fn entry() -> Result<keyring::Entry, String> {
    keyring::Entry::new(KEYRING_SERVICE, KEYRING_USER)
        .map_err(|e| format!("資格情報ストアを使えません: {e}"))
}

pub fn token() -> Option<String> {
    entry()
        .ok()?
        .get_password()
        .ok()
        .filter(|t| !t.trim().is_empty())
}

pub fn set_token(token: &str) -> Result<(), String> {
    entry()?
        .set_password(token.trim())
        .map_err(|e| format!("トークンを保存できません: {e}"))
}

pub fn clear_token() -> Result<(), String> {
    match entry()?.delete_credential() {
        Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
        Err(e) => Err(format!("トークンを削除できません: {e}")),
    }
}

/// ダウンロードの管理（同時に2件まで、1件ずつ中止できる）。
pub struct Downloads {
    pub limit: Arc<Semaphore>,
    pub cancels: Mutex<HashMap<String, Arc<AtomicBool>>>,
}

impl Downloads {
    pub fn new() -> Self {
        Self {
            limit: Arc::new(Semaphore::new(2)),
            cancels: Mutex::new(HashMap::new()),
        }
    }
}

fn settings(app: &AppHandle) -> Settings {
    app.state::<AppState>()
        .store
        .lock()
        .unwrap()
        .settings()
        .unwrap_or_default()
}

pub async fn search(app: &AppHandle, q: SearchQuery) -> Result<SearchPage, String> {
    let s = settings(app);
    CivitaiClient::new(s.civitai_base, token())
        .search(&q)
        .await
        .map_err(|e| e.to_string())
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DownloadRequest {
    pub model: CivitaiModel,
    pub version_id: u64,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct DownloadUpdate {
    pub key: String,
    pub name: String,
    /// waiting / downloading / done / error / cancelled
    pub state: &'static str,
    pub received: u64,
    pub total: Option<u64>,
    pub dest: String,
    pub message: Option<String>,
}

/// ダウンロードを始める。戻り値は中止に使うキー。配置先は ComfyUI の models 以下。
pub fn start_download(app: AppHandle, req: DownloadRequest) -> Result<String, String> {
    let s = settings(&app);
    let root = s
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください")?;
    let version = req
        .model
        .versions
        .iter()
        .find(|v| v.id == req.version_id)
        .ok_or("バージョンが見つかりません")?
        .clone();
    let file = version
        .main_file()
        .ok_or("ダウンロードできるファイルがありません")?
        .clone();
    if !file.is_safe() && !s.allow_pickle {
        return Err(format!(
            "「{}」は .safetensors 以外の形式です。任意のコードを実行される恐れがあるため、既定ではダウンロードしません（設定で許可できます）",
            file.name
        ));
    }
    let dir = models::destination_dir(
        &root,
        &req.model.kind,
        &version.base_model,
        s.models_by_base,
    )
    .ok_or_else(|| format!("{} の配置先はまだ対応していません", req.model.kind))?;
    let dest: PathBuf = dir.join(models::sanitize_name(&file.name));
    if dest.exists() {
        return Err(format!("すでに配置済みです: {}", dest.display()));
    }
    let tok = token().ok_or(CivitaiError::NeedToken.to_string())?;

    let key = format!("{}-{}", version.id, file.id);
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let state = app.state::<AppState>();
        let mut map = state.downloads.cancels.lock().unwrap();
        if map.contains_key(&key) {
            return Err("このファイルはダウンロード中です".into());
        }
        map.insert(key.clone(), cancel.clone());
    }

    let limit = app.state::<AppState>().downloads.limit.clone();
    let name = format!("{}（{}）", req.model.name, version.name);
    let base = DownloadUpdate {
        key: key.clone(),
        name,
        state: "waiting",
        received: 0,
        total: None,
        dest: dest.display().to_string(),
        message: None,
    };
    let _ = app.emit("download-update", base.clone());

    tauri::async_runtime::spawn(async move {
        let _permit = limit.acquire_owned().await;
        let client = CivitaiClient::new(s.civitai_base.clone(), Some(tok));
        let mut last_emit = Instant::now();
        let progress_app = app.clone();
        let progress_base = base.clone();
        let result = client
            .download(
                &file.download_url,
                &dest,
                file.sha256.as_deref(),
                |received, total| {
                    // 通知は 0.3 秒に1回まで
                    if last_emit.elapsed().as_millis() >= 300 || Some(received) == total {
                        last_emit = Instant::now();
                        let _ = progress_app.emit(
                            "download-update",
                            DownloadUpdate {
                                state: "downloading",
                                received,
                                total,
                                ..progress_base.clone()
                            },
                        );
                    }
                },
                || cancel.load(Ordering::SeqCst),
            )
            .await;

        let update = match result {
            Ok(digest) => {
                let sidecar = Sidecar {
                    model_id: req.model.id,
                    version_id: version.id,
                    model_name: req.model.name.clone(),
                    version_name: version.name.clone(),
                    kind: req.model.kind.clone(),
                    base_model: version.base_model.clone(),
                    trained_words: version.trained_words.clone(),
                    sha256: digest,
                    license: req.model.license_label().to_string(),
                    url: format!(
                        "https://civitai.com/models/{}?modelVersionId={}",
                        req.model.id, version.id
                    ),
                    preview_url: version.preview_url.clone(),
                };
                let msg = models::write_sidecar(&dest, &sidecar)
                    .err()
                    .map(|e| format!("付随情報を保存できませんでした: {e}"));
                DownloadUpdate {
                    state: "done",
                    message: msg,
                    ..base.clone()
                }
            }
            Err(CivitaiError::Cancelled) => DownloadUpdate {
                state: "cancelled",
                message: Some("中止しました（途中から再開できます）".into()),
                ..base.clone()
            },
            Err(e) => DownloadUpdate {
                state: "error",
                message: Some(e.to_string()),
                ..base.clone()
            },
        };
        let _ = app.emit("download-update", update);
        app.state::<AppState>()
            .downloads
            .cancels
            .lock()
            .unwrap()
            .remove(&base.key);
    });
    Ok(key)
}

pub fn cancel_download(app: &AppHandle, key: &str) {
    if let Some(flag) = app
        .state::<AppState>()
        .downloads
        .cancels
        .lock()
        .unwrap()
        .get(key)
    {
        flag.store(true, Ordering::SeqCst);
    }
}

pub fn local_models(app: &AppHandle) -> Result<Vec<LocalModel>, String> {
    let root = settings(app)
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください")?;
    if !root.is_dir() {
        return Err(format!(
            "models フォルダが見つかりません: {}",
            root.display()
        ));
    }
    Ok(models::scan_models(&root))
}

/// 手持ちのモデルのハッシュを計算して Civitai で照合し、付随情報を保存する。
pub async fn identify(app: &AppHandle, path: String) -> Result<Option<Sidecar>, String> {
    let root = settings(app)
        .models_root()
        .ok_or("ComfyUI のインストール先が未設定です")?;
    let p = PathBuf::from(&path);
    // models フォルダの外のファイルは扱わない
    let canon = p.canonicalize().map_err(|e| e.to_string())?;
    if !canon.starts_with(root.canonicalize().map_err(|e| e.to_string())?) {
        return Err("ComfyUI の models フォルダ内のファイルだけを照合できます".into());
    }
    let digest = tauri::async_runtime::spawn_blocking(move || civitai::file_sha256(&canon))
        .await
        .map_err(|e| e.to_string())?
        .map_err(|e| e.to_string())?;
    let s = settings(app);
    let found = CivitaiClient::new(s.civitai_base, token())
        .by_hash(&digest)
        .await
        .map_err(|e| e.to_string())?;
    let Some((version, model_id, model_name, kind)) = found else {
        return Ok(None);
    };
    let sidecar = Sidecar {
        model_id,
        version_id: version.id,
        model_name,
        version_name: version.name.clone(),
        kind,
        base_model: version.base_model.clone(),
        trained_words: version.trained_words.clone(),
        sha256: digest,
        license: String::new(),
        url: format!(
            "https://civitai.com/models/{model_id}?modelVersionId={}",
            version.id
        ),
        preview_url: version.preview_url.clone(),
    };
    models::write_sidecar(&p, &sidecar).map_err(|e| e.to_string())?;
    Ok(Some(sidecar))
}
