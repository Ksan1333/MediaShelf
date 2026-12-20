//! 作例: サイトの画面で保存した Civitai の画像（プロンプト・設定ごと）。レシピ帳の「作例」であとから見る。
//!
//! - 画像は作業フォルダの `images\refs\civitai\<投稿の id>\` に置く（元の大きさと、一覧用の小さい版）。
//!   images の下なので、作業フォルダを移したときも画像と一緒に移り、画面にもそのまま出せる
//! - DB には画像フォルダからの場所を持ち、画面に渡すときに今の場所をつなぐ
//! - 投稿ごと保存するときは、投稿の画像をすべて（生成情報のないものも）取る
//! - 動画も保存する（元の動画と、一覧用に 1 コマを JPEG にした静止画）。動画はファイルに書きながら取る
//! - 保存した画像の投稿の情報（題名・説明・タグ・投稿者）と、投稿者のアカウント（名前・アイコン）も取って覚える。
//!   アイコンは `images\refs\civitai\users\<ユーザーの id>.<拡張子>` に置く。取れなくても画像の保存は失敗にしない
//! - アカウントの「保存したもの」のように数百〜数千枚でも、1 枚ずつ進み具合を知らせ、途中で止められる

use std::{
    collections::{HashMap, HashSet},
    path::{Component, Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicUsize, Ordering},
    },
    time::{SystemTime, UNIX_EPOCH},
};

use kiln_core::{
    civitai::{CivitaiClient, avatar_url},
    civitai_page::{ImageGen, civitai_still_url, is_civitai_image_url},
    similar::{ImageModels, ModelKey, refs_like},
    store::{NewRef, RefAccount, RefImage, RefPost, RefQuery},
};
use serde::{Deserialize, Serialize};
use crate::host::AppHandle;
use tokio::sync::Semaphore;

use crate::{materials, AppState};

/// 保存の仕事。同時に 2 つまで（サムネイルの「保存」を続けて押したとき、Civitai に一度に頼みすぎない）。
pub struct RefJobs {
    limit: Arc<Semaphore>,
    /// 進めている仕事の中止の印
    cancels: Mutex<HashMap<String, Arc<AtomicBool>>>,
    /// 動いている仕事の数（保存のあとに Civitai へ反映している間も含む）
    active: AtomicUsize,
}

/// 仕事が動いている間だけ数える。
struct Working(AppHandle);

impl Working {
    fn begin(app: &AppHandle) -> Self {
        app.state::<RefJobs>().active.fetch_add(1, Ordering::SeqCst);
        Self(app.clone())
    }
}

impl Drop for Working {
    fn drop(&mut self) {
        self.0.state::<RefJobs>().active.fetch_sub(1, Ordering::SeqCst);
    }
}

impl RefJobs {
    /// 動いている仕事があるか。
    pub fn any(&self) -> bool {
        self.active.load(Ordering::SeqCst) > 0
    }

    pub fn new() -> Self {
        Self {
            limit: Arc::new(Semaphore::new(2)),
            cancels: Mutex::new(HashMap::new()),
            active: AtomicUsize::new(0),
        }
    }
}

const SOURCE: &str = "civitai";
/// 投稿者のアイコンを置くフォルダ（作例の置き場の中。投稿のフォルダは数字の名前なので重ならない）
const USERS_DIR: &str = "users";
/// 投稿者のアカウント（名前・アイコン）を取り直すまでの秒数（30 日）
const ACCOUNT_STALE_SECS: i64 = 30 * 24 * 60 * 60;

#[derive(Debug, Clone, Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct SaveRequest {
    /// これらの投稿の画像をすべて保存する
    pub post_ids: Vec<u64>,
    /// これらの画像を保存する
    pub image_ids: Vec<u64>,
    /// image_ids の画像それぞれの投稿を、まるごと保存する
    pub whole_post: bool,
    /// 進み具合の一覧での呼び名（なければ数から作る）
    pub label: Option<String>,
    /// Civitai のアカウントには反映しない（Civitai の「保存したもの」から取り込むとき。もう Civitai にある）
    pub skip_civitai_sync: bool,
}

