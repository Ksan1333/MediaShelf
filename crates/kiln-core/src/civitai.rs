//! Civitai 連携: モデルの検索、ハッシュからの照合、ダウンロード（中断からの再開・SHA256 検証）。
//!
//! 閲覧はトークンなしでも使えるが、ダウンロードには API トークンが必要。
//! トークンの保存は呼び出し側（OS の資格情報ストア）が受け持ち、ここでは受け取るだけ。

use std::{
    io::{Read, Write},
    path::{Path, PathBuf},
    time::Duration,
};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use thiserror::Error;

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
            || self.name.to_ascii_lowercase().ends_with(".safetensors")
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
        // 画像（動画でないもの）の最初の1枚をプレビューにする
        preview_url: v
            .get("images")
            .and_then(Value::as_array)
            .and_then(|a| {
                a.iter()
                    .find(|i| i.get("type").and_then(Value::as_str).unwrap_or("image") == "image")
            })
            .map(|i| s(i, "url"))
            .filter(|u| !u.is_empty()),
    })
}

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

    async fn get_json(&self, path: &str, query: &[(&str, String)]) -> Result<Value, CivitaiError> {
        let res = self
            .auth(
                self.http
                    .get(format!("{}{}", self.base, path))
                    .query(query)
                    .timeout(Duration::from_secs(30)),
            )
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        if !res.status().is_success() {
            return Err(CivitaiError::BadResponse(format!(
                "{} を返しました",
                res.status()
            )));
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

    /// ファイルを `dest` にダウンロードする。
    ///
    /// - 途中のデータは `<dest>.part` に置き、次回は続きから取得する
    /// - `expected_sha256` があれば照合し、一致しなければ削除してエラー
    /// - `progress(受信済み, 全体)` を適宜呼ぶ。`cancelled()` が true になったら中断（`.part` は残す）
    pub async fn download(
        &self,
        url: &str,
        dest: &Path,
        expected_sha256: Option<&str>,
        mut progress: impl FnMut(u64, Option<u64>),
        cancelled: impl Fn() -> bool,
    ) -> Result<String, CivitaiError> {
        if self.token.is_none() {
            return Err(CivitaiError::NeedToken);
        }
        if let Some(parent) = dest.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let part = part_path(dest);
        let mut hasher = Sha256::new();
        let mut have = 0u64;
        if part.exists() {
            // 既にある分をハッシュに含めてから続きを取る
            let mut f = std::fs::File::open(&part)?;
            let mut buf = vec![0u8; 1 << 20];
            loop {
                let n = f.read(&mut buf)?;
                if n == 0 {
                    break;
                }
                hasher.update(&buf[..n]);
                have += n as u64;
            }
        }

        let mut req = self.auth(self.http.get(url));
        if have > 0 {
            req = req.header(reqwest::header::RANGE, format!("bytes={have}-"));
        }
        let mut res = req
            .send()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?;
        let status = res.status().as_u16();
        if status == 401 || status == 403 {
            return Err(CivitaiError::Denied(status));
        }
        if !(200..300).contains(&status) {
            return Err(CivitaiError::BadResponse(format!("{status} を返しました")));
        }
        // サーバーが続きからの取得に応じなかった（200）場合は最初からやり直す
        if have > 0 && status != 206 {
            have = 0;
            hasher = Sha256::new();
        }
        let total = res.content_length().map(|n| n + have);
        let mut file = std::fs::OpenOptions::new()
            .create(true)
            .write(true)
            .append(have > 0)
            .truncate(have == 0)
            .open(&part)?;
        progress(have, total);
        while let Some(chunk) = res
            .chunk()
            .await
            .map_err(|e| CivitaiError::Unreachable(e.to_string()))?
        {
            if cancelled() {
                return Err(CivitaiError::Cancelled);
            }
            file.write_all(&chunk)?;
            hasher.update(&chunk);
            have += chunk.len() as u64;
            progress(have, total);
        }
        file.flush()?;
        drop(file);

        let digest = to_hex(&hasher.finalize());
        if let Some(expected) = expected_sha256 {
            if !digest.eq_ignore_ascii_case(expected) {
                let _ = std::fs::remove_file(&part);
                return Err(CivitaiError::HashMismatch);
            }
        }
        std::fs::rename(&part, dest)?;
        Ok(digest)
    }
}

pub fn part_path(dest: &Path) -> PathBuf {
    let mut name = dest.file_name().unwrap_or_default().to_os_string();
    name.push(".part");
    dest.with_file_name(name)
}

fn to_hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// ファイルの SHA256（手持ちのモデルの照合用）。
pub fn file_sha256(path: &Path) -> std::io::Result<String> {
    let mut f = std::fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buf = vec![0u8; 1 << 20];
    loop {
        let n = f.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(to_hex(&hasher.finalize()))
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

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
    fn parses_search_results() {
        let page = parse_search(&sample()).unwrap();
        assert_eq!(page.next_cursor.as_deref(), Some("1|2"));
        let m = &page.items[0];
        assert_eq!(
            (m.id, m.kind.as_str(), m.downloads, m.creator.as_deref()),
            (101, "LORA", 12400, Some("maker"))
        );
        assert_eq!(m.license_label(), "商用利用可");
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
