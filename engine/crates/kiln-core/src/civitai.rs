//! Civitai 連携: モデルの検索、ハッシュからの照合、ダウンロード（中断からの再開・SHA256 検証）、
//! アカウントのコレクション（サイトで「保存」したもの）の読み取り。
//!
//! 閲覧はトークンなしでも使えるが、ダウンロードとアカウントの読み取りには API トークンが必要。
//! トークンの保存は呼び出し側（OS の資格情報ストア）が受け持ち、ここでは受け取るだけ。

use std::{path::Path, time::Duration};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use thiserror::Error;

use crate::download::{self, FetchError};
pub use crate::download::{file_sha256, part_path};

#[derive(Debug, Error)]
pub enum CivitaiError {
    #[error("Civitai に接続できません: {0}")]
    Unreachable(String),
    #[error("Civitai の応答を読めませんでした: {0}")]
    BadResponse(String),
    #[error("ダウンロードには Civitai の API トークンが必要です。設定画面で登録してください")]
    NeedToken,
    #[error(
        "Civitai がダウンロードを拒否しました（{0}）。トークンや、モデルのダウンロード条件を確認してください"
    )]
    Denied(u16),
    #[error("ファイルの書き込みに失敗しました: {0}")]
    Io(#[from] std::io::Error),
    #[error(
        "ダウンロードしたファイルのハッシュが一致しません（破損の可能性があるため削除しました）"
    )]
    HashMismatch,
    #[error("ダウンロードを中止しました")]
    Cancelled,
    #[error("Civitai のアカウントの保存したものを読むには、API トークンが必要です。設定画面で登録してください")]
    NeedAccountToken,
    #[error(
        "Civitai がトークンを受け付けませんでした（無効か、期限が切れている可能性があります）。設定画面でトークンを登録し直してください"
    )]
    TokenRejected,
    #[error(
        "このトークンには、コレクションを読む権限がありません。Civitai のアカウント設定で、Collections の読み取り（または Full）の権限があるトークンを作り直してください（{0}）"
    )]
    NoScope(String),
    /// 書き込み（コレクションに入れる・👍 を付ける）とそのための読み取りで、キーに権限がない。中身は何の権限か
    #[error(
        "この API キーには、{0}権限がありません。Civitai のアカウント設定（API Keys）で、その権限に印を付けたキー（Creator か Full Access なら入っています）を作り直し、MediaShelf の設定画面で登録し直してください"
    )]
    MissingScope(&'static str),
    #[error("Civitai の回数の制限に達しました。しばらくしてから試してください")]
    RateLimited,
    /// 混み合っている（502・503・504）。待ってやり直しても通らなかった
    #[error("Civitai が混み合っています（{0}）。少し待ってから、もう一度試してください")]
    Busy(u16),
    #[error("Civitai が受け付けませんでした（{0}）")]
    Refused(String),
}

/// 書き込みに要るキーの権限（Civitai の API Keys の画面での呼び方）。
pub const SCOPE_COLLECTIONS_WRITE: &str = "コレクションに入れる（Collections の Write）";
pub const SCOPE_SOCIAL_WRITE: &str = "👍 を付ける（Social の Write）";
pub const SCOPE_USER_READ: &str = "自分の 👍 を読む（Profile & Settings の Read）";

/// コレクションに入れるものの種類。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CollectKind {
    Image,
    Model,
}

impl CollectKind {
    /// Civitai のコレクションの種類の名前
    pub fn type_name(self) -> &'static str {
        match self {
            Self::Image => "Image",
            Self::Model => "Model",
        }
    }

    fn ids_key(self) -> &'static str {
        match self {
            Self::Image => "imageIds",
            Self::Model => "modelIds",
        }
    }
}

/// 👍 の付け外し（Civitai には「付ける」だけの呼び方がなく、切り替えになる）の結果。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Toggled {
    /// 付けた
    Created,
    /// 外した（付いていた）
    Removed,
    /// 何も変わらなかった
    Nothing,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CivitaiFile {
    pub id: u64,
    pub name: String,
    pub size_kb: f64,
    /// SafeTensor / PickleTensor など
    pub format: String,
    pub sha256: Option<String>,
    pub download_url: String,
    pub primary: bool,
}

impl CivitaiFile {
    /// 任意のコードを実行されない形式か（.safetensors）。
    pub fn is_safe(&self) -> bool {
        self.format.eq_ignore_ascii_case("SafeTensor")
            || self.format.eq_ignore_ascii_case("GGUF")
            || crate::models::is_safe_format(&self.name)
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CivitaiVersion {
    pub id: u64,
    pub name: String,
    pub base_model: String,
    pub trained_words: Vec<String>,
    pub files: Vec<CivitaiFile>,
    pub preview_url: Option<String>,
    /// 作例の画像（動画でないもの）を先頭から [`PREVIEWS`] 枚まで。一覧で参考に並べる（1 枚目は `preview_url`）
    #[serde(default)]
    pub previews: Vec<String>,
}

/// 一覧で、モデル・LoRA の参考に並べる作例の枚数
pub const PREVIEWS: usize = 4;

/// 版の作例の画像（動画でないもの）を、先頭から [`PREVIEWS`] 枚まで。
pub fn version_previews(v: &Value) -> Vec<String> {
    v.get("images")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter(|i| i.get("type").and_then(Value::as_str).unwrap_or("image") == "image")
                .map(|i| s(i, "url"))
                .filter(|u| !u.is_empty())
                .take(PREVIEWS)
                .collect()
        })
        .unwrap_or_default()
}

