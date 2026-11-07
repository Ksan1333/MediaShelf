//! Hugging Face 連携: モデル（リポジトリ）の検索、ファイルの一覧、ダウンロード（中断からの再開・SHA256 の照合）。
//!
//! 公開のモデルはトークンなしでダウンロードできる。利用条件への同意が要るモデル（gated）と非公開のモデルにはトークンが要る。
//! トークンの保存は呼び出し側（OS の資格情報ストア）が受け持ち、ここでは受け取るだけ。

use std::{path::Path, time::Duration};

use serde::{Deserialize, Serialize};
use serde_json::Value;
use thiserror::Error;

use crate::download::{self, FetchError};

#[derive(Debug, Error)]
pub enum HfError {
    #[error("Hugging Face に接続できません: {0}")]
    Unreachable(String),
    #[error("Hugging Face の応答を読めませんでした: {0}")]
    BadResponse(String),
    #[error("Hugging Face でモデルが見つかりません（名前が違うか、非公開です）: {0}")]
    NotFound(String),
    #[error(
        "このモデルは Hugging Face で利用条件への同意が必要か、非公開です（{0}）。モデルのページで同意し、設定画面で Hugging Face のトークンを登録してください"
    )]
    Gated(u16),
    #[error("ファイルの書き込みに失敗しました: {0}")]
    Io(#[from] std::io::Error),
    #[error(
        "ダウンロードしたファイルのハッシュが一致しません（破損の可能性があるため削除しました）"
    )]
    HashMismatch,
    #[error("ダウンロードを中止しました")]
    Cancelled,
}

/// 検索結果の1件（リポジトリ）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HfModel {
    /// 例: "cagliostrolab/animagine-xl-4.0"
    pub id: String,
    pub downloads: u64,
    pub likes: u64,
    /// 利用条件への同意が要るか
    pub gated: bool,
    /// 例: "openrail++"。わからなければ None
    pub license: Option<String>,
    /// タグから推測した Kiln のベースモデル名（"SDXL 1.0" など）。わからなければ空
    pub base_model: String,
    pub tags: Vec<String>,
}

/// リポジトリの中のモデルファイル1つ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HfFile {
    /// リポジトリの中の場所（例: "unet/diffusion_pytorch_model.safetensors"）
    pub path: String,
    pub size: u64,
    pub sha256: Option<String>,
}

impl HfFile {
    /// 任意のコードを実行されない形式か（.safetensors）。
    pub fn is_safe(&self) -> bool {
        self.path.to_ascii_lowercase().ends_with(".safetensors")
    }

    /// サブフォルダの中のファイルか（diffusers 形式の部品であることが多く、ComfyUI でそのまま使えないことがある）。
    pub fn in_subfolder(&self) -> bool {
        self.path.contains('/')
    }
}