/// 保存の進み具合（画面の「保存」の一覧と、サムネイルのボタンに出す）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SaveUpdate {
    pub key: String,
    pub label: String,
    /// running / done / error / cancelled
    pub state: &'static str,
    pub total: usize,
    pub done: usize,
    /// 新しく保存した数
    pub saved: usize,
    /// 保存済みだった（または保存できない種類だった）ので飛ばした数
    pub skipped: usize,
    pub failed: usize,
    /// 保存済みになった画像（前から保存済みだったものも含む）
    pub saved_ids: Vec<u64>,
    /// 保存を頼まれた画像（投稿ごとのときは、投稿の画像すべて）。ボタンを「保存中」にする
    pub image_ids: Vec<u64>,
    pub message: Option<String>,
}

/// 画面に渡す作例（ファイルの場所は今の画像フォルダにつないだもの）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RefView {
    #[serde(flatten)]
    pub item: RefImage,
    pub file_path: String,
    pub thumb_path: Option<String>,
}

fn now_secs() -> i64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs() as i64)
        .unwrap_or(0)
}

/// 画像フォルダからの場所が、作例の置き場（refs の下）を出ないか。
fn inside_refs(rel: &str) -> bool {
    let p = Path::new(rel);
    p.starts_with("refs")
        && p.components()
            .all(|c| matches!(c, Component::Normal(_)))
}

fn view(images_dir: &Path, item: RefImage) -> RefView {
    let file_path = images_dir.join(&item.file).display().to_string();
    let thumb_path = item
        .thumb
        .as_ref()
        .map(|t| images_dir.join(t).display().to_string());
    RefView {
        item,
        file_path,
        thumb_path,
    }
}

/// 焼いた画像と同じ設定の作例（近い順）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SameRef {
    #[serde(flatten)]
    pub view: RefView,
    /// プロンプトのタグの重なり（0〜1）
    pub prompt_match: f32,
    /// 同じだった設定（「モデル」「LoRA」「シード」など）
    pub same: Vec<String>,
}

/// 窯出しの焼いた画像と同じ設定の作例を探す（プロンプトのタグの重なりと、モデル・LoRA・シードなど）。
/// 焼いた画像のモデル・LoRA は、手持ちのファイルの付随情報（版の id・ハッシュ）で作例のものと照らし合わせる。
pub fn like_image(app: &AppHandle, image_id: i64, limit: usize) -> Result<Vec<SameRef>, String> {
    let state = app.state::<AppState>();
    let (img, all) = {
        let store = state.store.lock().unwrap();
        let img = store
            .image(image_id)
            .map_err(|e| e.to_string())?
            .ok_or("画像が見つかりません（消された可能性があります）")?;
        let all = store.refs(&RefQuery::default()).map_err(|e| e.to_string())?;
        (img, all)
    };
    if all.is_empty() {
        return Ok(Vec::new());
    }
    let s = materials::settings(app);
    // ON（ComfyUI の models）と OFF（退避先）の両方で、付随情報を探す
    let roots: Vec<PathBuf> = [s.models_root(), s.archive_root()].into_iter().flatten().collect();
    let key = |folder: &str, name: &str| {
        let side = roots
            .iter()
            .find_map(|r| kiln_core::models::read_sidecar(&r.join(folder).join(name)));
        ModelKey::new(name, side.as_ref())
    };
    let models = ImageModels {
        checkpoint: img.checkpoint.as_deref().map(|c| key("checkpoints", c)),
        loras: img.loras.iter().map(|l| key("loras", l)).collect(),
    };
    let images = state.images_dir();
    let mut by_id: HashMap<i64, RefImage> = all.iter().map(|r| (r.id, r.clone())).collect();
    Ok(refs_like(&img, &models, &all, limit)
        .into_iter()
        .filter_map(|m| {
            let r = by_id.remove(&m.ref_id)?;
            Some(SameRef { view: view(&images, r), prompt_match: m.prompt_match, same: m.same })
        })
        .collect())
}

pub fn saved_ids(app: &AppHandle, ids: &[String]) -> Result<Vec<String>, String> {
    app.state::<AppState>()
        .store
        .lock()
        .unwrap()
        .saved_ref_ids(SOURCE, ids)
        .map_err(|e| e.to_string())
}

/// 作例の画像を置くフォルダの、画像フォルダからの場所（`refs\civitai`。中に投稿ごとのフォルダがある）。
fn refs_rel() -> PathBuf {
    PathBuf::from("refs").join(SOURCE)
}