impl CivitaiVersion {
    /// ダウンロードする本体ファイル（primary を優先し、なければ safetensors、なければ先頭）。
    pub fn main_file(&self) -> Option<&CivitaiFile> {
        self.files
            .iter()
            .find(|f| f.primary)
            .or_else(|| self.files.iter().find(|f| f.is_safe()))
            .or_else(|| self.files.first())
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CivitaiModel {
    pub id: u64,
    pub name: String,
    /// Checkpoint / LORA / TextualInversion など
    pub kind: String,
    pub nsfw: bool,
    pub creator: Option<String>,
    pub downloads: u64,
    /// 商用利用（画像の販売）が許可されているか。情報がなければ None
    pub commercial_ok: Option<bool>,
    pub versions: Vec<CivitaiVersion>,
    /// タグ（カテゴリーを 1 つ含む。「character」「style」「concept」など）。LoRA のジャンルを決めるのに使う
    #[serde(default)]
    pub tags: Vec<String>,
}

impl CivitaiModel {
    pub fn license_label(&self) -> &'static str {
        match self.commercial_ok {
            Some(true) => "商用利用可",
            Some(false) => "商用利用不可",
            None => "商用利用は要確認",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchPage {
    pub items: Vec<CivitaiModel>,
    pub next_cursor: Option<String>,
}

fn s(v: &Value, k: &str) -> String {
    v.get(k).and_then(Value::as_str).unwrap_or("").to_string()
}

/// `allowCommercialUse` は配列（新しい形式）か文字列（古い形式）で来る。
fn parse_commercial(v: Option<&Value>) -> Option<bool> {
    match v? {
        Value::Array(a) => Some(
            a.iter()
                .filter_map(Value::as_str)
                .any(|x| x == "Image" || x == "Sell" || x == "Rent"),
        ),
        Value::String(x) => Some(x != "None"),
        Value::Bool(b) => Some(*b),
        _ => None,
    }
}

fn parse_file(f: &Value) -> Option<CivitaiFile> {
    Some(CivitaiFile {
        id: f.get("id")?.as_u64()?,
        name: s(f, "name"),
        size_kb: f.get("sizeKB").and_then(Value::as_f64).unwrap_or(0.0),
        format: f
            .get("metadata")
            .map(|m| s(m, "format"))
            .unwrap_or_default(),
        sha256: f
            .get("hashes")
            .and_then(|h| h.get("SHA256"))
            .and_then(Value::as_str)
            .map(str::to_ascii_lowercase),
        download_url: s(f, "downloadUrl"),
        primary: f.get("primary").and_then(Value::as_bool).unwrap_or(false),
    })
}

pub fn parse_version(v: &Value) -> Option<CivitaiVersion> {
    // 画像（動画でないもの）を作例として 4 枚まで。最初の 1 枚をプレビューにする
    let previews = version_previews(v);
    Some(CivitaiVersion {
        id: v.get("id")?.as_u64()?,
        name: s(v, "name"),
        base_model: s(v, "baseModel"),
        trained_words: v
            .get("trainedWords")
            .and_then(Value::as_array)
            .map(|a| {
                a.iter()
                    .filter_map(Value::as_str)
                    .map(|w| w.trim().to_string())
                    .filter(|w| !w.is_empty())
                    .collect()
            })
            .unwrap_or_default(),
        files: v
            .get("files")
            .and_then(Value::as_array)
            .map(|a| a.iter().filter_map(parse_file).collect())
            .unwrap_or_default(),
        preview_url: previews.first().cloned(),
        previews,
    })
}

/// 成功でなかった返事を、Kiln の言い方に直す（混み合い・回数の制限は、待てば通ることを伝える）。
fn status_error(status: reqwest::StatusCode) -> CivitaiError {
    match status.as_u16() {
        429 => CivitaiError::RateLimited,
        c @ 502..=504 => CivitaiError::Busy(c),
        _ => CivitaiError::BadResponse(format!("{status} を返しました")),
    }
}

/// 混み合い・回数の制限のときに、やり直す回数
const GET_RETRIES: u64 = 2;

pub fn parse_model(m: &Value) -> Option<CivitaiModel> {
    Some(CivitaiModel {
        id: m.get("id")?.as_u64()?,
        name: s(m, "name"),
        kind: s(m, "type"),
        nsfw: m.get("nsfw").and_then(Value::as_bool).unwrap_or(false),
        creator: m
            .get("creator")
            .map(|c| s(c, "username"))
            .filter(|u| !u.is_empty()),
        downloads: m
            .get("stats")
            .and_then(|st| st.get("downloadCount"))
            .and_then(Value::as_u64)
            .unwrap_or(0),
        commercial_ok: parse_commercial(m.get("allowCommercialUse")),
        versions: m
            .get("modelVersions")
            .and_then(Value::as_array)
            .map(|a| a.iter().filter_map(parse_version).collect())
            .unwrap_or_default(),
        // 文字列の並び（古い形では { name } の並び）
        tags: m
            .get("tags")
            .and_then(Value::as_array)
            .map(|a| {
                a.iter()
                    .filter_map(|t| t.as_str().map(str::to_string).or_else(|| t.get("name").and_then(Value::as_str).map(str::to_string)))
                    .filter(|t| !t.trim().is_empty())
                    .collect()
            })
            .unwrap_or_default(),
    })
}

pub fn parse_search(body: &Value) -> Result<SearchPage, CivitaiError> {
    let items = body
        .get("items")
        .and_then(Value::as_array)
        .ok_or_else(|| CivitaiError::BadResponse("items がありません".into()))?
        .iter()
        .filter_map(parse_model)
        .collect();
    let next_cursor = body
        .get("metadata")
        .and_then(|m| m.get("nextCursor"))
        .and_then(|c| {
            c.as_str()
                .map(str::to_string)
                .or_else(|| c.as_u64().map(|n| n.to_string()))
        });
    Ok(SearchPage { items, next_cursor })
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct SearchQuery {
    pub query: String,
    /// Checkpoint / LORA など。空なら全種類
    pub kind: String,
    /// Illustrious / Pony / SDXL 1.0 など。空なら全ベースモデル
    pub base_model: String,
    /// Most Downloaded / Highest Rated / Newest
    pub sort: String,
    pub cursor: Option<String>,
    pub nsfw: bool,
}

/// Civitai のアカウント（トークンの持ち主）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CivitaiAccount {
    pub id: u64,
    pub username: String,
    /// API キーの権限（Civitai の TokenScope のビット。`/api/v1/me` がキーのときだけ返す）
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub token_scope: Option<u64>,
}

/// コレクションに入れるのに要る権限のビット（CollectionsWrite）。
pub const SCOPE_BITS_COLLECT: u64 = 1 << 18;
/// 👍 を付けるのに要る権限のビット（SocialWrite と、付いているかを読む UserRead）。
pub const SCOPE_BITS_LIKE: u64 = (1 << 19) | 1;

impl CivitaiAccount {
    /// キーにその権限があるか（分からなければ None）
    pub fn key_allows(&self, bits: u64) -> Option<bool> {
        self.token_scope.map(|s| s & bits == bits)
    }
}

/// `/api/v1/me` の応答を読む。
pub fn parse_account(v: &Value) -> Option<CivitaiAccount> {
    Some(CivitaiAccount {
        id: v.get("id")?.as_u64()?,
        username: s(v, "username"),
        token_scope: v.get("tokenScope").and_then(Value::as_u64),
    })
}

/// アカウントのコレクション（サイトで「保存」したものの入れ物）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CivitaiCollection {
    pub id: u64,
    pub name: String,
    /// 入れられるもの（"Model" / "Image" / "Post" / "Article"。決まっていなければ空）
    pub kind: String,
    /// "Bookmark"（モデルの「保存」の入れ物）など。ふつうのコレクションは空
    pub mode: String,
    /// 見られる範囲（"Private" / "Public" / "Unlisted"）
    pub read: String,
    /// 持ち主（自分のものか、フォローしているほかの人のものか）
    pub user_id: u64,
}

/// コレクションに入っているもの（種類ごとの id。入れた順）。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CollectionItems {
    pub models: Vec<u64>,
    pub posts: Vec<u64>,
    pub images: Vec<u64>,
    /// 記事（Kiln では扱わない。数だけ）
    pub articles: usize,
}

/// collection.getAllUser の応答から、コレクションの一覧を読む。
pub fn parse_collections(v: &Value) -> Vec<CivitaiCollection> {
    v.as_array()
        .map(|a| {
            a.iter()
                .filter_map(|c| {
                    Some(CivitaiCollection {
                        id: c.get("id")?.as_u64()?,
                        name: s(c, "name"),
                        kind: s(c, "type"),
                        mode: s(c, "mode"),
                        read: s(c, "read"),
                        user_id: c.get("userId").and_then(Value::as_u64).unwrap_or(0),
                    })
                })
                .collect()
        })
        .unwrap_or_default()
}

/// collection.getAllCollectionItems の 1 ページ分を `out` に足す。戻り値は次のページの印（なければ終わり）。
pub fn add_collection_items(page: &Value, out: &mut CollectionItems) -> Option<String> {
    for it in page
        .get("collectionItems")
        .and_then(Value::as_array)
        .into_iter()
        .flatten()
    {
        let Some(id) = it.pointer("/data/id").and_then(Value::as_u64) else {
            continue;
        };
        let list = match it.get("type").and_then(Value::as_str) {
            Some("model") => &mut out.models,
            Some("post") => &mut out.posts,
            Some("image") => &mut out.images,
            Some("article") => {
                out.articles += 1;
                continue;
            }
            _ => continue,
        };
        if !list.contains(&id) {
            list.push(id);
        }
    }
    match page.get("nextCursor") {
        Some(Value::String(c)) if !c.is_empty() => Some(c.clone()),
        Some(Value::Number(n)) => Some(n.to_string()),
        _ => None,
    }
}

/// tRPC のエラーの応答なら（理由の符号, 文言）。
fn trpc_error(body: &Value) -> Option<(String, String)> {
    let err = body.get("error")?;
    let code = err
        .pointer("/json/data/code")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    let msg = err
        .pointer("/json/message")
        .and_then(Value::as_str)
        .unwrap_or("")
        .to_string();
    Some((code, msg))
}

/// tRPC（サイトが使う内部の API）の応答から中身を取り出す。エラーなら分かる言葉にする。
pub fn trpc_data(body: &Value) -> Result<Value, CivitaiError> {
    if let Some((code, msg)) = trpc_error(body) {
        return Err(match code.as_str() {
            "UNAUTHORIZED" => CivitaiError::TokenRejected,
            "FORBIDDEN" => CivitaiError::NoScope(msg),
            _ => CivitaiError::BadResponse(if msg.is_empty() { code } else { msg }),
        });
    }
    body.pointer("/result/data/json")
        .cloned()
        .ok_or_else(|| CivitaiError::BadResponse("応答の形が想定と違います".into()))
}

/// 書き込み（と、そのための読み取り）の応答から中身を取り出す。`scope` は要る権限の説明。
/// キーの権限が足りないときの Civitai の文言は「Your API key does not have the required scope for this action」。
/// それ以外の FORBIDDEN（ほかの人のコレクション・メールの確認がまだ など）は、Civitai の文言のまま返す。
pub fn trpc_scoped_data(body: &Value, scope: &'static str) -> Result<Value, CivitaiError> {
    if let Some((code, msg)) = trpc_error(body) {
        return Err(match code.as_str() {
            "UNAUTHORIZED" => CivitaiError::TokenRejected,
            "FORBIDDEN" if msg.to_ascii_lowercase().contains("scope") => {
                CivitaiError::MissingScope(scope)
            }
            "TOO_MANY_REQUESTS" => CivitaiError::RateLimited,
            _ => CivitaiError::Refused(if msg.is_empty() { code } else { msg }),
        });
    }
    // 書き込みは中身のない応答もある
    body.pointer("/result/data")
        .map(|d| d.get("json").cloned().unwrap_or(Value::Null))
        .ok_or_else(|| CivitaiError::BadResponse("応答の形が想定と違います".into()))
}

/// reaction.getMyImageReactions の応答（画像の id → 付けている反応）から、👍 を付けている画像を読む。
pub fn parse_liked(v: &Value) -> Vec<u64> {
    let mut out: Vec<u64> = v
        .as_object()
        .into_iter()
        .flatten()
        .filter(|(_, r)| {
            r.as_array()
                .is_some_and(|a| a.iter().any(|x| x.as_str() == Some("Like")))
        })
        .filter_map(|(id, _)| id.parse().ok())
        .collect();
    out.sort_unstable();
    out
}

/// 投稿（post）の情報（公開の API の `/api/v1/posts/{id}`）。画像は [`CivitaiClient::post_images`] で生成情報ごと取る。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct CivitaiPost {
    pub id: u64,
    /// 題名（なければ空）
    pub title: String,
    /// 説明（HTML を文字にしたもの。なければ空）
    pub detail: String,
    pub tags: Vec<String>,
    /// 公開した日時（ISO 8601）
    pub published_at: Option<String>,
    /// 投稿先のモデルの版（モデルの作例として投稿されたとき）
    pub model_version_id: Option<u64>,
    /// 投稿者
    pub user_id: Option<u64>,
    pub username: Option<String>,
}

/// 版（`/api/v1/model-versions/{id}`）の応答から、使ったモデルとして足す 1 件と、その版のベースモデルを作る。
/// 種類はモデルの種類（Checkpoint・LORA など）、名前はモデルの名前、強さは 1（画像には書かれていないため）。
pub fn post_model_resource(v: &Value) -> Option<(crate::civitai_page::GenResource, String)> {
    let id = v.get("id")?.as_u64()?;
    let model = v.get("model")?;
    let kind = model.get("type").and_then(Value::as_str).unwrap_or("").trim();
    if kind.is_empty() {
        return None;
    }
    Some((
        crate::civitai_page::GenResource {
            kind: kind.to_string(),
            name: model.get("name").and_then(Value::as_str).unwrap_or("").trim().to_string(),
            weight: 1.0,
            version_id: Some(id),
            hash: None,
        },
        s(v, "baseModel"),
    ))
}

/// `/api/v1/posts/{id}` の応答を読む。
pub fn parse_post(v: &Value) -> Option<CivitaiPost> {
    let mut tags: Vec<String> = Vec::new();
    for t in v.get("tags").and_then(Value::as_array).into_iter().flatten() {
        let name = t.get("name").and_then(Value::as_str).or_else(|| t.as_str()).unwrap_or("").trim();
        if !name.is_empty() && !tags.iter().any(|x| x == name) {
            tags.push(name.to_string());
        }
    }
    let text = |p: &str| {
        v.pointer(p)
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|x| !x.is_empty())
            .map(str::to_string)
    };
    Some(CivitaiPost {
        id: v.get("id")?.as_u64()?,
        title: text("/title").unwrap_or_default(),
        detail: html_to_text(v.get("detail").and_then(Value::as_str).unwrap_or("")),
        tags,
        published_at: text("/publishedAt"),
        model_version_id: v.get("modelVersionId").and_then(Value::as_u64),
        user_id: v.pointer("/user/id").and_then(Value::as_u64),
        username: text("/user/username"),
    })
}

