//! 作例: サイトの画面で保存した Civitai の画像（プロンプト・設定ごと）。レシピ帳の「作例」であとから見る。
//!
//! - 画像は作業フォルダの `images\refs\civitai\<投稿の id>\` に置く（元の大きさと、一覧用の小さい版）。
//!   images の下なので、作業フォルダを移したときも画像と一緒に移り、画面にもそのまま出せる
//! - DB には画像フォルダからの場所を持ち、画面に渡すときに今の場所をつなぐ
//! - 投稿ごと保存するときは、投稿の画像をすべて（生成情報のないものも）取る。動画は保存しない
//! - アカウントの「保存したもの」のように数百〜数千枚でも、1 枚ずつ進み具合を知らせ、途中で止められる

use std::{
    collections::{HashMap, HashSet},
    path::{Component, Path, PathBuf},
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{SystemTime, UNIX_EPOCH},
};

use kiln_core::{
    civitai::CivitaiClient,
    civitai_page::ImageGen,
    store::{NewRef, RefImage, RefQuery},
};
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};
use tokio::sync::Semaphore;

use crate::{materials, AppState};

/// 保存の仕事。同時に 2 つまで（サムネイルの「保存」を続けて押したとき、Civitai に一度に頼みすぎない）。
pub struct RefJobs {
    limit: Arc<Semaphore>,
    /// 進めている仕事の中止の印
    cancels: Mutex<HashMap<String, Arc<AtomicBool>>>,
}

impl RefJobs {
    pub fn new() -> Self {
        Self {
            limit: Arc::new(Semaphore::new(2)),
            cancels: Mutex::new(HashMap::new()),
        }
    }
}

const SOURCE: &str = "civitai";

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
    /// 保存済みだった・動画だったので飛ばした数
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

pub fn list(app: &AppHandle, q: &RefQuery) -> Result<Vec<RefView>, String> {
    let state = app.state::<AppState>();
    let images = state.images_dir();
    let items = state
        .store
        .lock()
        .unwrap()
        .refs(q)
        .map_err(|e| e.to_string())?;
    Ok(items.into_iter().map(|r| view(&images, r)).collect())
}

pub fn saved_ids(app: &AppHandle, ids: &[String]) -> Result<Vec<String>, String> {
    app.state::<AppState>()
        .store
        .lock()
        .unwrap()
        .saved_ref_ids(SOURCE, ids)
        .map_err(|e| e.to_string())
}

/// 作例を消す（記録と、保存した画像のファイル）。
pub fn delete(app: &AppHandle, id: i64) -> Result<(), String> {
    let state = app.state::<AppState>();
    let images = state.images_dir();
    let removed = state
        .store
        .lock()
        .unwrap()
        .delete_ref(id)
        .map_err(|e| e.to_string())?;
    if let Some(r) = removed {
        for rel in std::iter::once(&r.file).chain(r.thumb.iter()) {
            if inside_refs(rel) {
                let _ = std::fs::remove_file(images.join(rel));
            }
        }
        // 投稿のフォルダが空になったら消す
        if let Some(parent) = Path::new(&r.file).parent().filter(|p| inside_refs(&p.to_string_lossy())) {
            let _ = std::fs::remove_dir(images.join(parent));
        }
    }
    Ok(())
}

/// 作例の画像を置くフォルダの、画像フォルダからの場所（`refs\civitai`。中に投稿ごとのフォルダがある）。
fn refs_rel() -> PathBuf {
    PathBuf::from("refs").join(SOURCE)
}

/// 作例の画像を置くフォルダ。
fn refs_root(images_dir: &Path) -> PathBuf {
    images_dir.join(refs_rel())
}

/// 作例のフォルダを、エクスプローラーで開く（まだ 1 枚も保存していなければ、空のフォルダを作って開く）。
pub fn open_folder(app: &AppHandle) -> Result<(), String> {
    use tauri_plugin_opener::OpenerExt;
    let dir = refs_root(&app.state::<AppState>().images_dir());
    std::fs::create_dir_all(&dir).map_err(|e| format!("フォルダを作れません（{}）: {e}", dir.display()))?;
    app.opener()
        .open_path(dir.display().to_string(), None::<&str>)
        .map_err(|e| format!("エクスプローラーで開けません（{}）: {e}", dir.display()))
}

