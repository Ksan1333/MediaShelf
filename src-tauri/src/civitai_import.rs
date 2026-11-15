//! Civitai のサイトを Kiln のウィンドウで開き、見ているページ（モデル・画像）から焼くのに要るものを取り込む。
//!
//! - Civitai のウィンドウは表示用データ（`.ksanhub\Kiln\webview`）を本体と分け合うので、ログインは次回も残る
//! - Civitai のウィンドウには Kiln のコマンドを呼ぶ権限を渡さない（capabilities は main だけ）。
//!   右下に「Kiln に取り込む」を置き、押すと決まった偽の URL へ移ろうとするので、それを止めて本体に知らせる
//! - 取り込みでは、画像の生成情報と、使ったモデル・LoRA の Civitai の情報を取り、手持ちにあるかを調べる

use std::{collections::HashMap, path::PathBuf};

use kiln_core::{
    autoset::base_from_civitai,
    civitai::{CivitaiClient, CivitaiModel, CivitaiVersion},
    civitai_page::{self, CivitaiPage, ImageGen},
    models::LocalModel,
    prompt::BaseModel,
};
use serde::Serialize;
use tauri::{AppHandle, Emitter, Manager, Url, WebviewUrl, WebviewWindowBuilder};

use crate::materials;

/// 表示用データ（WebView2）の場所。Civitai のウィンドウも同じ場所を使う。
pub struct WebviewDir(pub PathBuf);

const LABEL: &str = "civitai";
/// 「Kiln に取り込む」を押したときに移ろうとする先（実際には移らない）。
const IMPORT_HOST: &str = "kiln-import.invalid";

/// Civitai のページに足す「Kiln に取り込む」。モデルと画像のページでだけ出す（ページ内の移動にもついていく）。
const SCRIPT: &str = r#"(() => {
  if (window.top !== window) return;
  let btn = null;
  const want = () => /^\/(models|images)\/\d+/.test(location.pathname);
  const tick = () => {
    if (!document.body) return;
    if (!btn) {
      btn = document.createElement("button");
      btn.type = "button";
      btn.textContent = "Kiln に取り込む";
      btn.title = "このページのモデル・プロンプト・設定を Kiln に取り込みます";
      btn.style.cssText = "position:fixed;right:20px;bottom:20px;z-index:2147483647;padding:12px 18px;border:2px solid #1c1917;border-radius:999px;background:#F08A4B;color:#1c1917;font:700 15px/1.2 'Yu Gothic UI','Meiryo',sans-serif;cursor:pointer";
      btn.addEventListener("click", () => {
        location.href = "https://kiln-import.invalid/?u=" + encodeURIComponent(location.href);
      });
    }
    if (!btn.isConnected) document.body.appendChild(btn);
    btn.style.display = want() ? "block" : "none";
  };
  setInterval(tick, 700);
  document.addEventListener("DOMContentLoaded", tick);
})();"#;

/// Civitai のウィンドウで開いてよい URL か（Civitai のサイトだけ）。
fn civitai_url(raw: &str) -> Option<Url> {
    let u = Url::parse(raw.trim()).ok()?;
    (u.scheme() == "https" && civitai_page::is_civitai_host(u.host_str()?)).then_some(u)
}