/// リポジトリの情報とモデルファイルの一覧。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HfRepo {
    pub model: HfModel,
    pub files: Vec<HfFile>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct HfSearchQuery {
    pub query: String,
    /// "Checkpoint" / "LORA" / "VAE" / "Upscaler" など（Civitai と同じ書き方）。空ならすべて
    pub kind: String,
    /// "downloads" / "likes" / "lastModified"。空ならダウンロード数
    pub sort: String,
    /// 前の検索結果が返した続きの場所
    pub cursor: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HfSearchPage {
    pub items: Vec<HfModel>,
    pub next_cursor: Option<String>,
}

/// モデルファイルとして扱う拡張子。
const WEIGHT_EXTS: [&str; 6] = [".safetensors", ".ckpt", ".pt", ".pth", ".bin", ".sft"];

fn is_weight(path: &str) -> bool {
    let lower = path.to_ascii_lowercase();
    WEIGHT_EXTS.iter().any(|e| lower.ends_with(e))
}

/// リポジトリ名として正しいか（"持ち主/名前"、英数字と - _ . のみ）。URL に埋め込むため厳しめに確かめる。
pub fn valid_repo_id(id: &str) -> bool {
    let mut parts = id.split('/');
    let (Some(owner), Some(name), None) = (parts.next(), parts.next(), parts.next()) else {
        return false;
    };
    let ok = |s: &str| {
        !s.is_empty()
            && s != "."
            && s != ".."
            && s.chars()
                .all(|c| c.is_ascii_alphanumeric() || "-_.".contains(c))
    };
    ok(owner) && ok(name)
}

/// 入力された文字列から、リポジトリ名と（あれば）ファイルの場所を取り出す。
/// 受け付ける形: "持ち主/名前"、"https://huggingface.co/持ち主/名前"、その下の ".../blob/main/ファイル" や ".../resolve/main/ファイル"。
pub fn parse_repo_ref(input: &str) -> Option<(String, Option<String>)> {
    let s = input.trim().trim_end_matches('/');
    let rest = s
        .strip_prefix("https://huggingface.co/")
        .or_else(|| s.strip_prefix("http://huggingface.co/"))
        .or_else(|| s.strip_prefix("huggingface.co/"))
        .unwrap_or(s);
    let rest = rest.split(['?', '#']).next().unwrap_or("");
    let mut parts = rest.splitn(3, '/');
    let owner = parts.next()?;
    let name = parts.next()?;
    let id = format!("{owner}/{name}");
    if !valid_repo_id(&id) {
        return None;
    }
    let file = parts.next().and_then(|tail| {
        // "blob/main/a/b.safetensors" や "resolve/main/a/b.safetensors" → "a/b.safetensors"
        let mut t = tail.splitn(3, '/');
        match (t.next(), t.next(), t.next()) {
            (Some("blob" | "resolve"), Some(_rev), Some(path)) if !path.is_empty() => {
                Some(path.to_string())
            }
            _ => None,
        }
    });
    Some((id, file))
}

/// タグとリポジトリ名から、Kiln のベースモデル名（Civitai と同じ書き方）を推測する。わからなければ空。
pub fn guess_base(id: &str, tags: &[String]) -> String {
    let name = id.to_ascii_lowercase();
    let has = |t: &str| tags.iter().any(|x| x.eq_ignore_ascii_case(t));
    let base_of = |needle: &str| {
        tags.iter()
            .any(|x| x.starts_with("base_model:") && x.to_ascii_lowercase().contains(needle))
    };
    if name.contains("illustrious") || base_of("illustrious") {
        "Illustrious".into()
    } else if name.contains("pony") || base_of("pony") {
        "Pony".into()
    } else if has("flux") || name.contains("flux") || base_of("flux") {
        "Flux.1 D".into()
    } else if has("stable-diffusion-xl") || name.contains("sdxl") || base_of("stable-diffusion-xl")
    {
        "SDXL 1.0".into()
    } else if has("stable-diffusion") || base_of("stable-diffusion-v1-5") {
        "SD 1.5".into()
    } else {
        String::new()
    }
}

fn str_of(v: &Value, key: &str) -> String {
    v.get(key).and_then(Value::as_str).unwrap_or("").to_string()
}

fn tags_of(v: &Value) -> Vec<String> {
    v.get("tags")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|t| t.as_str().map(String::from))
                .collect()
        })
        .unwrap_or_default()
}

/// 検索結果やモデル情報の1件を読む。
pub fn parse_model(v: &Value) -> Option<HfModel> {
    let id = str_of(v, "id");
    if id.is_empty() {
        return None;
    }
    let tags = tags_of(v);
    let license = v
        .get("cardData")
        .and_then(|c| c.get("license"))
        .and_then(Value::as_str)
        .map(String::from)
        .or_else(|| {
            tags.iter()
                .find_map(|t| t.strip_prefix("license:").map(String::from))
        });
    // gated は false か "auto" / "manual"
    let gated = match v.get("gated") {
        Some(Value::Bool(b)) => *b,
        Some(Value::String(s)) => !s.is_empty(),
        _ => false,
    };
    Some(HfModel {
        base_model: guess_base(&id, &tags),
        downloads: v.get("downloads").and_then(Value::as_u64).unwrap_or(0),
        likes: v.get("likes").and_then(Value::as_u64).unwrap_or(0),
        gated,
        license,
        tags,
        id,
    })
}