/// 保存した作例を、焼成の画面に反映できる形（取り込みの結果）にする。
pub async fn resolve(app: &AppHandle, id: i64) -> Result<crate::civitai_import::ImportResult, String> {
    let item = app
        .state::<AppState>()
        .store
        .lock()
        .unwrap()
        .ref_image(id)
        .map_err(|e| e.to_string())?
        .ok_or("この作例は見つかりません（消された可能性があります）")?;
    let generation = item.generation.clone().unwrap_or_else(|| ImageGen {
        prompt: item.prompt.clone(),
        negative: item.negative.clone(),
        width: item.width,
        height: item.height,
        base_model: item.base_model.clone(),
        ..Default::default()
    });
    Ok(crate::civitai_import::from_saved(app, item.page_url.clone(), generation).await)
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
    let (bytes, kind) = client
        .fetch_image(&g.url)
        .await
        .map_err(|e| e.to_string())?;
    let name = format!("{}.{}", g.image_id, ext_of(&kind, &g.url));
    write_file(&dir.join(&name), &bytes)?;
    // 一覧用の小さい版（取れなくても保存は続ける。一覧では元の画像を出す）
    let mut thumb = None;
    if let Some(t) = thumb_url(&g.url) {
        if let Ok((b, k)) = client.fetch_image(&t).await {
            let tname = format!("{}.thumb.{}", g.image_id, ext_of(&k, &t));
            if write_file(&dir.join(&tname), &b).is_ok() {
                thumb = Some(rel_dir.join(tname));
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
    tauri::async_runtime::spawn(async move {
        let permit = limit.acquire_owned().await;
        let s = materials::settings(&app);
        let client = CivitaiClient::new(s.civitai_base.clone(), materials::token());
        let mut errors: Vec<String> = Vec::new();
        let stopped = || cancel.load(Ordering::SeqCst);

        // 保存する画像を並べる。投稿はまとめて（生成情報ごと）取れるので先に取る
        let mut posts: Vec<u64> = req.post_ids.clone();
        let mut items: Vec<Item> = Vec::new();
        for id in &req.image_ids {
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

        let ids: Vec<String> = queue.iter().map(|i| i.id().to_string()).collect();
        let already: HashSet<String> = saved_ids(&app, &ids).unwrap_or_default().into_iter().collect();
        for it in queue {
            if stopped() {
                break;
            }
            let id = it.id();
            if already.contains(&id.to_string()) {
                update.skipped += 1;
                update.saved_ids.push(id);
            } else {
                let got = match it {
                    Item::Got(g) => Ok(Some(g)),
                    Item::Id(id) => client.image(id).await.map_err(|e| e.to_string()),
                };
                match got {
                    Ok(Some(g)) if g.media != "image" => update.skipped += 1,
                    Ok(Some(g)) => match save_one(&app, &client, &s.civitai_base, &g).await {
                        Ok(()) => {
                            update.saved += 1;
                            update.saved_ids.push(id);
                        }
                        Err(e) => {
                            update.failed += 1;
                            errors.push(e);
                        }
                    },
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
        app.state::<RefJobs>().cancels.lock().unwrap().remove(&update.key);
        update.state = if stopped() {
            "cancelled"
        } else if update.saved == 0 && update.skipped == 0 && update.failed > 0 {
            "error"
        } else {
            "done"
        };
        update.message = errors.first().cloned();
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
    fn opens_the_folder_where_refs_are_saved() {
        let images = Path::new("C:/work/images");
        assert_eq!(refs_root(images), images.join("refs").join("civitai"));
        // 保存した画像は、このフォルダの中（投稿ごとのフォルダ）に入る
        let rel = refs_rel().join("77").join("1.png");
        assert!(images.join(&rel).starts_with(refs_root(images)));
        assert!(inside_refs(&rel.to_string_lossy()));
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