/// Civitai のユーザー（公開の API の `/api/v1/users`）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CivitaiUser {
    pub id: u64,
    pub username: String,
    /// アイコンの画像（Civitai の画像のキーか URL）。設定していない・見せない（年齢の制限）ときは None
    pub avatar: Option<String>,
}

/// `/api/v1/users` の応答を読む。
pub fn parse_users(v: &Value) -> Vec<CivitaiUser> {
    v.get("items")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|u| {
                    Some(CivitaiUser {
                        id: u.get("id")?.as_u64()?,
                        username: s(u, "username"),
                        avatar: u
                            .get("avatarUrl")
                            .and_then(Value::as_str)
                            .map(str::trim)
                            .filter(|x| !x.is_empty())
                            .map(str::to_string),
                    })
                })
                .collect()
        })
        .unwrap_or_default()
}

/// Civitai の画像の配信元（サイトの画像の URL と同じ形。キーからアイコンの URL を作るのに使う）
const IMAGE_CDN: &str = "https://image.civitai.com/xG1nkqKTMzGDvpLrqFT7WA";

/// アイコンの画像の URL。Civitai の画像のキー（UUID）なら配信元の URL にし、URL ならそのまま。
pub fn avatar_url(avatar: &str) -> Option<String> {
    let a = avatar.trim();
    if a.starts_with("https://") || a.starts_with("http://") {
        return Some(a.to_string());
    }
    if a.is_empty() || !a.chars().all(|c| c.is_ascii_alphanumeric() || c == '-') {
        return None;
    }
    Some(format!("{IMAGE_CDN}/{a}/width=256/{a}.jpeg"))
}

/// 文字参照（`&amp;`・`&#39;`・`&#x1F600;` など）を戻す。分からないものはそのまま。
fn decode_entities(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut rest = s;
    while let Some(i) = rest.find('&') {
        out.push_str(&rest[..i]);
        let tail = &rest[i..];
        let found = tail
            .find(';')
            .filter(|e| (2..=10).contains(e))
            .and_then(|e| {
                let name = &tail[1..e];
                let c = match name {
                    "amp" => Some('&'),
                    "lt" => Some('<'),
                    "gt" => Some('>'),
                    "quot" => Some('"'),
                    "apos" => Some('\''),
                    "nbsp" => Some(' '),
                    _ => name
                        .strip_prefix('#')
                        .and_then(|n| match n.strip_prefix(['x', 'X']) {
                            Some(h) => u32::from_str_radix(h, 16).ok(),
                            None => n.parse().ok(),
                        })
                        .and_then(char::from_u32),
                };
                c.map(|c| (c, e))
            });
        match found {
            Some((c, e)) => {
                out.push(c);
                rest = &tail[e + 1..];
            }
            None => {
                out.push('&');
                rest = &tail[1..];
            }
        }
    }
    out.push_str(rest);
    out
}