/// Civitai のウィンドウを開く（開いていれば前に出す）。`url` を渡すとそのページへ移る。
pub fn open(app: &AppHandle, url: Option<String>) -> Result<(), String> {
    let target = url
        .as_deref()
        .map(|u| civitai_url(u).ok_or("Civitai のページの URL ではありません"))
        .transpose()?;
    if let Some(w) = app.get_webview_window(LABEL) {
        if let Some(t) = target {
            w.navigate(t).map_err(|e| e.to_string())?;
        }
        let _ = w.unminimize();
        let _ = w.show();
        let _ = w.set_focus();
        return Ok(());
    }
    let start = match target {
        Some(t) => t,
        None => civitai_url(&materials::settings(app).civitai_base)
            .unwrap_or_else(|| Url::parse("https://civitai.com").expect("固定の URL")),
    };
    let dir = app.state::<WebviewDir>().0.clone();
    let handle = app.clone();
    WebviewWindowBuilder::new(app, LABEL, WebviewUrl::External(start))
        .title("Civitai — Kiln")
        .inner_size(1200.0, 860.0)
        .min_inner_size(640.0, 480.0)
        .data_directory(dir)
        .initialization_script(SCRIPT)
        .on_navigation(move |u| {
            if u.host_str() != Some(IMPORT_HOST) {
                return true;
            }
            let page = u
                .query_pairs()
                .find(|(k, _)| k == "u")
                .map(|(_, v)| v.into_owned())
                .filter(|p| civitai_page::parse_page_url(p).is_some());
            if let Some(page) = page {
                let _ = handle.emit_to("main", "civitai-import", page);
                if let Some(main) = handle.get_webview_window("main") {
                    let _ = main.unminimize();
                    let _ = main.set_focus();
                }
            }
            false
        })
        .build()
        .map_err(|e| format!("Civitai のウィンドウを開けませんでした: {e}"))?;
    Ok(())
}

/// Civitai のウィンドウで今見ているページの URL（開いていなければ None）。
pub fn browser_url(app: &AppHandle) -> Option<String> {
    app.get_webview_window(LABEL)
        .and_then(|w| w.url().ok())
        .map(|u| u.to_string())
}

/// 画像に使われていたもの 1 つの、Civitai での情報と手持ちの状態。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ResolvedResource {
    pub kind: String,
    /// 画像に書かれていた名前（Civitai で見つかれば、そのモデルの名前）
    pub name: String,
    pub weight: f32,
    /// Civitai で見つかったモデル（ダウンロードに使う）
    pub model: Option<CivitaiModel>,
    pub version_id: Option<u64>,
    /// 手持ちにあれば、ComfyUI で指定するときの名前
    pub local: Option<String>,
    /// Civitai で見つからなかったなどの説明
    pub note: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum ImportResult {
    #[serde(rename_all = "camelCase")]
    Model {
        url: String,
        model: CivitaiModel,
        version_id: u64,
        /// 版の id（文字列）→ 手持ちの名前
        installed: HashMap<String, String>,
    },
    #[serde(rename_all = "camelCase")]
    Image {
        url: String,
        image: ImageGen,
        resources: Vec<ResolvedResource>,
        base_model: Option<BaseModel>,
        /// 手持ちの Embedding を ComfyUI の書き方（embedding:名前）に直したプロンプト
        prompt: String,
        negative: String,
    },
}

fn file_name(path: &str) -> String {
    path.rsplit(['/', '\\'])
        .next()
        .unwrap_or(path)
        .to_ascii_lowercase()
}

fn stem(name: &str) -> String {
    let f = file_name(name);
    match f.rfind('.') {
        Some(i) => f[..i].to_string(),
        None => f,
    }
}

/// 版が手持ちにあれば、その名前。付随情報の版・SHA256、なければファイル名で調べる。
fn find_local(locals: &[LocalModel], kind: &str, v: &CivitaiVersion) -> Option<String> {
    let main = v.main_file();
    let sha = main.and_then(|f| f.sha256.clone());
    let fname = main.map(|f| f.name.to_ascii_lowercase());
    locals
        .iter()
        .filter(|m| m.kind == kind)
        .find(|m| {
            m.sidecar.as_ref().is_some_and(|s| {
                s.version_id == v.id
                    || (sha.is_some() && Some(s.sha256.to_ascii_lowercase()) == sha)
            }) || fname.as_deref() == Some(file_name(&m.path).as_str())
        })
        .map(|m| m.name.clone())
}

fn scan_locals(app: &AppHandle) -> Vec<LocalModel> {
    materials::local_models(app).unwrap_or_default()
}