/// モデル情報（`?blobs=true` 付き）から、リポジトリとモデルファイルの一覧を読む。
/// 直下のファイルを先に、その中では大きい順に並べる。
pub fn parse_repo(v: &Value) -> Result<HfRepo, HfError> {
    let model =
        parse_model(v).ok_or_else(|| HfError::BadResponse("モデルの名前がありません".into()))?;
    let mut files: Vec<HfFile> = v
        .get("siblings")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|f| {
                    let path = str_of(f, "rfilename");
                    if !is_weight(&path) {
                        return None;
                    }
                    let lfs = f.get("lfs");
                    Some(HfFile {
                        size: f
                            .get("size")
                            .and_then(Value::as_u64)
                            .or_else(|| lfs.and_then(|l| l.get("size")).and_then(Value::as_u64))
                            .unwrap_or(0),
                        sha256: lfs
                            .and_then(|l| l.get("sha256"))
                            .and_then(Value::as_str)
                            .map(String::from),
                        path,
                    })
                })
                .collect()
        })
        .unwrap_or_default();
    files.sort_by(|a, b| {
        a.in_subfolder()
            .cmp(&b.in_subfolder())
            .then(b.size.cmp(&a.size))
    });
    Ok(HfRepo { model, files })
}

/// `Link: <...>; rel="next"` から続きの URL を取り出す。
fn next_link(header: Option<&str>) -> Option<String> {
    header?.split(',').find_map(|part| {
        let (url, rel) = part.split_once(';')?;
        rel.contains("rel=\"next\"").then(|| {
            url.trim()
                .trim_start_matches('<')
                .trim_end_matches('>')
                .to_string()
        })
    })
}

#[derive(Debug, Clone)]
pub struct HfClient {
    base: String,
    token: Option<String>,
    http: reqwest::Client,
}

impl HfClient {
    /// `base` は通常 `https://huggingface.co`（テストでは偽サーバー）。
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

    fn get(&self, url: &str) -> reqwest::RequestBuilder {
        let req = self.http.get(url).timeout(Duration::from_secs(30));
        match &self.token {
            Some(t) => req.bearer_auth(t),
            None => req,
        }
    }

    pub async fn search(&self, q: &HfSearchQuery) -> Result<HfSearchPage, HfError> {
        let url = match &q.cursor {
            // 続きは、前の応答が示した URL をそのまま使う（ほかの場所へは行かない）
            Some(c) if c.starts_with(&format!("{}/api/models?", self.base)) => c.clone(),
            Some(_) => return Err(HfError::BadResponse("続きの場所が正しくありません".into())),
            None => {
                let mut u = reqwest::Url::parse(&format!("{}/api/models", self.base))
                    .map_err(|e| HfError::BadResponse(e.to_string()))?;
                {
                    let mut p = u.query_pairs_mut();
                    p.append_pair("limit", "20");
                    p.append_pair(
                        "sort",
                        if q.sort.is_empty() {
                            "downloads"
                        } else {
                            &q.sort
                        },
                    );
                    p.append_pair("direction", "-1");
                    if !q.query.trim().is_empty() {
                        p.append_pair("search", q.query.trim());
                    }
                    match q.kind.to_ascii_lowercase().as_str() {
                        "checkpoint" => {
                            p.append_pair("pipeline_tag", "text-to-image");
                        }
                        "lora" => {
                            p.append_pair("filter", "lora");
                        }
                        _ => {}
                    }
                }
                u.to_string()
            }
        };
        let res = self
            .get(&url)
            .send()
            .await
            .map_err(|e| HfError::Unreachable(e.to_string()))?;
        if !res.status().is_success() {
            return Err(HfError::BadResponse(format!(
                "{} を返しました",
                res.status()
            )));
        }
        let next_cursor = next_link(
            res.headers()
                .get(reqwest::header::LINK)
                .and_then(|h| h.to_str().ok()),
        );
        let body: Value = res
            .json()
            .await
            .map_err(|e| HfError::BadResponse(e.to_string()))?;
        let items = body
            .as_array()
            .ok_or_else(|| HfError::BadResponse("一覧ではありません".into()))?
            .iter()
            .filter_map(parse_model)
            .collect();
        Ok(HfSearchPage { items, next_cursor })
    }