/// 投稿の説明（HTML か、ただの文）を、改行を残した文字にする。タグを除き、段落・改行・項目の区切りを改行にする。
/// 画面には文字として出す（HTML としては描かない）。
pub fn html_to_text(html: &str) -> String {
    let mut out = String::with_capacity(html.len());
    let mut rest = html;
    while let Some(i) = rest.find('<') {
        out.push_str(&rest[..i]);
        let Some(len) = rest[i..].find('>') else {
            out.push_str(&rest[i..]);
            rest = "";
            break;
        };
        let tag = rest[i + 1..i + len].trim().to_ascii_lowercase();
        let closing = tag.starts_with('/');
        let name: String = tag
            .trim_start_matches('/')
            .chars()
            .take_while(char::is_ascii_alphanumeric)
            .collect();
        // 段落などの区切りでは行を改める（続けて改めない）。<br> は書かれた数だけ改める
        let new_line = |out: &mut String| {
            if !out.is_empty() && !out.ends_with('\n') {
                out.push('\n');
            }
        };
        match name.as_str() {
            "br" => out.push('\n'),
            "li" if !closing => {
                new_line(&mut out);
                out.push('・');
            }
            "p" | "div" | "li" | "ul" | "ol" | "h1" | "h2" | "h3" | "h4" | "h5" | "h6" | "blockquote" | "pre" | "tr" => {
                new_line(&mut out)
            }
            _ => {}
        }
        rest = &rest[i + len + 1..];
    }
    out.push_str(rest);
    // 行の前後の空白を除き、続く空行は 1 つにする
    let mut lines: Vec<String> = Vec::new();
    for line in decode_entities(&out).lines() {
        let line = line.split_whitespace().collect::<Vec<_>>().join(" ");
        if line.is_empty() && lines.last().is_none_or(|l| l.is_empty()) {
            continue;
        }
        lines.push(line);
    }
    while lines.last().is_some_and(|l| l.is_empty()) {
        lines.pop();
    }
    lines.join("\n")
}

#[derive(Debug, Clone)]
pub struct CivitaiClient {
    base: String,
    token: Option<String>,
    http: reqwest::Client,
}

impl CivitaiClient {
    /// `base` は通常 `https://civitai.com`（テストでは偽サーバー）。
    pub fn new(base: impl Into<String>, token: Option<String>) -> Self {
        let http = reqwest::Client::builder()
            .connect_timeout(Duration::from_secs(20))
            .build()
            .expect("HTTP クライアントの初期化");
        Self {
            base: base.into().trim_end_matches('/').to_string(),
            token: token.filter(|t| !t.trim().is_empty()),
            http,
        }
    }

    fn auth(&self, req: reqwest::RequestBuilder) -> reqwest::RequestBuilder {
        match &self.token {
            Some(t) => req.bearer_auth(t),
            None => req,
        }
    }

    /// GET を送る（`token` ならトークンも送る）。混み合い（502・503・504）と回数の制限（429）は、
    /// 少し待ってから 2 回までやり直す（Civitai は混んだときに 503 と Retry-After を返す）。
    async fn send_get(&self, path: &str, query: &[(&str, String)], token: bool) -> Result<reqwest::Response, CivitaiError> {
        let mut retried = 0u64;
        loop {
            let mut req = self
                .http
                .get(format!("{}{}", self.base, path))
                .query(query)
                .timeout(Duration::from_secs(30));
            if token {
                req = self.auth(req);
            }
            let res = req
                .send()
                .await
                .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
            if !matches!(res.status().as_u16(), 429 | 502..=504) || retried >= GET_RETRIES {
                return Ok(res);
            }
            retried += 1;
            let wait = res
                .headers()
                .get(reqwest::header::RETRY_AFTER)
                .and_then(|v| v.to_str().ok())
                .and_then(|v| v.trim().parse::<u64>().ok())
                .unwrap_or(2 * retried)
                .min(10);
            tokio::time::sleep(Duration::from_secs(wait)).await;
        }
    }

    async fn get_json(&self, path: &str, query: &[(&str, String)]) -> Result<Value, CivitaiError> {
        self.get_json_as(path, query, true).await
    }

    /// `token` が false なら、登録したトークンがあっても送らない。
    async fn get_json_as(&self, path: &str, query: &[(&str, String)], token: bool) -> Result<Value, CivitaiError> {
        let res = self.send_get(path, query, token).await?;
        if !res.status().is_success() {
            return Err(status_error(res.status()));
        }
        res.json()
            .await
            .map_err(|e| CivitaiError::BadResponse(e.to_string()))
    }

    pub async fn search(&self, q: &SearchQuery) -> Result<SearchPage, CivitaiError> {
        let mut params: Vec<(&str, String)> =
            vec![("limit", "20".into()), ("nsfw", q.nsfw.to_string())];
        if !q.query.trim().is_empty() {
            params.push(("query", q.query.trim().to_string()));
        }
        if !q.kind.is_empty() {
            params.push(("types", q.kind.clone()));
        }
        if !q.base_model.is_empty() {
            params.push(("baseModels", q.base_model.clone()));
        }
        params.push((
            "sort",
            if q.sort.is_empty() {
                "Most Downloaded".into()
            } else {
                q.sort.clone()
            },
        ));
        if let Some(c) = &q.cursor {
            params.push(("cursor", c.clone()));
        }
        parse_search(&self.get_json("/api/v1/models", &params).await?)
    }

    /// SHA256 から、そのファイルが Civitai のどのモデルか調べる。見つからなければ None。
    pub async fn by_hash(
        &self,
        sha256: &str,
    ) -> Result<Option<(CivitaiVersion, u64, String, String)>, CivitaiError> {
        let res = self
            .auth(
                self.http
                    .get(format!(
                        "{}/api/v1/model-versions/by-hash/{}",
                        self.base, sha256
                    ))
                    .timeout(Duration::from_secs(30)),
            )
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        if res.status().as_u16() == 404 {
            return Ok(None);
        }
        if !res.status().is_success() {
            return Err(CivitaiError::BadResponse(format!(
                "{} を返しました",
                res.status()
            )));
        }
        let v: Value = res
            .json()
            .await
            .map_err(|e| CivitaiError::BadResponse(e.to_string()))?;
        let model_id = v.get("modelId").and_then(Value::as_u64).unwrap_or(0);
        let model = v.get("model").cloned().unwrap_or(Value::Null);
        Ok(parse_version(&v).map(|ver| (ver, model_id, s(&model, "name"), s(&model, "type"))))
    }

    /// モデル 1 件（すべての版を含む）を取る。
    pub async fn model(&self, id: u64) -> Result<CivitaiModel, CivitaiError> {
        let v = self.get_json(&format!("/api/v1/models/{id}"), &[]).await?;
        parse_model(&v).ok_or_else(|| CivitaiError::BadResponse("モデルの形が想定と違います".into()))
    }

    /// 版 1 件を取る。戻り値は（版, モデルの id）。
    pub async fn version(&self, id: u64) -> Result<(CivitaiVersion, u64), CivitaiError> {
        let v = self
            .get_json(&format!("/api/v1/model-versions/{id}"), &[])
            .await?;
        let model_id = v.get("modelId").and_then(Value::as_u64).unwrap_or(0);
        parse_version(&v)
            .map(|ver| (ver, model_id))
            .ok_or_else(|| CivitaiError::BadResponse("版の形が想定と違います".into()))
    }

    /// 画像 1 枚の生成情報を取る。見つからなければ None。
    pub async fn image(
        &self,
        id: u64,
    ) -> Result<Option<crate::civitai_page::ImageGen>, CivitaiError> {
        let v = self
            .get_json(
                "/api/v1/images",
                &[
                    ("imageId", id.to_string()),
                    ("nsfw", "X".into()),
                    ("withMeta", "true".into()),
                ],
            )
            .await?;
        let mut found_gen = v
            .get("items")
            .and_then(Value::as_array)
            .and_then(|a| a.iter().find(|i| i.get("id").and_then(Value::as_u64) == Some(id)))
            .and_then(crate::civitai_page::parse_image_gen);
        if let Some(g) = found_gen.as_mut() {
            self.fill_post_model(std::slice::from_mut(g)).await;
        }
        Ok(found_gen)
    }

