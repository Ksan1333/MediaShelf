//! Kiln で保存・ダウンロードしたものを、Civitai のアカウントにも反映する（設定の「Civitai でも」）。
//!
//! - 作例に保存した画像: 設定のコレクションに入れ、👍 を付ける（付いていればそのまま）
//! - ダウンロードしたモデル: 設定のコレクションに入れる（モデルには 👍 を付けられない）
//! - Civitai の「保存したもの」から取り込んだもの（もう Civitai にあるもの）には何もしない（呼び出し側で決める）
//! - API キーに書き込みの権限がないなど、うまくいかなくても Kiln の保存・ダウンロードはそのまま。結果は
//!   `civitai-sync` で知らせる
//! - 👍 は Civitai に回数の制限（10 分に 300 など）があるので、Kiln の全体で 1 回ごとに間をあける

use std::{
    sync::Mutex,
    time::{Duration, Instant},
};

use kiln_core::{
    civitai::{CivitaiClient, CivitaiCollection, CollectKind, SCOPE_BITS_COLLECT, SCOPE_BITS_LIKE},
    civitai_sync::like_images,
};
use serde::Serialize;
use tauri::{AppHandle, Emitter};

use crate::materials;

/// 👍 の間（10 分に 300 回の制限に収まる）。
const LIKE_GAP: Duration = Duration::from_millis(2100);
/// 回数の制限に当たったときに待つ時間。
const RATE_LIMIT_WAIT: Duration = Duration::from_secs(60);
/// 👍 がこれより多いときは、始めるときにも知らせる（終わるまで時間がかかるため）。
const ANNOUNCE_LIKES: usize = 5;

/// 次に 👍 を付けてよい時刻（保存の仕事が同時に動いても、合わせて間をあける）。
static NEXT_LIKE: Mutex<Option<Instant>> = Mutex::new(None);

/// 次の 👍 まで待つ。待つ時刻は先に取っておく（ほかの仕事と同じ時刻に重ならない）。
async fn pace() {
    let wait = {
        let mut next = NEXT_LIKE.lock().unwrap_or_else(|e| e.into_inner());
        let now = Instant::now();
        let at = next.map_or(now, |t| t.max(now));
        *next = Some(at + LIKE_GAP);
        at - now
    };
    if !wait.is_zero() {
        tokio::time::sleep(wait).await;
    }
}

/// 反映の知らせ（`civitai-sync`）。
#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SyncUpdate {
    /// 何を反映するか（作例の保存なら呼び名、ダウンロードならモデルの名前）
    pub label: String,
    /// "images"（作例の画像）/ "model"（ダウンロードしたモデル）
    pub kind: &'static str,
    /// "running"（👍 を付けている途中。多いときだけ）/ "done"
    pub state: &'static str,
    /// 画像・モデルの数
    pub total: usize,
    /// 入れたコレクションの名前（入れなかった・入れられなかったら None）
    pub collection: Option<String>,
    /// 👍 を付けようとした数（付けないなら 0）
    pub like_total: usize,
    /// 新しく 👍 を付けた数
    pub liked: usize,
    /// もう 👍 が付いていた数
    pub already_liked: usize,
    /// 👍 を付けられなかった数
    pub like_failed: usize,
    /// うまくいかなかったこと
    pub errors: Vec<String>,
}

const NO_KEY: &str = "Civitai の API キーが登録されていないため、Civitai には反映していません（設定画面で登録してください）";

/// API キーで Civitai に話す（キーがなければ None）。
fn client_for(app: &AppHandle) -> Option<CivitaiClient> {
    let token = materials::token()?;
    Some(CivitaiClient::new(materials::settings(app).civitai_base, Some(token)))
}

fn client_or_ask(app: &AppHandle) -> Result<CivitaiClient, String> {
    client_for(app).ok_or_else(|| "Civitai の API キーを、設定画面の Civitai の欄で登録してください".to_string())
}

