//! 素材（モデル・LoRA）: Civitai と Hugging Face からのダウンロードと配置、手持ちの一覧と照合、トークンの保存。
//! 探すのはサイトの画面（Kiln の中で開いたサイト）で行う。
//!
//! トークンは DB や設定ファイルではなく、OS の資格情報ストア（Windows 資格情報マネージャーなど）に保存する。

use std::{
    collections::{HashMap, HashSet},
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};

use kiln_core::{
    civitai::{self, CivitaiClient, CivitaiError, CivitaiModel},
    huggingface::{HfClient, HfError, HfRepo},
    models::{self, LocalModel, Sidecar},
    settings::Settings,
};
use serde::{Deserialize, Serialize};
use crate::host::AppHandle;
use tokio::sync::Semaphore;

use crate::AppState;

const KEYRING_SERVICE: &str = "Kiln";
/// 資格情報ストアでの名前（Civitai の API トークン / Hugging Face のトークン）。
pub const CIVITAI_TOKEN: &str = "civitai-api-token";
pub const HF_TOKEN: &str = "huggingface-token";

fn entry(user: &str) -> Result<keyring::Entry, String> {
    keyring::Entry::new(KEYRING_SERVICE, user)
        .map_err(|e| format!("資格情報ストアを使えません: {e}"))
}

pub fn token_of(user: &str) -> Option<String> {
    entry(user)
        .ok()?
        .get_password()
        .ok()
        .filter(|t| !t.trim().is_empty())
}

pub fn set_token_of(user: &str, token: &str) -> Result<(), String> {
    entry(user)?
        .set_password(token.trim())
        .map_err(|e| format!("トークンを保存できません: {e}"))
}

pub fn clear_token_of(user: &str) -> Result<(), String> {
    match entry(user)?.delete_credential() {
        Ok(()) | Err(keyring::Error::NoEntry) => Ok(()),
        Err(e) => Err(format!("トークンを削除できません: {e}")),
    }
}

/// Civitai の API トークン。
pub fn token() -> Option<String> {
    token_of(CIVITAI_TOKEN)
}

pub fn set_token(token: &str) -> Result<(), String> {
    set_token_of(CIVITAI_TOKEN, token)
}

pub fn clear_token() -> Result<(), String> {
    clear_token_of(CIVITAI_TOKEN)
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

    /// 取っている途中のものがあるか
    pub fn any(&self) -> bool {
        !self.cancels.lock().unwrap().is_empty()
    }
}