    /// 画像に使ったモデルが 1 つも書かれていないとき、その画像の投稿の「投稿先のモデルの版」
    /// （モデルの作例として投稿された画像。サイトの画像のページはこれを使ったモデルとして出す）を足す。
    /// 取れなければ何もしない（生成情報はそのまま使える）。同じ投稿は 1 回だけ調べる。
    pub async fn fill_post_model(&self, gens: &mut [crate::civitai_page::ImageGen]) {
        let mut found: std::collections::HashMap<u64, Option<(crate::civitai_page::GenResource, String)>> =
            std::collections::HashMap::new();
        for g in gens.iter_mut() {
            if !g.resources.is_empty() {
                continue;
            }
            let Some(post_id) = g.post_id else { continue };
            if !found.contains_key(&post_id) {
                let mut res = None;
                if let Ok(Some(post)) = self.post(post_id).await {
                    if let Some(vid) = post.model_version_id {
                        if let Ok(Some(v)) = self.get_public(&format!("/api/v1/model-versions/{vid}"), &[]).await {
                            res = post_model_resource(&v);
                        }
                    }
                }
                found.insert(post_id, res);
            }
            if let Some(Some((r, base))) = found.get(&post_id) {
                g.resources.push(r.clone());
                if g.base_model.trim().is_empty() {
                    g.base_model = base.clone();
                }
            }
        }
    }

    /// 投稿（post）の画像をすべて取る。生成情報がない画像も含め、投稿に並んだ順（id の順）にする。
    ///
    /// 公開の投稿は、トークンを送らずに取る（Civitai はトークンを送った人に合わせて一覧を作るので、
    /// そのアカウントの設定で抜ける画像がある）。トークンがあれば送っても取り、どちらかにある画像を合わせる
    /// （自分の投稿の、まだ公開していない画像なども入る）。片方だけ失敗したら、取れたほうを使う。
    pub async fn post_images(
        &self,
        post_id: u64,
    ) -> Result<Vec<crate::civitai_page::ImageGen>, CivitaiError> {
        let mut all = self.post_images_merged(post_id).await?;
        self.fill_post_model(&mut all).await;
        Ok(all)
    }

    async fn post_images_merged(
        &self,
        post_id: u64,
    ) -> Result<Vec<crate::civitai_page::ImageGen>, CivitaiError> {
        let public = self.post_images_as(post_id, false).await;
        if self.token.is_none() {
            return public;
        }
        let signed = self.post_images_as(post_id, true).await;
        match (public, signed) {
            (Ok(mut all), Ok(more)) => {
                for g in more {
                    if !all.iter().any(|x| x.image_id == g.image_id) {
                        all.push(g);
                    }
                }
                all.sort_by_key(|g| g.image_id);
                Ok(all)
            }
            (Ok(all), Err(_)) | (Err(_), Ok(all)) => Ok(all),
            (Err(e), Err(_)) => Err(e),
        }
    }

    async fn post_images_as(
        &self,
        post_id: u64,
        token: bool,
    ) -> Result<Vec<crate::civitai_page::ImageGen>, CivitaiError> {
        let mut out: Vec<crate::civitai_page::ImageGen> = Vec::new();
        let mut cursor: Option<String> = None;
        // 1 回で 100 枚。とても大きな投稿でも、際限なく取りに行かない
        for _ in 0..10 {
            let mut q = vec![
                ("postId", post_id.to_string()),
                ("limit", "100".into()),
                ("nsfw", "X".into()),
                ("withMeta", "true".into()),
            ];
            if let Some(c) = &cursor {
                q.push(("cursor", c.clone()));
            }
            let v = self.get_json_as("/api/v1/images", &q, token).await?;
            if let Some(items) = v.get("items").and_then(Value::as_array) {
                for g in items.iter().filter_map(crate::civitai_page::parse_image_gen) {
                    if !out.iter().any(|x| x.image_id == g.image_id) {
                        out.push(g);
                    }
                }
            }
            cursor = v
                .pointer("/metadata/nextCursor")
                .and_then(|c| match c {
                    Value::String(s) if !s.is_empty() => Some(s.clone()),
                    Value::Number(n) => Some(n.to_string()),
                    _ => None,
                });
            if cursor.is_none() {
                break;
            }
        }
        out.sort_by_key(|g| g.image_id);
        Ok(out)
    }

    /// 公開の API を、トークンを送らずに呼ぶ（送ると Civitai のキャッシュが効かない）。混み合い・回数の制限はやり直す。
    /// 見つからなければ（404）None。
    async fn get_public(&self, path: &str, query: &[(&str, String)]) -> Result<Option<Value>, CivitaiError> {
        let res = self.send_get(path, query, false).await?;
        match res.status().as_u16() {
            404 => return Ok(None),
            _ if !res.status().is_success() => return Err(status_error(res.status())),
            _ => {}
        }
        res.json()
            .await
            .map(Some)
            .map_err(|e| CivitaiError::BadResponse(e.to_string()))
    }

    /// 投稿の題名・説明・タグ・投稿者。見つからない（非公開・審査中・消された）ときは None。
    pub async fn post(&self, id: u64) -> Result<Option<CivitaiPost>, CivitaiError> {
        Ok(self
            .get_public(&format!("/api/v1/posts/{id}"), &[])
            .await?
            .as_ref()
            .and_then(parse_post))
    }

    /// ユーザー（名前・アイコン）を id でまとめて取る（50 件ずつ）。見つからない・消されたユーザーは入らない。
    pub async fn users(&self, ids: &[u64]) -> Result<Vec<CivitaiUser>, CivitaiError> {
        let mut out: Vec<CivitaiUser> = Vec::new();
        for chunk in ids.chunks(50) {
            let list = chunk.iter().map(u64::to_string).collect::<Vec<_>>().join(",");
            if let Some(v) = self.get_public("/api/v1/users", &[("ids", list)]).await? {
                out.extend(parse_users(&v));
            }
        }
        Ok(out)
    }

    /// トークンの持ち主のアカウント。
    pub async fn me(&self) -> Result<CivitaiAccount, CivitaiError> {
        let token = self.token.as_ref().ok_or(CivitaiError::NeedAccountToken)?;
        let res = self
            .http
            .get(format!("{}/api/v1/me", self.base))
            .bearer_auth(token)
            .timeout(Duration::from_secs(30))
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        if matches!(res.status().as_u16(), 401 | 403) {
            return Err(CivitaiError::TokenRejected);
        }
        if !res.status().is_success() {
            return Err(CivitaiError::BadResponse(format!("{} を返しました", res.status())));
        }
        let v: Value = res
            .json()
            .await
            .map_err(|e| CivitaiError::BadResponse(e.to_string()))?;
        parse_account(&v).ok_or(CivitaiError::TokenRejected)
    }

    /// サイトの内部の API（tRPC）を、トークンで呼ぶ。公開の API にない「自分のコレクション」を読む・
    /// コレクションに入れる・👍 を付けるのに使う。`write` なら書き込み（POST）。戻り値は応答の JSON そのまま。
    async fn trpc_raw(&self, procedure: &str, input: Value, write: bool) -> Result<Value, CivitaiError> {
        let token = self.token.as_ref().ok_or(CivitaiError::NeedAccountToken)?;
        let url = format!("{}/api/trpc/{procedure}", self.base);
        let input = serde_json::json!({ "json": input });
        let req = if write {
            self.http.post(url).json(&input)
        } else {
            self.http.get(url).query(&[("input", input.to_string())])
        };
        let res = req
            .bearer_auth(token)
            .timeout(Duration::from_secs(60))
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        let status = res.status();
        if status.as_u16() == 429 {
            return Err(CivitaiError::RateLimited);
        }
        // エラーの応答も JSON（error.json.data.code で理由が分かる）
        res.json()
            .await
            .map_err(|e| CivitaiError::BadResponse(format!("{status}: {e}")))
    }

    async fn trpc(&self, procedure: &str, input: Value) -> Result<Value, CivitaiError> {
        trpc_data(&self.trpc_raw(procedure, input, false).await?)
    }

    /// 書き込み（と、そのための読み取り）。権限が足りなければ `scope`（何の権限か）を添えたエラーにする。
    async fn trpc_scoped(
        &self,
        procedure: &str,
        input: Value,
        write: bool,
        scope: &'static str,
    ) -> Result<Value, CivitaiError> {
        trpc_scoped_data(&self.trpc_raw(procedure, input, write).await?, scope)
    }