/// 画像フォルダからの場所（作例の置き場の中だけ）を、今の場所にする。ファイルがなければ None。
fn existing_file(images: &Path, rel: Option<&str>) -> Option<String> {
    let rel = rel.filter(|r| inside_refs(r))?;
    // DB の区切りは / なので、Windows の区切りにそろえてつなぐ
    let p = rel.split(['/', '\\']).filter(|c| !c.is_empty()).fold(images.to_path_buf(), |p, c| p.join(c));
    p.is_file().then(|| p.display().to_string())
}

/// 保存の仕事で集める、投稿と投稿者の情報。
#[derive(Default)]
struct InfoJob {
    /// 調べた投稿
    posts: HashSet<u64>,
    /// 投稿者（サイトのユーザーの id）
    authors: HashSet<u64>,
    /// 取れなかったもの（画像の保存の失敗には数えない）
    errors: Vec<String>,
}

/// 投稿の情報（題名・説明・タグ・投稿者）を、まだ覚えていなければ（`force` なら覚えていても）取って覚える。
/// 投稿者を `info.authors` に足す。
async fn ensure_post(app: &AppHandle, client: &CivitaiClient, post_id: u64, force: bool, info: &mut InfoJob) {
    if !info.posts.insert(post_id) {
        return;
    }
    let pid = post_id.to_string();
    if !force {
        let known = app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .ref_post(SOURCE, &pid)
            .ok()
            .flatten();
        if let Some(p) = known {
            if let Some(a) = p.author_id.as_deref().and_then(|a| a.parse().ok()) {
                info.authors.insert(a);
            }
            return;
        }
    }
    match client.post(post_id).await {
        Ok(Some(p)) => {
            if let Some(a) = p.user_id {
                info.authors.insert(a);
            }
            let row = RefPost {
                source: SOURCE.into(),
                post_id: pid,
                title: p.title,
                detail: p.detail,
                tags: p.tags,
                published_at: p.published_at,
                model_version_id: p.model_version_id.map(|v| v.to_string()),
                author_id: p.user_id.map(|v| v.to_string()),
                author: p.username,
                fetched_at: now_secs(),
            };
            let saved = app.state::<AppState>().store.lock().unwrap().put_ref_post(&row);
            if let Err(e) = saved {
                info.errors.push(e.to_string());
            }
        }
        Ok(None) => info.errors.push(format!(
            "投稿 #{post_id} の情報は見られませんでした（非公開・審査中などの可能性があります）"
        )),
        Err(e) => info.errors.push(format!("投稿 #{post_id} の情報: {e}")),
    }
}

/// 投稿者のアカウント（名前・アイコン）を、まだ覚えていない・古くなったものだけ（`force` ならすべて）取って覚える。
async fn ensure_accounts(app: &AppHandle, client: &CivitaiClient, ids: &HashSet<u64>, force: bool, errors: &mut Vec<String>) {
    let now = now_secs();
    let mut need: Vec<u64> = {
        let state = app.state::<AppState>();
        let store = state.store.lock().unwrap();
        ids.iter()
            .copied()
            .filter(|id| match store.ref_account(SOURCE, &id.to_string()) {
                Ok(Some(a)) => force || now - a.fetched_at > ACCOUNT_STALE_SECS,
                _ => true,
            })
            .collect()
    };
    if need.is_empty() {
        return;
    }
    need.sort_unstable();
    let users = match client.users(&need).await {
        Ok(u) => u,
        Err(e) => {
            errors.push(format!("投稿者の情報: {e}"));
            return;
        }
    };
    let images = app.state::<AppState>().images_dir();
    for u in users {
        let uid = u.id.to_string();
        let prev = app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .ref_account(SOURCE, &uid)
            .ok()
            .flatten();
        let prev_key = prev.as_ref().and_then(|p| p.avatar_key.clone());
        let mut avatar = prev
            .and_then(|p| p.avatar)
            .filter(|rel| existing_file(&images, Some(rel)).is_some());
        // アイコンは、変わった・まだ取っていないときだけ取る（Civitai の画像の配信元のものだけ）
        if let Some(key) = u.avatar.as_deref() {
            if avatar.is_none() || prev_key.as_deref() != Some(key) {
                if let Some(url) = avatar_url(key).filter(|x| is_civitai_image_url(x)) {
                    match save_avatar(&images, client, u.id, &url).await {
                        Ok(rel) => avatar = Some(rel),
                        Err(e) => errors.push(format!("{} のアイコン: {e}", u.username)),
                    }
                }
            }
        }
        let row = RefAccount {
            source: SOURCE.into(),
            user_id: uid,
            username: u.username,
            avatar,
            // アイコンを外した・見せなくなったときは、前のアイコン（とキー）のまま
            avatar_key: u.avatar.or(prev_key),
            fetched_at: now,
        };
        let saved = app.state::<AppState>().store.lock().unwrap().put_ref_account(&row);
        if let Err(e) = saved {
            errors.push(e.to_string());
        }
    }
}