/// 作例に保存した画像を、設定に合わせて Civitai のコレクションに入れ、👍 を付ける。
pub async fn after_refs_saved(app: &AppHandle, label: &str, image_ids: &[u64]) {
    let sync = materials::settings(app).civitai_sync;
    if image_ids.is_empty() || !sync.for_images() {
        return;
    }
    let mut u = SyncUpdate {
        label: label.to_string(),
        kind: "images",
        state: "done",
        total: image_ids.len(),
        like_total: if sync.like_images { image_ids.len() } else { 0 },
        ..Default::default()
    };
    let Some(client) = client_for(app) else {
        u.errors.push(NO_KEY.into());
        let _ = app.emit("civitai-sync", u);
        return;
    };
    if let Some(c) = &sync.image_collection {
        match client.collect(c.id, CollectKind::Image, image_ids).await {
            Ok(()) => u.collection = Some(c.name.clone()),
            Err(e) => u.errors.push(format!("コレクション「{}」に入れられませんでした: {e}", c.name)),
        }
    }
    if sync.like_images {
        if image_ids.len() >= ANNOUNCE_LIKES {
            let _ = app.emit("civitai-sync", SyncUpdate { state: "running", ..u.clone() });
        }
        let r = like_images(&client, image_ids, pace, RATE_LIMIT_WAIT).await;
        u.liked = r.liked;
        u.already_liked = r.already;
        u.like_failed = r.failed;
        if let Some(e) = r.error {
            u.errors.push(format!("👍 を付けられなかった画像があります: {e}"));
        }
    }
    let _ = app.emit("civitai-sync", u);
}

/// ダウンロードしたモデルを、設定に合わせて Civitai のコレクションに入れる。
pub async fn after_model_downloaded(app: &AppHandle, model_id: u64, name: &str) {
    let Some(c) = materials::settings(app).civitai_sync.model_collection else {
        return;
    };
    let mut u = SyncUpdate {
        label: name.to_string(),
        kind: "model",
        state: "done",
        total: 1,
        ..Default::default()
    };
    match client_for(app) {
        Some(client) => match client.collect(c.id, CollectKind::Model, &[model_id]).await {
            Ok(()) => u.collection = Some(c.name.clone()),
            Err(e) => u.errors.push(format!("コレクション「{}」に入れられませんでした: {e}", c.name)),
        },
        None => u.errors.push(NO_KEY.into()),
    }
    let _ = app.emit("civitai-sync", u);
}

/// 設定で入れる先を選ぶための情報。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SyncTargets {
    /// 自分のコレクション（フォローしているほかの人のものは除く）
    pub collections: Vec<CivitaiCollection>,
    /// いまの API キーで、コレクションに入れられるか（分からなければ None）
    pub can_collect: Option<bool>,
    /// いまの API キーで、👍 を付けられるか（分からなければ None）
    pub can_like: Option<bool>,
}

/// 自分のコレクションと、いまのキーでできること。
pub async fn targets(app: &AppHandle) -> Result<SyncTargets, String> {
    let client = client_or_ask(app)?;
    let me = client.me().await.map_err(|e| e.to_string())?;
    let list = client.my_collections().await.map_err(|e| e.to_string())?;
    Ok(SyncTargets {
        collections: list.into_iter().filter(|c| c.user_id == me.id).collect(),
        can_collect: me.key_allows(SCOPE_BITS_COLLECT),
        can_like: me.key_allows(SCOPE_BITS_LIKE),
    })
}

/// 非公開のコレクションを作る（kind は "Image" か "Model"）。
pub async fn create_collection(app: &AppHandle, name: &str, kind: &str) -> Result<CivitaiCollection, String> {
    let name = name.trim();
    if name.is_empty() {
        return Err("コレクションの名前を入れてください".into());
    }
    // Civitai の名前は 30 文字まで
    if name.chars().count() > 30 {
        return Err("コレクションの名前は 30 文字までにしてください".into());
    }
    let kind = match kind {
        "Image" => CollectKind::Image,
        "Model" => CollectKind::Model,
        _ => return Err(format!("作れないコレクションの種類です: {kind}")),
    };
    client_or_ask(app)?
        .create_collection(name, kind)
        .await
        .map_err(|e| e.to_string())
}