/// ページの URL から取り込む。
pub async fn import(app: &AppHandle, url: String) -> Result<ImportResult, String> {
    let page = civitai_page::parse_page_url(&url)
        .ok_or("Civitai のモデルか画像のページの URL を入れてください（https://civitai.com/models/… または /images/…）")?;
    let s = materials::settings(app);
    let client = CivitaiClient::new(s.civitai_base, materials::token());
    let locals = {
        let app = app.clone();
        tauri::async_runtime::spawn_blocking(move || scan_locals(&app))
            .await
            .unwrap_or_default()
    };
    match page {
        CivitaiPage::Model {
            model_id,
            version_id,
        } => {
            let model = client.model(model_id).await.map_err(|e| e.to_string())?;
            let version_id = version_id
                .filter(|v| model.versions.iter().any(|x| x.id == *v))
                .or_else(|| model.versions.first().map(|v| v.id))
                .ok_or("このモデルには版がありません")?;
            let kind = civitai_page::normalize_kind(&model.kind);
            let installed = model
                .versions
                .iter()
                .filter_map(|v| find_local(&locals, &kind, v).map(|n| (v.id.to_string(), n)))
                .collect();
            Ok(ImportResult::Model {
                url,
                model,
                version_id,
                installed,
            })
        }
        CivitaiPage::Image { image_id } => {
            let image = client
                .image(image_id)
                .await
                .map_err(|e| e.to_string())?
                .ok_or("この画像が見つかりませんでした（消されたか、非公開の可能性があります）")?;
            if !image.has_prompt() && image.resources.is_empty() {
                return Err("この画像には生成情報（プロンプトなど）が付いていません。作者が公開していない画像は取り込めません".into());
            }
            let mut models: HashMap<u64, CivitaiModel> = HashMap::new();
            let mut resources = Vec::new();
            for r in &image.resources {
                resources.push(resolve(&client, &locals, &mut models, r).await);
            }
            let base_model = base_from_civitai(&image.base_model).or_else(|| {
                resources
                    .iter()
                    .filter(|r| r.kind == "Checkpoint")
                    .find_map(|r| {
                        let v = r
                            .model
                            .as_ref()?
                            .versions
                            .iter()
                            .find(|v| Some(v.id) == r.version_id)?;
                        base_from_civitai(&v.base_model)
                    })
            });
            let embeddings: Vec<String> = locals
                .iter()
                .filter(|m| m.kind == "TextualInversion")
                .map(|m| {
                    let f = m.path.rsplit(['/', '\\']).next().unwrap_or(&m.path);
                    f.rsplit_once('.').map(|(a, _)| a).unwrap_or(f).to_string()
                })
                .collect();
            let prompt = civitai_page::comfy_embeddings(&image.prompt, &embeddings);
            let negative = civitai_page::comfy_embeddings(&image.negative, &embeddings);
            Ok(ImportResult::Image {
                url,
                image,
                resources,
                base_model,
                prompt,
                negative,
            })
        }
    }
}