pub(crate) fn settings(app: &AppHandle) -> Settings {
    app.state::<AppState>()
        .store
        .lock()
        .unwrap()
        .settings()
        .unwrap_or_default()
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct DownloadRequest {
    pub model: CivitaiModel,
    pub version_id: u64,
    /// ComfyUI の models ではなく、退避先（HDD など。OFF の状態）に置く
    #[serde(default)]
    pub archive: bool,
    /// Civitai のアカウントには反映しない（Civitai の「保存したもの」から取り込むとき。もう Civitai にある）
    #[serde(default)]
    pub skip_civitai_sync: bool,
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
    /// Civitai のモデル（Hugging Face のときは None）
    #[serde(skip_serializing_if = "Option::is_none")]
    pub model_id: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub version_id: Option<u64>,
}

/// ダウンロードを始める。戻り値は中止に使うキー。配置先は ComfyUI の models 以下（退避先を選んだときは退避先）。
pub fn start_download(app: AppHandle, req: DownloadRequest) -> Result<String, String> {
    let s = settings(&app);
    let models_root = s
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください")?;
    let root = if req.archive {
        crate::archive::archive_dir(&app)?
    } else {
        models_root.clone()
    };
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
    if !file.is_safe() {
        return Err(format!(
            "「{}」は .safetensors・.gguf 以外の形式です。読み込むだけでプログラムが動く恐れがあるため、ダウンロードしません",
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
    // ON と OFF の両方に同じものを置かない
    let other = if req.archive { Some(models_root.clone()) } else { s.archive_root() };
    if let (Ok(rel), Some(other)) = (dest.strip_prefix(&root), other) {
        if other.join(rel).exists() {
            return Err(format!(
                "すでに手持ちにあります（{}）: {}",
                if req.archive { "ON・ComfyUI の models" } else { "OFF・退避先" },
                other.join(rel).display()
            ));
        }
    }
    let tok = token().ok_or(CivitaiError::NeedToken.to_string())?;

    let key = format!("{}-{}", version.id, file.id);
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
        model_id: Some(req.model.id),
        version_id: Some(version.id),
    };
    let cancel = register(&app, &base)?;

    crate::host::async_runtime::spawn(async move {
        let permit = limit.acquire_owned().await;
        let client = CivitaiClient::new(s.civitai_base.clone(), Some(tok));
        let result = client
            .download(
                &file.download_url,
                &dest,
                file.sha256.as_deref(),
                progress_emitter(app.clone(), base.clone()),
                || cancel.load(Ordering::SeqCst),
            )
            .await;

        match result {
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
                        "{}/models/{}?modelVersionId={}",
                        s.civitai_base.trim_end_matches('/'),
                        req.model.id,
                        version.id
                    ),
                    preview_url: version.preview_url.clone(),
                    previews: version.previews.clone(),
                    // 検索で取ったタグ（カテゴリーを含む）。LoRA のジャンルを決めるのに使う
                    tags: Some(req.model.tags.clone()),
                };
                let msg = models::write_sidecar(&dest, &sidecar)
                    .err()
                    .map(|e| format!("付随情報を保存できませんでした: {e}"));
                // 置いたモデルが ComfyUI の一覧にすぐ出るように
                refresh_model_dirs(&app);
                finish(&app, &base, "done", msg);
                // Civitai のアカウントにも反映する（設定でコレクションを選んでいれば）。ほかのダウンロードは待たせない
                drop(permit);
                if !req.skip_civitai_sync {
                    crate::civitai_sync::after_model_downloaded(&app, req.model.id, &req.model.name).await;
                }
            }
            Err(CivitaiError::Cancelled) => finish(
                &app,
                &base,
                "cancelled",
                Some("中止しました（途中から再開できます）".into()),
            ),
            Err(e) => finish(&app, &base, "error", Some(e.to_string())),
        }
    });
    Ok(key)
}

/// ダウンロードを受け付ける（中止の印を登録し、「順番待ち」を知らせる）。同じものがダウンロード中ならエラー。
fn register(app: &AppHandle, base: &DownloadUpdate) -> Result<Arc<AtomicBool>, String> {
    let cancel = Arc::new(AtomicBool::new(false));
    {
        let state = app.state::<AppState>();
        let mut map = state.downloads.cancels.lock().unwrap();
        if map.contains_key(&base.key) {
            return Err("このファイルはダウンロード中です".into());
        }
        map.insert(base.key.clone(), cancel.clone());
    }
    let _ = app.emit("download-update", base.clone());
    Ok(cancel)
}

/// 進み具合を画面に知らせる（0.3 秒に1回まで）。
fn progress_emitter(app: AppHandle, base: DownloadUpdate) -> impl FnMut(u64, Option<u64>) {
    let mut last_emit = Instant::now();
    move |received, total| {
        if last_emit.elapsed().as_millis() >= 300 || Some(received) == total {
            last_emit = Instant::now();
            let _ = app.emit(
                "download-update",
                DownloadUpdate {
                    state: "downloading",
                    received,
                    total,
                    ..base.clone()
                },
            );
        }
    }
}

/// 終わりを知らせ、中止の印を片付ける。
fn finish(app: &AppHandle, base: &DownloadUpdate, state: &'static str, message: Option<String>) {
    let _ = app.emit(
        "download-update",
        DownloadUpdate {
            state,
            message,
            ..base.clone()
        },
    );
    app.state::<AppState>()
        .downloads
        .cancels
        .lock()
        .unwrap()
        .remove(&base.key);
}