    /// リポジトリの情報とモデルファイルの一覧。
    pub async fn repo(&self, id: &str) -> Result<HfRepo, HfError> {
        if !valid_repo_id(id) {
            return Err(HfError::NotFound(id.to_string()));
        }
        let res = self
            .get(&format!("{}/api/models/{id}?blobs=true", self.base))
            .send()
            .await
            .map_err(|e| HfError::Unreachable(e.to_string()))?;
        match res.status().as_u16() {
            401 | 404 => return Err(HfError::NotFound(id.to_string())),
            s if !(200..300).contains(&s) => {
                return Err(HfError::BadResponse(format!("{s} を返しました")));
            }
            _ => {}
        }
        let body: Value = res
            .json()
            .await
            .map_err(|e| HfError::BadResponse(e.to_string()))?;
        parse_repo(&body)
    }

    /// ファイルをダウンロードする URL（場所の各部分はエンコードする）。
    pub fn file_url(&self, repo: &str, path: &str) -> Result<String, HfError> {
        if !valid_repo_id(repo) || path.split('/').any(|s| s.is_empty() || s == "..") {
            return Err(HfError::NotFound(format!("{repo}/{path}")));
        }
        let mut u = reqwest::Url::parse(&format!("{}/{repo}/resolve/main/", self.base))
            .map_err(|e| HfError::BadResponse(e.to_string()))?;
        u.path_segments_mut()
            .map_err(|_| HfError::BadResponse("URL を組み立てられません".into()))?
            .pop_if_empty()
            .extend(path.split('/'));
        Ok(u.to_string())
    }