/// 投稿者のアイコンを `refs\civitai\users\<id>.<拡張子>` に保存する。戻り値は画像フォルダからの場所。
async fn save_avatar(images: &Path, client: &CivitaiClient, user_id: u64, url: &str) -> Result<String, String> {
    let (bytes, kind) = client.fetch_image(url).await.map_err(|e| e.to_string())?;
    if !kind.is_empty() && !kind.starts_with("image/") {
        return Err(format!("画像ではありませんでした（{kind}）"));
    }
    let rel_dir = refs_rel().join(USERS_DIR);
    let dir = images.join(&rel_dir);
    std::fs::create_dir_all(&dir).map_err(|e| format!("フォルダを作れません: {e}"))?;
    let ext = ext_of(&kind, url);
    let name = format!("{user_id}.{ext}");
    write_file(&dir.join(&name), &bytes)?;
    // 前のアイコン（拡張子の違うもの）は消す
    for old in ["png", "jpg", "webp", "gif", "avif"] {
        if old != ext {
            let _ = std::fs::remove_file(dir.join(format!("{user_id}.{old}")));
        }
    }
    Ok(rel_dir.join(name).to_string_lossy().replace('\\', "/"))
}

/// Content-Type（なければ URL）から拡張子を決める。
fn ext_of(content_type: &str, url: &str) -> &'static str {
    match content_type.split(';').next().unwrap_or("").trim() {
        "image/png" => "png",
        "image/jpeg" | "image/jpg" => "jpg",
        "image/webp" => "webp",
        "image/gif" => "gif",
        "image/avif" => "avif",
        _ => {
            let lower = url.to_ascii_lowercase();
            if lower.ends_with(".png") {
                "png"
            } else if lower.ends_with(".webp") {
                "webp"
            } else {
                "jpg"
            }
        }
    }
}

/// 動画の拡張子（Content-Type から。分からなければ URL の末尾から、それでも分からなければ mp4）。
fn video_ext(content_type: &str, url: &str) -> &'static str {
    match content_type.split(';').next().unwrap_or("").trim() {
        "video/mp4" => "mp4",
        "video/webm" => "webm",
        "video/quicktime" => "mov",
        _ => {
            let lower = url.to_ascii_lowercase();
            if lower.ends_with(".webm") {
                "webm"
            } else if lower.ends_with(".mov") {
                "mov"
            } else {
                "mp4"
            }
        }
    }
}

/// 一覧用の小さい版の URL（Civitai の画像の配信元は、URL の途中の width= で大きさを変えられる）。
fn thumb_url(url: &str) -> Option<String> {
    if url.contains("/original=true/") {
        return Some(url.replacen("/original=true/", "/width=450/", 1));
    }
    let i = url.find("/width=")?;
    let rest = &url[i + 1..];
    let j = rest.find('/')?;
    Some(format!("{}/width=450{}", &url[..i], &rest[j..]))
}

fn write_file(path: &Path, bytes: &[u8]) -> Result<(), String> {
    let part = path.with_extension("part");
    std::fs::write(&part, bytes)
        .and_then(|_| std::fs::rename(&part, path))
        .map_err(|e| {
            let _ = std::fs::remove_file(&part);
            format!("画像を書き込めませんでした: {e}")
        })
}