// ---- Hugging Face ----

const HF_BASE: &str = "https://huggingface.co";

fn hf_client() -> HfClient {
    HfClient::new(HF_BASE, token_of(HF_TOKEN))
}

pub async fn hf_repo(id: String) -> Result<HfRepo, String> {
    hf_client().repo(&id).await.map_err(|e| e.to_string())
}

#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HfDownloadRequest {
    pub repo: String,
    pub path: String,
    /// 配置先の種類（"Checkpoint" / "LORA" / "VAE" / "Upscaler" など）
    pub kind: String,
    pub base_model: String,
    pub sha256: Option<String>,
    pub license: Option<String>,
}

/// Hugging Face のファイルをダウンロードして、ComfyUI の models 以下に置く。戻り値は中止に使うキー。
pub fn hf_download(app: AppHandle, req: HfDownloadRequest) -> Result<String, String> {
    let s = settings(&app);
    let root = s
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください")?;
    if !models::is_safe_format(&req.path) {
        return Err(format!(
            "「{}」は .safetensors・.gguf 以外の形式です。読み込むだけでプログラムが動く恐れがあるため、ダウンロードしません",
            req.path
        ));
    }
    let dir = models::destination_dir(&root, &req.kind, &req.base_model, s.models_by_base)
        .ok_or_else(|| format!("{} の配置先はまだ対応していません", req.kind))?;
    let dest: PathBuf = dir.join(models::sanitize_name(&req.path));
    if dest.exists() {
        return Err(format!("すでに配置済みです: {}", dest.display()));
    }
    // ON と OFF の両方に同じものを置かない
    if let (Ok(rel), Some(other)) = (dest.strip_prefix(&root), s.archive_root()) {
        if other.join(rel).exists() {
            return Err(format!(
                "すでに手持ちにあります（OFF・退避先）: {}",
                other.join(rel).display()
            ));
        }
    }
    hf_download_to(app, req, dest)
}