    /// コレクションに画像・モデルを入れる（100 件ずつ）。もう入っているものは Civitai が飛ばす。
    pub async fn collect(
        &self,
        collection_id: u64,
        kind: CollectKind,
        ids: &[u64],
    ) -> Result<(), CivitaiError> {
        for chunk in ids.chunks(100) {
            let mut input = serde_json::json!({ "collectionId": collection_id });
            input[kind.ids_key()] = serde_json::json!(chunk);
            self.trpc_scoped("collection.bulkSaveItems", input, true, SCOPE_COLLECTIONS_WRITE)
                .await?;
        }
        Ok(())
    }

    /// 非公開のコレクションを作る。
    pub async fn create_collection(
        &self,
        name: &str,
        kind: CollectKind,
    ) -> Result<CivitaiCollection, CivitaiError> {
        let v = self
            .trpc_scoped(
                "collection.upsert",
                serde_json::json!({ "name": name, "type": kind.type_name(), "read": "Private", "write": "Private" }),
                true,
                SCOPE_COLLECTIONS_WRITE,
            )
            .await?;
        parse_collections(&Value::Array(vec![v]))
            .into_iter()
            .next()
            .ok_or_else(|| CivitaiError::BadResponse("作ったコレクションの形が想定と違います".into()))
    }

    /// 与えた画像のうち、自分が 👍 を付けているもの（100 件ずつ確かめる）。
    pub async fn my_liked_images(&self, ids: &[u64]) -> Result<Vec<u64>, CivitaiError> {
        let mut out: Vec<u64> = Vec::new();
        for chunk in ids.chunks(100) {
            let v = self
                .trpc_scoped(
                    "reaction.getMyImageReactions",
                    serde_json::json!({ "imageIds": chunk }),
                    false,
                    SCOPE_USER_READ,
                )
                .await?;
            out.extend(parse_liked(&v));
        }
        Ok(out)
    }

    /// 画像の 👍 を付け外しする。付いているものに使うと外れるので、先に `my_liked_images` で確かめる。
    pub async fn toggle_like(&self, image_id: u64) -> Result<Toggled, CivitaiError> {
        let v = self
            .trpc_scoped(
                "reaction.toggle",
                serde_json::json!({ "entityId": image_id, "entityType": "image", "reaction": "Like" }),
                true,
                SCOPE_SOCIAL_WRITE,
            )
            .await?;
        Ok(match v.as_str() {
            Some("created") => Toggled::Created,
            Some("removed") => Toggled::Removed,
            _ => Toggled::Nothing,
        })
    }

    /// トークンの持ち主のコレクション（自分のもの・フォローしているもの）。
    pub async fn my_collections(&self) -> Result<Vec<CivitaiCollection>, CivitaiError> {
        let v = self
            .trpc("collection.getAllUser", serde_json::json!({ "permission": "VIEW" }))
            .await?;
        Ok(parse_collections(&v))
    }

    /// コレクションに入っているものをすべて（とても大きなコレクションでも 1 万件まで）。
    pub async fn collection_items(&self, collection_id: u64) -> Result<CollectionItems, CivitaiError> {
        let mut out = CollectionItems::default();
        let mut cursor: Option<String> = None;
        for _ in 0..100 {
            let mut input = serde_json::json!({ "collectionId": collection_id, "limit": 100 });
            if let Some(c) = &cursor {
                input["cursor"] = Value::String(c.clone());
            }
            let page = self.trpc("collection.getAllCollectionItems", input).await?;
            cursor = add_collection_items(&page, &mut out);
            if cursor.is_none() {
                break;
            }
        }
        Ok(out)
    }

    /// モデルを id でまとめて取る（100 件ずつ）。見つからない・消されたものは入らない。
    pub async fn models_by_ids(&self, ids: &[u64]) -> Result<Vec<CivitaiModel>, CivitaiError> {
        let mut out: Vec<CivitaiModel> = Vec::new();
        for chunk in ids.chunks(100) {
            let list = chunk.iter().map(u64::to_string).collect::<Vec<_>>().join(",");
            let v = self
                .get_json(
                    "/api/v1/models",
                    &[
                        ("ids", list),
                        ("limit", "100".into()),
                        ("nsfw", "true".into()),
                    ],
                )
                .await?;
            out.extend(parse_search(&v)?.items);
        }
        // 頼んだ順にそろえる
        out.sort_by_key(|m| ids.iter().position(|x| *x == m.id).unwrap_or(usize::MAX));
        out.dedup_by_key(|m| m.id);
        Ok(out)
    }

    /// Civitai の画像（image.civitai.com）を取る。戻り値は（中身, Content-Type）。トークンは送らない。
    pub async fn fetch_image(&self, url: &str) -> Result<(Vec<u8>, String), CivitaiError> {
        if !crate::civitai_page::is_civitai_image_url(url) {
            return Err(CivitaiError::BadResponse(format!(
                "Civitai の画像の URL ではありません: {url}"
            )));
        }
        let res = self
            .http
            .get(url)
            .timeout(Duration::from_secs(120))
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        if !res.status().is_success() {
            return Err(CivitaiError::BadResponse(format!(
                "画像の取得で {} を返しました",
                res.status()
            )));
        }
        let kind = res
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .to_ascii_lowercase();
        let body = res
            .bytes()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        Ok((body.to_vec(), kind))
    }

    /// Civitai の画像の配信元から、大きいもの（動画）を `part` に書きながら取る（全部をいちどにメモリに持たない）。
    /// 書き終えたら名前を変えるのは呼ぶ側。失敗したら `part` を消す。戻り値は Content-Type（小文字）。
    pub async fn fetch_to_file(&self, url: &str, part: &Path) -> Result<String, CivitaiError> {
        use std::io::Write;
        if !crate::civitai_page::is_civitai_image_url(url) {
            return Err(CivitaiError::BadResponse(format!(
                "Civitai の画像の URL ではありません: {url}"
            )));
        }
        let mut res = self
            .http
            .get(url)
            // 動画は数十 MB になることもある。止まったままにはしない
            .timeout(Duration::from_secs(30 * 60))
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        if !res.status().is_success() {
            return Err(CivitaiError::BadResponse(format!(
                "動画の取得で {} を返しました",
                res.status()
            )));
        }
        let kind = res
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .to_ascii_lowercase();
        let written = async {
            let mut file = std::io::BufWriter::new(std::fs::File::create(part)?);
            while let Some(chunk) = res
                .chunk()
                .await
                .map_err(|e| CivitaiError::Unreachable(e.to_string()))?
            {
                file.write_all(&chunk)?;
            }
            file.flush()?;
            Ok::<(), CivitaiError>(())
        }
        .await;
        if let Err(e) = written {
            let _ = std::fs::remove_file(part);
            return Err(e);
        }
        Ok(kind)
    }

    /// 版の作例のうち、生成情報（プロンプト）があるものを最大 `limit` 枚取る。
    pub async fn version_examples(
        &self,
        version_id: u64,
        nsfw: bool,
        limit: usize,
    ) -> Result<Vec<crate::civitai_page::ImageGen>, CivitaiError> {
        let v = self
            .get_json(
                "/api/v1/images",
                &[
                    ("modelVersionId", version_id.to_string()),
                    ("limit", "60".into()),
                    ("nsfw", if nsfw { "X" } else { "None" }.into()),
                    ("withMeta", "true".into()),
                    ("sort", "Most Reactions".into()),
                ],
            )
            .await?;
        Ok(v.get("items")
            .and_then(Value::as_array)
            .map(|a| {
                a.iter()
                    .filter_map(crate::civitai_page::parse_image_gen)
                    .filter(|g| g.has_prompt())
                    .take(limit)
                    .collect()
            })
            .unwrap_or_default())
    }