async fn save_one(app: &AppHandle, client: &CivitaiClient, site: &str, g: &ImageGen) -> Result<(), String> {
    let images = app.state::<AppState>().images_dir();
    let post = g
        .post_id
        .map(|p| p.to_string())
        .unwrap_or_else(|| "other".into());
    let rel_dir = refs_rel().join(&post);
    let dir = images.join(&rel_dir);
    std::fs::create_dir_all(&dir).map_err(|e| format!("フォルダを作れません: {e}"))?;
    let video = g.media == "video";
    let name = if video {
        // 動画は大きいので、ファイルに書きながら取り、書き終えてから名前を付ける
        let part = dir.join(format!("{}.part", g.image_id));
        let kind = client
            .fetch_to_file(&g.url, &part)
            .await
            .map_err(|e| e.to_string())?;
        let name = format!("{}.{}", g.image_id, video_ext(&kind, &g.url));
        std::fs::rename(&part, dir.join(&name)).map_err(|e| {
            let _ = std::fs::remove_file(&part);
            format!("動画を書き込めませんでした: {e}")
        })?;
        name
    } else {
        let (bytes, kind) = client
            .fetch_image(&g.url)
            .await
            .map_err(|e| e.to_string())?;
        let name = format!("{}.{}", g.image_id, ext_of(&kind, &g.url));
        write_file(&dir.join(&name), &bytes)?;
        name
    };
    // 一覧用の小さい版（動画は 1 コマの静止画）。取れなくても保存は続ける（一覧では元のファイルを出す）
    let mut thumb = None;
    let small = if video { civitai_still_url(&g.url, 450) } else { thumb_url(&g.url) };
    if let Some(t) = small {
        if let Ok((b, k)) = client.fetch_image(&t).await {
            // 静止画のつもりで動画が返ってきたら使わない
            if !video || k.starts_with("image/") {
                let tname = format!("{}.thumb.{}", g.image_id, ext_of(&k, &t));
                if write_file(&dir.join(&tname), &b).is_ok() {
                    thumb = Some(rel_dir.join(tname));
                }
            }
        }
    }
    let rel = |p: &Path| p.to_string_lossy().replace('\\', "/");
    let sid = g.image_id.to_string();
    let post_id = g.post_id.map(|p| p.to_string());
    let page = format!("{}/images/{}", site.trim_end_matches('/'), g.image_id);
    let file = rel(&rel_dir.join(&name));
    let thumb = thumb.as_deref().map(rel);
    app.state::<AppState>()
        .store
        .lock()
        .unwrap()
        .add_ref(&NewRef {
            source: SOURCE,
            source_id: &sid,
            post_id: post_id.as_deref(),
            page_url: &page,
            file: &file,
            thumb: thumb.as_deref(),
            generation: g,
            saved_at: now_secs(),
        })
        .map_err(|e| e.to_string())?;
    Ok(())
}

/// 保存する画像 1 枚（生成情報を取ってあるもの、または id だけのもの）。
enum Item {
    Got(ImageGen),
    Id(u64),
}

impl Item {
    fn id(&self) -> u64 {
        match self {
            Item::Got(g) => g.image_id,
            Item::Id(id) => *id,
        }
    }
}

fn label_of(req: &SaveRequest) -> String {
    if let Some(l) = req.label.as_ref().filter(|l| !l.trim().is_empty()) {
        return l.trim().to_string();
    }
    match (req.post_ids.as_slice(), req.image_ids.as_slice()) {
        ([p], []) => format!("投稿 #{p} の画像"),
        ([], [one]) if req.whole_post => format!("画像 #{one} の投稿"),
        ([], [one]) => format!("画像 #{one}"),
        ([], many) => format!("画像 {} 枚", many.len()),
        (posts, []) => format!("投稿 {} 件の画像", posts.len()),
        (posts, many) => format!("投稿 {} 件と画像 {} 枚", posts.len(), many.len()),
    }
}

/// 保存を止める（今の 1 枚が終わったところで止まる）。
pub fn cancel(app: &AppHandle, key: &str) {
    if let Some(flag) = app.state::<RefJobs>().cancels.lock().unwrap().get(key) {
        flag.store(true, Ordering::SeqCst);
    }
}