    /// リポジトリのファイルを `dest` にダウンロードする。戻り値はファイルの SHA256。
    pub async fn download(
        &self,
        repo: &str,
        path: &str,
        dest: &Path,
        expected_sha256: Option<&str>,
        progress: impl FnMut(u64, Option<u64>),
        cancelled: impl Fn() -> bool,
    ) -> Result<String, HfError> {
        let url = self.file_url(repo, path)?;
        download::fetch_to_file(
            &self.http,
            &url,
            self.token.as_deref(),
            dest,
            expected_sha256,
            progress,
            cancelled,
        )
        .await
        .map_err(|e| match e {
            FetchError::Unreachable(m) => HfError::Unreachable(m),
            FetchError::Status(s @ (401 | 403)) => HfError::Gated(s),
            FetchError::Status(404) => HfError::NotFound(format!("{repo}/{path}")),
            FetchError::Status(s) => HfError::BadResponse(format!("{s} を返しました")),
            FetchError::Io(e) => HfError::Io(e),
            FetchError::HashMismatch => HfError::HashMismatch,
            FetchError::Cancelled => HfError::Cancelled,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn reads_repo_references() {
        assert_eq!(
            parse_repo_ref("cagliostrolab/animagine-xl-4.0"),
            Some(("cagliostrolab/animagine-xl-4.0".into(), None))
        );
        assert_eq!(
            parse_repo_ref("https://huggingface.co/cagliostrolab/animagine-xl-4.0/"),
            Some(("cagliostrolab/animagine-xl-4.0".into(), None))
        );
        assert_eq!(
            parse_repo_ref(
                "https://huggingface.co/a/b/blob/main/sub/model.safetensors?download=true"
            ),
            Some(("a/b".into(), Some("sub/model.safetensors".into())))
        );
        assert_eq!(
            parse_repo_ref("huggingface.co/a/b/resolve/main/m.safetensors"),
            Some(("a/b".into(), Some("m.safetensors".into())))
        );
        // ふつうの検索語や、おかしな名前はリポジトリとみなさない
        assert_eq!(parse_repo_ref("animagine"), None);
        assert_eq!(parse_repo_ref("anime girl/x y"), None);
        assert_eq!(parse_repo_ref("../etc"), None);
        assert!(!valid_repo_id("a/b/c"));
        assert!(!valid_repo_id("a/.."));
    }

    #[test]
    fn guesses_the_base_model() {
        let t = |v: &[&str]| v.iter().map(|s| s.to_string()).collect::<Vec<_>>();
        assert_eq!(
            guess_base(
                "cagliostrolab/animagine-xl-4.0",
                &t(&["stable-diffusion-xl"])
            ),
            "SDXL 1.0"
        );
        assert_eq!(
            guess_base(
                "OnomaAIResearch/Illustrious-xl-early-release-v0",
                &t(&["stable-diffusion-xl"])
            ),
            "Illustrious"
        );
        assert_eq!(
            guess_base("black-forest-labs/FLUX.1-dev", &t(&["flux"])),
            "Flux.1 D"
        );
        assert_eq!(guess_base("x/y", &t(&["stable-diffusion"])), "SD 1.5");
        assert_eq!(guess_base("x/upscaler", &t(&[])), "");
    }

    #[test]
    fn reads_model_info_and_lists_weight_files() {
        let v = json!({
            "id": "cagliostrolab/animagine-xl-4.0", "downloads": 10, "likes": 2, "gated": "auto",
            "tags": ["stable-diffusion-xl", "license:openrail++"],
            "siblings": [
                {"rfilename": "README.md", "size": 10},
                {"rfilename": "unet/diffusion_pytorch_model.safetensors", "size": 9000,
                 "lfs": {"sha256": "aa", "size": 9000}},
                {"rfilename": "animagine-xl-4.0.safetensors", "size": 6000, "lfs": {"sha256": "bb"}},
                {"rfilename": "animagine-xl-4.0-opt.safetensors", "size": 7000, "lfs": {"sha256": "cc"}},
                {"rfilename": "old.ckpt", "size": 5000}
            ]
        });
        let r = parse_repo(&v).unwrap();
        assert_eq!(r.model.license.as_deref(), Some("openrail++"));
        assert!(r.model.gated);
        assert_eq!(r.model.base_model, "SDXL 1.0");
        let paths: Vec<&str> = r.files.iter().map(|f| f.path.as_str()).collect();
        // 直下を先に、その中では大きい順。README は入らない
        assert_eq!(
            paths,
            [
                "animagine-xl-4.0-opt.safetensors",
                "animagine-xl-4.0.safetensors",
                "old.ckpt",
                "unet/diffusion_pytorch_model.safetensors"
            ]
        );
        assert_eq!(r.files[0].sha256.as_deref(), Some("cc"));
        assert!(!r.files[2].is_safe());
        assert!(r.files[3].in_subfolder());
    }

    #[test]
    fn reads_the_next_page_link() {
        assert_eq!(
            next_link(Some(
                "<https://huggingface.co/api/models?cursor=abc>; rel=\"next\""
            )),
            Some("https://huggingface.co/api/models?cursor=abc".into())
        );
        assert_eq!(next_link(None), None);
    }

    #[test]
    fn builds_encoded_file_urls() {
        let c = HfClient::new("https://huggingface.co", None);
        assert_eq!(
            c.file_url("a/b", "sub dir/m #1.safetensors").unwrap(),
            "https://huggingface.co/a/b/resolve/main/sub%20dir/m%20%231.safetensors"
        );
        assert!(c.file_url("a/b", "../x").is_err());
        assert!(c.file_url("a/b/c", "x").is_err());
    }
}