/// Hugging Face のファイルを、決めた場所（`dest`。ComfyUI の models の中）にダウンロードする。戻り値は中止に使うキー。
/// ろくろの準備のように、グラフで使う名前のまま置きたいときに使う（ベースモデルのフォルダを作らない）。
pub fn hf_download_to(app: AppHandle, req: HfDownloadRequest, dest: PathBuf) -> Result<String, String> {
    let client = hf_client();
    // 名前の誤りは、ダウンロードを始める前に知らせる
    client.file_url(&req.repo, &req.path).map_err(|e| e.to_string())?;
    if let Some(parent) = dest.parent() {
        std::fs::create_dir_all(parent).map_err(|e| format!("置き場を作れません: {e}"))?;
    }

    let base = DownloadUpdate {
        key: format!("hf:{}/{}", req.repo, req.path),
        name: format!("{}（{}）", req.repo, req.path),
        state: "waiting",
        received: 0,
        total: None,
        dest: dest.display().to_string(),
        message: None,
        model_id: None,
        version_id: None,
    };
    let cancel = register(&app, &base)?;
    let limit = app.state::<AppState>().downloads.limit.clone();
    let key = base.key.clone();
    crate::host::async_runtime::spawn(async move {
        let _permit = limit.acquire_owned().await;
        let result = client
            .download(
                &req.repo,
                &req.path,
                &dest,
                req.sha256.as_deref(),
                progress_emitter(app.clone(), base.clone()),
                || cancel.load(Ordering::SeqCst),
            )
            .await;
        match result {
            Ok(digest) => {
                let sidecar = Sidecar {
                    model_name: req.repo.clone(),
                    version_name: req.path.clone(),
                    kind: req.kind.clone(),
                    base_model: req.base_model.clone(),
                    sha256: digest,
                    license: req.license.clone().unwrap_or_default(),
                    url: format!("{HF_BASE}/{}", req.repo),
                    ..Default::default()
                };
                let msg = models::write_sidecar(&dest, &sidecar)
                    .err()
                    .map(|e| format!("付随情報を保存できませんでした: {e}"));
                // 置いたモデルが ComfyUI の一覧にすぐ出るように
                refresh_model_dirs(&app);
                finish(&app, &base, "done", msg);
            }
            Err(HfError::Cancelled) => finish(
                &app,
                &base,
                "cancelled",
                Some("中止しました（途中から再開できます）".into()),
            ),
            Err(e) => finish(&app, &base, "error", Some(e.to_string())),
        }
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

/// ComfyUI がモデルの一覧を読み直すよう、モデルのフォルダの更新日時を今にする（exFAT のドライブへの備え）。
pub fn refresh_model_dirs(app: &AppHandle) {
    if let Some(root) = settings(app).models_root() {
        models::touch_model_dirs(&root);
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
    let s0 = settings(app);
    let root = s0
        .models_root()
        .ok_or("ComfyUI のインストール先が未設定です")?;
    let p = PathBuf::from(&path);
    // models フォルダと退避先の外のファイルは扱わない
    let canon = p.canonicalize().map_err(|e| e.to_string())?;
    let inside = |r: Option<PathBuf>| {
        r.and_then(|r| r.canonicalize().ok())
            .is_some_and(|r| canon.starts_with(r))
    };
    if !inside(Some(root)) && !inside(s0.archive_root()) {
        return Err("ComfyUI の models フォルダか退避先の中のファイルだけを照合できます".into());
    }
    let digest = crate::host::async_runtime::spawn_blocking(move || civitai::file_sha256(&canon))
        .await
        .map_err(|e| e.to_string())?
        .map_err(|e| e.to_string())?;
    let s = settings(app);
    let site = s.civitai_base.trim_end_matches('/').to_string();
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
        url: format!("{site}/models/{model_id}?modelVersionId={}", version.id),
        preview_url: version.preview_url.clone(),
        previews: version.previews.clone(),
        // ハッシュの照合ではタグが分からない（焼成の画面を開いたときに fill_tags で足す）
        tags: None,
    };
    models::write_sidecar(&p, &sidecar).map_err(|e| e.to_string())?;
    Ok(Some(sidecar))
}

/// この起動で取った Civitai のタグ（モデルの id → タグ。同じモデルの別の版のファイルにも使う）と、取れなかったモデル
static TAGS_GOT: Mutex<Option<HashMap<u64, Vec<String>>>> = Mutex::new(None);
static TAGS_FAILED: Mutex<Option<HashSet<u64>>> = Mutex::new(None);

/// LoRA の付随情報に、Civitai のタグ（カテゴリーを含む）を書き足す（LoRA のジャンルを決めるため。genre.rs）。
/// まだタグを取っていない（tags がない）ものだけ。`paths` は手持ちのモデルのファイル（ComfyUI の models と退避先の中だけを扱う）。
/// 書き足したもの（ファイル → 決まったジャンル。分からなければ空）を返す（画面は一覧を読み直さずに差し替える）
pub async fn fill_tags(app: &AppHandle, paths: Vec<String>) -> Result<HashMap<String, String>, String> {
    let s0 = settings(app);
    let roots: Vec<PathBuf> = [s0.models_root(), s0.archive_root()]
        .into_iter()
        .flatten()
        .filter_map(|r| r.canonicalize().ok())
        .collect();
    // 公開の情報なので、トークンは送らない
    let client = CivitaiClient::new(s0.civitai_base.clone(), None);
    let mut filled = HashMap::new();
    for path in paths {
        let p = PathBuf::from(&path);
        let inside = p
            .canonicalize()
            .is_ok_and(|c| roots.iter().any(|r| c.starts_with(r)));
        if !inside {
            continue;
        }
        let Some(mut side) = models::read_sidecar(&p) else {
            continue;
        };
        if side.model_id == 0 || side.tags.is_some() {
            continue;
        }
        let id = side.model_id;
        let known = TAGS_GOT.lock().unwrap().get_or_insert_with(HashMap::new).get(&id).cloned();
        let tags = match known {
            Some(t) => t,
            None => {
                if TAGS_FAILED.lock().unwrap().get_or_insert_with(HashSet::new).contains(&id) {
                    continue;
                }
                let got = client.model(id).await;
                // Civitai に続けて頼みすぎない
                tokio::time::sleep(Duration::from_millis(250)).await;
                match got {
                    Ok(m) => {
                        TAGS_GOT.lock().unwrap().get_or_insert_with(HashMap::new).insert(id, m.tags.clone());
                        m.tags
                    }
                    // 回数の制限・混み合いなら、今回はここまで（次に開いたときに続きを取る）
                    Err(CivitaiError::RateLimited | CivitaiError::Busy(_)) => break,
                    // 消されたモデルなど。この起動ではもう取りに行かない
                    Err(_) => {
                        TAGS_FAILED.lock().unwrap().get_or_insert_with(HashSet::new).insert(id);
                        continue;
                    }
                }
            }
        };
        side.tags = Some(tags);
        if models::write_sidecar(&p, &side).is_ok() {
            let genre = kiln_core::genre::auto_genre(&path, Some(&side)).unwrap_or_default();
            filled.insert(path.clone(), genre.to_string());
        }
    }
    Ok(filled)
}

/// この起動で、作例の画像を取りに行った版（取れなかったものも、もう一度は取りに行かない）
static PREVIEW_TRIED: Mutex<Option<HashSet<u64>>> = Mutex::new(None);

/// 作例の画像（素材の画面で参考に並べる 4 枚）がまだない付随情報に、Civitai から取って書き足す。
/// `paths` は手持ちのモデルのファイル（ComfyUI の models と退避先の中だけを扱う）。
/// 書き足したもの（ファイル → 作例の画像）を返す（画面は一覧を読み直さずに差し替える）。
/// 前の版の Kiln でダウンロード・照合したモデルは、作例の画像を 1 枚しか覚えていないため。
pub async fn fill_previews(app: &AppHandle, paths: Vec<String>) -> Result<HashMap<String, Vec<String>>, String> {
    let s0 = settings(app);
    let roots: Vec<PathBuf> = [s0.models_root(), s0.archive_root()]
        .into_iter()
        .flatten()
        .filter_map(|r| r.canonicalize().ok())
        .collect();
    // 公開の情報なので、トークンは送らない
    let client = CivitaiClient::new(s0.civitai_base.clone(), None);
    let mut filled = HashMap::new();
    for path in paths {
        let p = PathBuf::from(&path);
        let inside = p
            .canonicalize()
            .is_ok_and(|c| roots.iter().any(|r| c.starts_with(r)));
        if !inside {
            continue;
        }
        let Some(mut side) = models::read_sidecar(&p) else {
            continue;
        };
        if side.version_id == 0 || !side.previews.is_empty() {
            continue;
        }
        let first = PREVIEW_TRIED
            .lock()
            .unwrap()
            .get_or_insert_with(HashSet::new)
            .insert(side.version_id);
        if !first {
            continue;
        }
        match client.version(side.version_id).await {
            Ok((ver, _)) if !ver.previews.is_empty() => {
                side.previews = ver.previews;
                if side.preview_url.is_none() {
                    side.preview_url = side.previews.first().cloned();
                }
                if models::write_sidecar(&p, &side).is_ok() {
                    filled.insert(path.clone(), side.previews.clone());
                }
            }
            // 回数の制限・混み合いなら、今回はここまで（次に開いたときに続きを取る）
            Err(CivitaiError::RateLimited | CivitaiError::Busy(_)) => {
                PREVIEW_TRIED
                    .lock()
                    .unwrap()
                    .get_or_insert_with(HashSet::new)
                    .remove(&side.version_id);
                break;
            }
            _ => {}
        }
        // Civitai に続けて頼みすぎない
        tokio::time::sleep(Duration::from_millis(250)).await;
    }
    Ok(filled)
}