/// 保存を始める（裏で進め、`refs-save` で進み具合を知らせる）。戻り値は進み具合のキー。
pub fn start_save(app: AppHandle, req: SaveRequest) -> Result<String, String> {
    if req.post_ids.is_empty() && req.image_ids.is_empty() {
        return Err("保存する画像がありません".into());
    }
    let key = format!(
        "refs-{}",
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0)
    );
    let mut update = SaveUpdate {
        key: key.clone(),
        label: label_of(&req),
        state: "running",
        total: 0,
        done: 0,
        saved: 0,
        skipped: 0,
        failed: 0,
        saved_ids: Vec::new(),
        image_ids: req.image_ids.clone(),
        message: None,
    };
    let cancel = Arc::new(AtomicBool::new(false));
    app.state::<RefJobs>()
        .cancels
        .lock()
        .unwrap()
        .insert(key.clone(), cancel.clone());
    let _ = app.emit("refs-save", update.clone());
    let limit = app.state::<RefJobs>().limit.clone();
    let working = Working::begin(&app);
    crate::host::async_runtime::spawn(async move {
        let _working = working;
        let Some(permit) = materials::wait_turn(limit, &cancel).await else {
            app.state::<RefJobs>().cancels.lock().unwrap().remove(&update.key);
            update.state = "cancelled";
            let _ = app.emit("refs-save", update);
            return;
        };
        let s = materials::settings(&app);
        let client = CivitaiClient::new(s.civitai_base.clone(), materials::token());
        let mut errors: Vec<String> = Vec::new();
        let mut info = InfoJob::default();
        let stopped = || cancel.load(Ordering::SeqCst);

        // 保存する画像を並べる。投稿はまとめて（生成情報ごと）取れるので先に取る
        let mut posts: Vec<u64> = req.post_ids.clone();
        let mut items: Vec<Item> = Vec::new();
        for id in &req.image_ids {
            if stopped() {
                break;
            }
            if req.whole_post {
                match client.image(*id).await {
                    Ok(Some(g)) => match g.post_id {
                        Some(p) => {
                            if !posts.contains(&p) {
                                posts.push(p);
                            }
                        }
                        None => items.push(Item::Got(g)),
                    },
                    Ok(None) => errors.push(format!("画像 #{id} が見つかりませんでした")),
                    Err(e) => errors.push(e.to_string()),
                }
            } else {
                items.push(Item::Id(*id));
            }
        }
        // 画像 1 枚から投稿ごと保存するときは、進み具合の呼び名を投稿にする
        if req.label.as_deref().is_none_or(|l| l.trim().is_empty())
            && req.whole_post
            && req.post_ids.is_empty()
            && req.image_ids.len() == 1
            && posts.len() == 1
        {
            update.label = format!("投稿 #{} の画像", posts[0]);
        }
        let mut seen: HashSet<u64> = HashSet::new();
        let mut queue: Vec<Item> = Vec::new();
        for p in &posts {
            if stopped() {
                break;
            }
            match client.post_images(*p).await {
                Ok(list) => {
                    for g in list {
                        if seen.insert(g.image_id) {
                            queue.push(Item::Got(g));
                        }
                    }
                }
                Err(e) => errors.push(format!("投稿 #{p}: {e}")),
            }
            // 投稿の題名・説明・タグ・投稿者
            ensure_post(&app, &client, *p, false, &mut info).await;
            update.image_ids = queue.iter().map(Item::id).collect();
            let _ = app.emit("refs-save", update.clone());
        }
        for it in items {
            if seen.insert(it.id()) {
                queue.push(it);
            }
        }
        update.total = queue.len();
        update.failed = errors.len();
        update.image_ids = queue.iter().map(Item::id).collect();
        let _ = app.emit("refs-save", update.clone());

        for it in queue {
            if stopped() {
                break;
            }
            let id = it.id();
            let sid = id.to_string();
            // 保存済みかは 1 枚ごとに確かめる（同じ投稿を続けて押したときなど、ほかの保存が先に入れたものも飛ばす）
            let already = saved_ids(&app, std::slice::from_ref(&sid)).is_ok_and(|v| !v.is_empty());
            if already {
                update.skipped += 1;
                update.saved_ids.push(id);
                // 前に保存した画像でも、投稿の情報がまだなら取る
                let post = match &it {
                    Item::Got(g) => g.post_id,
                    Item::Id(_) => app
                        .state::<AppState>()
                        .store
                        .lock()
                        .unwrap()
                        .ref_post_of(SOURCE, &sid)
                        .ok()
                        .flatten()
                        .and_then(|p| p.parse().ok()),
                };
                if let Some(p) = post {
                    ensure_post(&app, &client, p, false, &mut info).await;
                }
            } else {
                let got = match it {
                    Item::Got(g) => Ok(Some(g)),
                    Item::Id(id) => client.image(id).await.map_err(|e| e.to_string()),
                };
                match got {
                    Ok(Some(g)) if g.media != "image" && g.media != "video" => update.skipped += 1,
                    Ok(Some(g)) => {
                        if let Some(p) = g.post_id {
                            ensure_post(&app, &client, p, false, &mut info).await;
                        }
                        match save_one(&app, &client, &s.civitai_base, &g).await {
                            Ok(()) => {
                                update.saved += 1;
                                update.saved_ids.push(id);
                            }
                            Err(e) => {
                                update.failed += 1;
                                errors.push(e);
                            }
                        }
                    }
                    Ok(None) => {
                        update.failed += 1;
                        errors.push(format!("画像 #{id} が見つかりませんでした（消されたか、非公開の可能性があります）"));
                    }
                    Err(e) => {
                        update.failed += 1;
                        errors.push(e);
                    }
                }
            }
            update.done += 1;
            let _ = app.emit("refs-save", update.clone());
        }
        // 投稿者のアカウント（名前・アイコン）
        if !stopped() {
            ensure_accounts(&app, &client, &info.authors, false, &mut info.errors).await;
        }
        app.state::<RefJobs>().cancels.lock().unwrap().remove(&update.key);
        update.state = if stopped() {
            "cancelled"
        } else if update.saved == 0 && update.skipped == 0 && update.failed > 0 {
            "error"
        } else {
            "done"
        };
        update.message = errors.first().cloned().or_else(|| {
            info.errors
                .first()
                .map(|e| format!("投稿・投稿者の情報を取れなかったものがあります（{e}）"))
        });
        let _ = app.emit("refs-save", update.clone());
        // Civitai のアカウントにも反映する（👍 は間をあけるので時間がかかる。ほかの保存を待たせない）
        drop(permit);
        if !req.skip_civitai_sync && !stopped() {
            crate::civitai_sync::after_refs_saved(&app, &update.label, &update.saved_ids).await;
        }
    });
    Ok(key)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_the_job() {
        let req = |posts: &[u64], images: &[u64], whole: bool| SaveRequest {
            post_ids: posts.to_vec(),
            image_ids: images.to_vec(),
            whole_post: whole,
            label: None,
            skip_civitai_sync: false,
        };
        assert_eq!(label_of(&req(&[7], &[], false)), "投稿 #7 の画像");
        assert_eq!(label_of(&req(&[], &[9], true)), "画像 #9 の投稿");
        assert_eq!(label_of(&req(&[], &[1, 2], false)), "画像 2 枚");
        assert_eq!(label_of(&req(&[1, 2], &[3], false)), "投稿 2 件と画像 1 枚");
        let named = SaveRequest { label: Some(" 保存したもの ".into()), ..req(&[1], &[], false) };
        assert_eq!(label_of(&named), "保存したもの");
    }

    #[test]
    fn names_saved_videos_by_their_type() {
        assert_eq!(video_ext("video/mp4", "https://image.civitai.com/a/b/original=true/b.mp4"), "mp4");
        assert_eq!(video_ext("video/webm; codecs=vp9", "https://image.civitai.com/a/b/c"), "webm");
        // 種類が分からなければ URL の末尾、それもなければ mp4
        assert_eq!(video_ext("application/octet-stream", "https://image.civitai.com/a/b/c.WEBM"), "webm");
        assert_eq!(video_ext("", "https://image.civitai.com/a/b/c"), "mp4");
    }

    #[test]
    fn keeps_files_inside_the_refs_folder() {
        assert!(inside_refs("refs/civitai/77/1.png"));
        assert!(!inside_refs("refs/../kiln.db"));
        assert!(!inside_refs("run-1/a.png"));
        assert!(!inside_refs("C:/Windows/a.png"));
    }

    #[test]
    fn picks_the_extension_and_thumbnail() {
        assert_eq!(ext_of("image/png", "https://x/a.jpeg"), "png");
        assert_eq!(ext_of("image/jpeg; charset=binary", "https://x/a"), "jpg");
        assert_eq!(ext_of("", "https://x/a.webp"), "webp");
        assert_eq!(
            thumb_url("https://image.civitai.com/k/u/original=true/u.jpeg").as_deref(),
            Some("https://image.civitai.com/k/u/width=450/u.jpeg")
        );
        assert_eq!(
            thumb_url("https://image.civitai.com/k/u/width=832/u.jpeg").as_deref(),
            Some("https://image.civitai.com/k/u/width=450/u.jpeg")
        );
        assert_eq!(thumb_url("https://image.civitai.com/k/u/u.jpeg"), None);
    }
}