    /// ファイルを `dest` にダウンロードする（中断からの再開・SHA256 の照合は [`crate::download::fetch_to_file`]）。
    pub async fn download(
        &self,
        url: &str,
        dest: &Path,
        expected_sha256: Option<&str>,
        progress: impl FnMut(u64, Option<u64>),
        cancelled: impl Fn() -> bool,
    ) -> Result<String, CivitaiError> {
        let Some(token) = self.token.as_deref() else {
            return Err(CivitaiError::NeedToken);
        };
        download::fetch_to_file(
            &self.http,
            url,
            Some(token),
            dest,
            expected_sha256,
            progress,
            cancelled,
        )
        .await
        .map_err(|e| match e {
            FetchError::Unreachable(m) => CivitaiError::Unreachable(m),
            FetchError::Status(s @ (401 | 403)) => CivitaiError::Denied(s),
            FetchError::Status(s) => CivitaiError::BadResponse(format!("{s} を返しました")),
            FetchError::Io(e) => CivitaiError::Io(e),
            FetchError::HashMismatch => CivitaiError::HashMismatch,
            FetchError::Cancelled => CivitaiError::Cancelled,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn reads_the_post_model_as_a_used_resource() {
        // 画像に生成情報のモデルがなく、投稿がモデル（LoRA）の作例として投稿されているとき
        let v = json!({
            "id": 3133108, "name": "anima", "baseModel": "Anima", "modelId": 18324,
            "model": { "name": "Sample style LoRA", "type": "LORA" }
        });
        let (r, base) = post_model_resource(&v).unwrap();
        assert_eq!(r.kind, "LORA");
        assert_eq!(r.name, "Sample style LoRA");
        assert_eq!(r.version_id, Some(3133108));
        assert_eq!(r.weight, 1.0);
        assert_eq!(base, "Anima");
        assert!(post_model_resource(&json!({ "id": 1, "model": {} })).is_none());
    }

    /// 本物の Civitai で、画像の生成情報にモデルがない画像の、投稿先のモデルを読む（キーは使わない）。
    /// `KILN_CIVITAI_IMAGE` に画像の id、`KILN_CIVITAI_BASE` に接続先（既定は civitai.red）。
    #[tokio::test]
    #[ignore]
    async fn real_image_reads_post_model() {
        let id: u64 = std::env::var("KILN_CIVITAI_IMAGE").expect("KILN_CIVITAI_IMAGE").parse().unwrap();
        let base = std::env::var("KILN_CIVITAI_BASE").unwrap_or_else(|_| "https://civitai.red".into());
        let c = CivitaiClient::new(base, None);
        let g = c.image(id).await.unwrap().expect("画像がない");
        println!("base={} resources={:?}", g.base_model, g.resources);
        assert!(!g.resources.is_empty());
    }

    fn sample() -> Value {
        json!({
            "items": [{
                "id": 101,
                "name": "Rain Light",
                "type": "LORA",
                "nsfw": false,
                "allowCommercialUse": ["Image", "RentCivit"],
                "creator": {"username": "maker"},
                "stats": {"downloadCount": 12400},
                "tags": ["concept", "lighting", " ", {"name": "rain"}],
                "modelVersions": [{
                    "id": 202,
                    "name": "v1.0",
                    "baseModel": "Illustrious",
                    "trainedWords": ["rain light", " "],
                    "images": [{"url": "https://example/video.mp4", "type": "video"}, {"url": "https://example/a.jpeg", "type": "image"}],
                    "files": [
                        {"id": 1, "name": "rain.pt", "sizeKB": 100.0, "metadata": {"format": "PickleTensor"}, "downloadUrl": "https://x/1", "primary": false},
                        {"id": 2, "name": "rain.safetensors", "sizeKB": 223232.5, "metadata": {"format": "SafeTensor"},
                         "hashes": {"SHA256": "ABCDEF"}, "downloadUrl": "https://civitai.com/api/download/models/202", "primary": true}
                    ]
                }]
            }],
            "metadata": {"nextCursor": "1|2"}
        })
    }

    #[test]
    fn reads_collections_and_their_items() {
        let list = parse_collections(&json!([
            {"id": 11, "name": "Bookmarked Models", "type": "Model", "mode": "Bookmark", "read": "Private", "userId": 5, "image": null},
            {"id": 12, "name": "好きな絵", "type": "Image", "mode": null, "read": "Public", "userId": 5},
            {"name": "id なし"}
        ]));
        assert_eq!(list.len(), 2);
        assert_eq!((list[0].kind.as_str(), list[0].mode.as_str(), list[0].user_id), ("Model", "Bookmark", 5));
        assert_eq!(list[1].mode, "");

        let mut items = CollectionItems::default();
        let next = add_collection_items(
            &json!({
                "nextCursor": "987",
                "collectionItems": [
                    {"id": 1, "type": "model", "data": {"id": 4201}},
                    {"id": 2, "type": "image", "data": {"id": 777}},
                    {"id": 3, "type": "post", "data": {"id": 55}},
                    {"id": 4, "type": "article", "data": {"id": 9}},
                    {"id": 5, "type": "image", "data": {"id": 777}},
                    {"id": 6, "type": "model"}
                ]
            }),
            &mut items,
        );
        assert_eq!(next.as_deref(), Some("987"));
        assert_eq!((items.models.clone(), items.images.clone(), items.posts.clone(), items.articles), (vec![4201], vec![777], vec![55], 1));
        assert_eq!(add_collection_items(&json!({"collectionItems": []}), &mut items), None);
    }

    #[test]
    fn explains_trpc_errors() {
        let ok = trpc_data(&json!({"result": {"data": {"json": [1, 2], "meta": {}}}})).unwrap();
        assert_eq!(ok, json!([1, 2]));
        let err = |code: &str| {
            trpc_data(&json!({"error": {"json": {"message": "no", "code": -1, "data": {"code": code, "httpStatus": 401}}}}))
                .unwrap_err()
        };
        assert!(matches!(err("UNAUTHORIZED"), CivitaiError::TokenRejected));
        assert!(matches!(err("FORBIDDEN"), CivitaiError::NoScope(_)));
        assert!(matches!(err("BAD_REQUEST"), CivitaiError::BadResponse(_)));
        assert!(trpc_data(&json!({"result": {}})).is_err());
    }

    #[test]
    fn explains_write_errors_with_the_needed_scope() {
        let err = |code: &str, msg: &str| {
            trpc_scoped_data(
                &json!({"error": {"json": {"message": msg, "code": -1, "data": {"code": code, "httpStatus": 403}}}}),
                SCOPE_SOCIAL_WRITE,
            )
            .unwrap_err()
        };
        let e = err("FORBIDDEN", "Your API key does not have the required scope for this action");
        assert!(matches!(e, CivitaiError::MissingScope(s) if s == SCOPE_SOCIAL_WRITE));
        assert!(e.to_string().contains("Social の Write"), "{e}");
        // 権限ではない断り（ほかの人のコレクションなど）は、Civitai の文言のまま
        let e = err("FORBIDDEN", "You do not have permission to add items to this collection.");
        assert!(matches!(&e, CivitaiError::Refused(m) if m.contains("permission")), "{e}");
        assert!(matches!(err("TOO_MANY_REQUESTS", "slow down"), CivitaiError::RateLimited));
        assert!(matches!(err("UNAUTHORIZED", ""), CivitaiError::TokenRejected));
        assert!(matches!(err("NOT_FOUND", ""), CivitaiError::Refused(m) if m == "NOT_FOUND"));
        // 書き込みは中身のない応答もある
        assert_eq!(trpc_scoped_data(&json!({"result": {"data": {}}}), SCOPE_SOCIAL_WRITE).unwrap(), Value::Null);
        assert_eq!(trpc_scoped_data(&json!({"result": {"data": {"json": "created"}}}), SCOPE_SOCIAL_WRITE).unwrap(), json!("created"));
        assert!(trpc_scoped_data(&json!({}), SCOPE_SOCIAL_WRITE).is_err());
    }

    #[test]
    fn reads_what_the_key_may_do() {
        // 読み取りだけのキー（Read Only: UserRead・CollectionsRead など）
        let read_only = parse_account(&json!({"id": 5, "username": "someone", "tokenScope": 1 | (1 << 17) | (1 << 1)})).unwrap();
        assert_eq!((read_only.key_allows(SCOPE_BITS_COLLECT), read_only.key_allows(SCOPE_BITS_LIKE)), (Some(false), Some(false)));
        // Full Access
        let full = parse_account(&json!({"id": 5, "username": "someone", "tokenScope": (1u64 << 25) - 1})).unwrap();
        assert_eq!((full.key_allows(SCOPE_BITS_COLLECT), full.key_allows(SCOPE_BITS_LIKE)), (Some(true), Some(true)));
        // Social の Write だけあっても、付いているかを読めなければ 👍 は付けない
        let social = parse_account(&json!({"id": 5, "tokenScope": (1 << 19) | (1 << 18)})).unwrap();
        assert_eq!((social.key_allows(SCOPE_BITS_COLLECT), social.key_allows(SCOPE_BITS_LIKE)), (Some(true), Some(false)));
        // ログインの画面から（キーでない）は分からない
        let session = parse_account(&json!({"id": 5, "username": "someone"})).unwrap();
        assert_eq!(session.key_allows(SCOPE_BITS_LIKE), None);
        assert!(parse_account(&json!({"username": "no id"})).is_none());
    }

    #[test]
    fn reads_a_post_and_its_author() {
        let p = parse_post(&json!({
            "id": 900,
            "title": "  夜の街  ",
            "detail": "<p>雨の日の参考画像です。<span data-type=\"mention\">@someone</span> さんの LoRA を使いました。</p><p>設定は&nbsp;下に&amp;そのまま</p><ul><li>1 枚目</li><li>2 枚目</li></ul>",
            "nsfwLevel": 1,
            "publishedAt": "2026-11-10T13:37:11.671Z",
            "modelVersionId": 3091481,
            "user": {"id": 4021, "username": "night-maker"},
            "tags": [{"id": 1, "name": "city"}, {"id": 2, "name": " rain "}, {"id": 3, "name": "city"}, {"id": 4}],
            "images": []
        }))
        .unwrap();
        assert_eq!((p.id, p.title.as_str(), p.user_id, p.username.as_deref()), (900, "夜の街", Some(4021), Some("night-maker")));
        assert_eq!(p.detail, "雨の日の参考画像です。@someone さんの LoRA を使いました。\n設定は 下に&そのまま\n・1 枚目\n・2 枚目");
        assert_eq!(p.tags, vec!["city", "rain"]);
        assert_eq!((p.published_at.as_deref(), p.model_version_id), (Some("2026-11-10T13:37:11.671Z"), Some(3091481)));
        // 題名・説明・投稿先がない投稿
        let bare = parse_post(&json!({"id": 901, "title": null, "detail": null, "modelVersionId": null, "user": {"id": 5, "username": "x"}, "tags": []})).unwrap();
        assert_eq!((bare.title.as_str(), bare.detail.as_str(), bare.model_version_id), ("", "", None));
        assert!(parse_post(&json!({"error": "Post not found"})).is_none());
    }

    #[test]
    fn turns_post_descriptions_into_text() {
        // ただの文（改行あり）はそのまま
        assert_eq!(html_to_text("一行目\n\n\n二行目  \n"), "一行目\n\n二行目");
        assert_eq!(html_to_text("a<br>b<br/>c</p>"), "a\nb\nc");
        assert_eq!(html_to_text("&lt;lora:x:1&gt; &#39;q&#39; &#x41; &unknown; & 1"), "<lora:x:1> 'q' A &unknown; & 1");
        // 閉じていない < は残す
        assert_eq!(html_to_text("a < b"), "a < b");
        assert_eq!(html_to_text(""), "");
    }

    #[test]
    fn reads_users_and_their_icons() {
        let users = parse_users(&json!({"items": [
            {"id": 434884, "username": "maker", "avatarUrl": "7ba5e847-8124-4648-89e9-d0f6f494eb05", "avatarNsfw": 1, "meta": null},
            {"id": 191944, "username": "hidden", "avatarUrl": null, "avatarNsfw": 2},
            {"username": "no id"}
        ]}));
        assert_eq!(users.len(), 2);
        assert_eq!(users[0].avatar.as_deref(), Some("7ba5e847-8124-4648-89e9-d0f6f494eb05"));
        assert_eq!(users[1].avatar, None);
        assert_eq!(
            avatar_url("7ba5e847-8124-4648-89e9-d0f6f494eb05").as_deref(),
            Some("https://image.civitai.com/xG1nkqKTMzGDvpLrqFT7WA/7ba5e847-8124-4648-89e9-d0f6f494eb05/width=256/7ba5e847-8124-4648-89e9-d0f6f494eb05.jpeg")
        );
        assert!(crate::civitai_page::is_civitai_image_url(&avatar_url("7ba5e847-8124").unwrap()));
        assert_eq!(avatar_url("https://example.com/a.png").as_deref(), Some("https://example.com/a.png"));
        assert_eq!(avatar_url("../x"), None);
        assert_eq!(avatar_url(" "), None);
        assert!(parse_users(&json!({})).is_empty());
    }

    #[test]
    fn reads_which_images_are_liked() {
        let v = json!({"30": ["Like", "Heart"], "10": ["Like"], "20": ["Heart"], "x": ["Like"], "40": []});
        assert_eq!(parse_liked(&v), vec![10, 30]);
        assert!(parse_liked(&json!(null)).is_empty());
    }

    #[tokio::test]
    async fn account_reads_need_a_token() {
        let c = CivitaiClient::new("http://127.0.0.1:9", None);
        assert!(matches!(c.my_collections().await, Err(CivitaiError::NeedAccountToken)));
        assert!(matches!(c.me().await, Err(CivitaiError::NeedAccountToken)));
    }

    #[test]
    fn parses_search_results() {
        let page = parse_search(&sample()).unwrap();
        assert_eq!(page.next_cursor.as_deref(), Some("1|2"));
        let m = &page.items[0];
        assert_eq!(
            (m.id, m.kind.as_str(), m.downloads, m.creator.as_deref()),
            (101, "LORA", 12400, Some("maker"))
        );
        assert_eq!(m.license_label(), "商用利用可");
        // タグ（カテゴリーを含む）。空のものは除き、古い形（{ name }）も読む
        assert_eq!(m.tags, vec!["concept", "lighting", "rain"]);
        let v = &m.versions[0];
        assert_eq!(v.trained_words, vec!["rain light"]);
        assert_eq!(
            v.preview_url.as_deref(),
            Some("https://example/a.jpeg"),
            "動画はプレビューにしない"
        );
        let f = v.main_file().unwrap();
        assert_eq!(
            (f.id, f.sha256.as_deref(), f.is_safe()),
            (2, Some("abcdef"), true)
        );
        assert!(!v.files[0].is_safe());
        assert!(parse_search(&json!({})).is_err());
    }

    #[test]
    fn commercial_use_formats() {
        assert_eq!(parse_commercial(Some(&json!(["Image"]))), Some(true));
        assert_eq!(parse_commercial(Some(&json!([]))), Some(false));
        assert_eq!(parse_commercial(Some(&json!("None"))), Some(false));
        assert_eq!(parse_commercial(Some(&json!("Sell"))), Some(true));
        assert_eq!(parse_commercial(None), None);
    }

    #[test]
    fn file_hash_matches_known_value() {
        let p = std::env::temp_dir().join(format!("kiln-hash-{}", std::process::id()));
        std::fs::write(&p, b"abc").unwrap();
        assert_eq!(
            file_sha256(&p).unwrap(),
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
        );
        std::fs::remove_file(&p).ok();
    }

    #[tokio::test]
    async fn download_requires_token() {
        let c = CivitaiClient::new("http://127.0.0.1:1", None);
        let r = c
            .download(
                "http://127.0.0.1:1/x",
                Path::new("/tmp/x"),
                None,
                |_, _| {},
                || false,
            )
            .await;
        assert!(matches!(r, Err(CivitaiError::NeedToken)));
    }
}