async fn resolve(
    client: &CivitaiClient,
    locals: &[LocalModel],
    cache: &mut HashMap<u64, CivitaiModel>,
    r: &civitai_page::GenResource,
) -> ResolvedResource {
    let mut out = ResolvedResource {
        kind: r.kind.clone(),
        name: r.name.clone(),
        weight: r.weight,
        model: None,
        version_id: None,
        local: None,
        note: None,
    };
    // 版の id を知る（画像に書かれていなければハッシュで探す）
    let found: Result<Option<(u64, u64)>, String> = match (r.version_id, &r.hash) {
        (Some(vid), _) => client
            .version(vid)
            .await
            .map(|(v, mid)| Some((v.id, mid)))
            .map_err(|e| e.to_string()),
        (None, Some(hash)) => client
            .by_hash(hash)
            .await
            .map(|o| o.map(|(v, mid, _, _)| (v.id, mid)))
            .map_err(|e| e.to_string()),
        (None, None) => Ok(None),
    };
    let (vid, mid) = match found {
        Ok(Some(x)) => x,
        Ok(None) => {
            out.note = Some("Civitai で見つかりませんでした".into());
            out.local = local_by_name(locals, r);
            return out;
        }
        Err(e) => {
            out.note = Some(e);
            out.local = local_by_name(locals, r);
            return out;
        }
    };
    if !cache.contains_key(&mid) {
        match client.model(mid).await {
            Ok(m) => {
                cache.insert(mid, m);
            }
            Err(e) => {
                out.note = Some(e.to_string());
                out.local = local_by_name(locals, r);
                return out;
            }
        }
    }
    let model = cache[&mid].clone();
    let kind = civitai_page::normalize_kind(&model.kind);
    if let Some(v) = model.versions.iter().find(|v| v.id == vid) {
        out.local = find_local(locals, &kind, v);
    } else {
        out.note = Some("この版は Civitai で公開されていません".into());
    }
    if out.local.is_none() {
        out.local = local_by_name(locals, r);
    }
    out.kind = kind;
    out.name = model.name.clone();
    out.version_id = Some(vid);
    out.model = Some(model);
    out
}

/// Civitai で分からなかったとき、画像に書かれていた名前とファイル名が同じ手持ちを探す。
fn local_by_name(locals: &[LocalModel], r: &civitai_page::GenResource) -> Option<String> {
    if r.name.is_empty() {
        return None;
    }
    let want = r.name.to_ascii_lowercase();
    locals
        .iter()
        .filter(|m| m.kind == r.kind)
        .find(|m| stem(&m.path) == want)
        .map(|m| m.name.clone())
}

/// 版の作例のうち、生成情報があるもの。
pub async fn examples(
    app: &AppHandle,
    version_id: u64,
    nsfw: bool,
) -> Result<Vec<ImageGen>, String> {
    let s = materials::settings(app);
    CivitaiClient::new(s.civitai_base, materials::token())
        .version_examples(version_id, nsfw, 12)
        .await
        .map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use kiln_core::civitai::CivitaiFile;

    fn local(kind: &str, name: &str, path: &str) -> LocalModel {
        LocalModel {
            kind: kind.into(),
            name: name.into(),
            path: path.into(),
            size: 1,
            sidecar: None,
        }
    }

    fn version(id: u64, file: &str) -> CivitaiVersion {
        CivitaiVersion {
            id,
            name: "v1".into(),
            base_model: "Illustrious".into(),
            trained_words: vec![],
            files: vec![CivitaiFile {
                id: 1,
                name: file.into(),
                size_kb: 1.0,
                format: "SafeTensor".into(),
                sha256: Some("ab".into()),
                download_url: String::new(),
                primary: true,
            }],
            preview_url: None,
        }
    }

    #[test]
    fn finds_a_local_model_by_file_name() {
        let locals = vec![
            local(
                "LORA",
                "Illustrious/StyleA.safetensors",
                r"C:\c\models\loras\Illustrious\StyleA.safetensors",
            ),
            local(
                "Checkpoint",
                "StyleA.safetensors",
                r"C:\c\models\checkpoints\StyleA.safetensors",
            ),
        ];
        assert_eq!(
            find_local(&locals, "LORA", &version(5, "stylea.safetensors")).as_deref(),
            Some("Illustrious/StyleA.safetensors")
        );
        assert_eq!(
            find_local(&locals, "LORA", &version(5, "other.safetensors")),
            None
        );
    }

    #[test]
    fn accepts_only_civitai_pages_for_the_window() {
        assert!(civitai_url("https://civitai.com/models/1").is_some());
        assert!(civitai_url("http://civitai.com/models/1").is_none());
        assert!(civitai_url("https://evil.example/civitai.com").is_none());
    }
}
