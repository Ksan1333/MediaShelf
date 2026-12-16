//! Civitai のページ（モデル・画像・投稿）から、焼くのに要るものを読み込む。サイトの画面の右の欄が使う。
//!
//! - 画像では、生成情報と、使ったモデル・LoRA の Civitai の情報を取り、手持ちにあるかを調べる
//! - 投稿では、投稿の画像をすべて（生成情報のないものも）取る

use std::collections::HashMap;

use kiln_core::{
    autoset::base_from_civitai,
    civitai::{CivitaiClient, CivitaiModel, CivitaiVersion},
    civitai_page::{self, CivitaiPage, ImageGen},
    models::LocalModel,
    prompt::BaseModel,
};
use serde::Serialize;
use tauri::AppHandle;

use crate::materials;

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
    /// 退避先（OFF）にあれば、そのファイルの場所（ON に戻すのに使う）
    pub archived: Option<String>,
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
        /// 版の id（文字列）→ 退避先（OFF）にあるファイルの場所
        archived: HashMap<String, String>,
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
    #[serde(rename_all = "camelCase")]
    Post {
        url: String,
        post_id: u64,
        images: Vec<ImageGen>,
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
    find_local_model(locals, kind, v).map(|m| m.name.clone())
}

fn find_local_model<'a>(locals: &'a [LocalModel], kind: &str, v: &CivitaiVersion) -> Option<&'a LocalModel> {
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
}

/// 手持ちのモデル: ComfyUI の models にあるもの（ON）と、退避先にあるもの（OFF）。
#[derive(Debug, Clone, Default)]
pub struct Locals {
    pub on: Vec<LocalModel>,
    pub off: Vec<LocalModel>,
}

impl Locals {
    /// 版が手持ちにあるか: "on"（ComfyUI にある）/ "off"（退避中）
    pub fn state_of(&self, kind: &str, v: &CivitaiVersion) -> Option<&'static str> {
        if find_local_model(&self.on, kind, v).is_some() {
            Some("on")
        } else if find_local_model(&self.off, kind, v).is_some() {
            Some("off")
        } else {
            None
        }
    }
}

fn scan_locals(app: &AppHandle) -> Locals {
    Locals {
        on: materials::local_models(app).unwrap_or_default(),
        off: crate::archive::archived_models(app).unwrap_or_default(),
    }
}

fn client(app: &AppHandle) -> CivitaiClient {
    CivitaiClient::new(materials::settings(app).civitai_base, materials::token())
}

pub async fn locals(app: &AppHandle) -> Locals {
    let app = app.clone();
    tauri::async_runtime::spawn_blocking(move || scan_locals(&app))
        .await
        .unwrap_or_default()
}

/// ページの URL から取り込む。
pub async fn import(app: &AppHandle, url: String) -> Result<ImportResult, String> {
    let page = civitai_page::parse_page_url(&url)
        .ok_or("Civitai のモデル・画像・投稿のページの URL を入れてください（https://civitai.red/models/… など）")?;
    let client = client(app);
    match page {
        CivitaiPage::Model {
            model_id,
            version_id,
        } => {
            let model = client.model(model_id).await.map_err(|e| e.to_string())?;
            let locals = locals(app).await;
            model_result(&locals, url, model, version_id)
        }
        CivitaiPage::Image { image_id } => {
            let image = client
                .image(image_id)
                .await
                .map_err(|e| e.to_string())?
                .ok_or("この画像が見つかりませんでした（消されたか、非公開の可能性があります）")?;
            if !image.has_prompt() && image.resources.is_empty() {
                return Err("この画像には生成情報（プロンプトなど）が付いていません。作者が公開していない画像は取り込めません。画像だけなら「保存」で作例に残せます".into());
            }
            let locals = locals(app).await;
            Ok(image_result(&client, &locals, url, image).await)
        }
        CivitaiPage::Post { post_id } => {
            let images = client.post_images(post_id).await.map_err(|e| e.to_string())?;
            Ok(ImportResult::Post {
                url,
                post_id,
                images,
            })
        }
    }
}

/// 版の id から、そのモデルを読み込む（サイトのダウンロードのリンクを Kiln の配置に回すとき）。
pub async fn import_version(app: &AppHandle, version_id: u64) -> Result<ImportResult, String> {
    let client = client(app);
    let (_, model_id) = client.version(version_id).await.map_err(|e| e.to_string())?;
    let model = client.model(model_id).await.map_err(|e| e.to_string())?;
    let base = materials::settings(app).civitai_base;
    let url = format!("{}/models/{model_id}?modelVersionId={version_id}", base.trim_end_matches('/'));
    let locals = locals(app).await;
    model_result(&locals, url, model, Some(version_id))
}

fn model_result(
    locals: &Locals,
    url: String,
    model: CivitaiModel,
    version_id: Option<u64>,
) -> Result<ImportResult, String> {
    let version_id = version_id
        .filter(|v| model.versions.iter().any(|x| x.id == *v))
        .or_else(|| model.versions.first().map(|v| v.id))
        .ok_or("このモデルには版がありません")?;
    let kind = civitai_page::normalize_kind(&model.kind);
    let installed = model
        .versions
        .iter()
        .filter_map(|v| find_local(&locals.on, &kind, v).map(|n| (v.id.to_string(), n)))
        .collect();
    let archived = model
        .versions
        .iter()
        .filter_map(|v| find_local_model(&locals.off, &kind, v).map(|m| (v.id.to_string(), m.path.clone())))
        .collect();
    Ok(ImportResult::Model {
        url,
        model,
        version_id,
        installed,
        archived,
    })
}

/// 画像の生成情報から、使ったモデル・LoRA を調べて取り込みの結果にする。Civitai につながらなくても、分かったところまで返す。
async fn image_result(
    client: &CivitaiClient,
    locals: &Locals,
    url: String,
    image: ImageGen,
) -> ImportResult {
    let mut models: HashMap<u64, CivitaiModel> = HashMap::new();
    let mut resources = Vec::new();
    for r in &image.resources {
        resources.push(resolve(client, locals, &mut models, r).await);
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
        .on
        .iter()
        .filter(|m| m.kind == "TextualInversion")
        .map(|m| {
            let f = m.path.rsplit(['/', '\\']).next().unwrap_or(&m.path);
            f.rsplit_once('.').map(|(a, _)| a).unwrap_or(f).to_string()
        })
        .collect();
    let prompt = civitai_page::comfy_embeddings(&image.prompt, &embeddings);
    let negative = civitai_page::comfy_embeddings(&image.negative, &embeddings);
    ImportResult::Image {
        url,
        image,
        resources,
        base_model,
        prompt,
        negative,
    }
}

/// 保存した作例の生成情報から、取り込みの結果を作る（焼成の画面に反映するとき）。
pub async fn from_saved(app: &AppHandle, url: String, image: ImageGen) -> ImportResult {
    let locals = locals(app).await;
    image_result(&client(app), &locals, url, image).await
}

/// 投稿の画像をすべて取る。
pub async fn post_images(app: &AppHandle, post_id: u64) -> Result<Vec<ImageGen>, String> {
    client(app)
        .post_images(post_id)
        .await
        .map_err(|e| e.to_string())
}

async fn resolve(
    client: &CivitaiClient,
    locals: &Locals,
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
        archived: None,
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
            fill_by_name(&mut out, locals, r);
            return out;
        }
        Err(e) => {
            out.note = Some(e);
            fill_by_name(&mut out, locals, r);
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
                fill_by_name(&mut out, locals, r);
                return out;
            }
        }
    }
    let model = cache[&mid].clone();
    let kind = civitai_page::normalize_kind(&model.kind);
    if let Some(v) = model.versions.iter().find(|v| v.id == vid) {
        out.local = find_local(&locals.on, &kind, v);
        out.archived = find_local_model(&locals.off, &kind, v).map(|m| m.path.clone());
    } else {
        out.note = Some("この版は Civitai で公開されていません".into());
    }
    if out.local.is_none() && out.archived.is_none() {
        fill_by_name(&mut out, locals, r);
    }
    out.kind = kind;
    out.name = model.name.clone();
    out.version_id = Some(vid);
    out.model = Some(model);
    out
}

/// Civitai で分からなかったとき、画像に書かれていた名前とファイル名が同じ手持ちを探す。
fn local_by_name<'a>(locals: &'a [LocalModel], r: &civitai_page::GenResource) -> Option<&'a LocalModel> {
    if r.name.is_empty() {
        return None;
    }
    let want = r.name.to_ascii_lowercase();
    locals
        .iter()
        .filter(|m| m.kind == r.kind)
        .find(|m| stem(&m.path) == want)
}

fn fill_by_name(out: &mut ResolvedResource, locals: &Locals, r: &civitai_page::GenResource) {
    out.local = local_by_name(&locals.on, r).map(|m| m.name.clone());
    if out.local.is_none() {
        out.archived = local_by_name(&locals.off, r).map(|m| m.path.clone());
    }
}

/// 版の作例のうち、生成情報があるもの。
pub async fn examples(
    app: &AppHandle,
    version_id: u64,
    nsfw: bool,
) -> Result<Vec<ImageGen>, String> {
    client(app)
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
            archived: false,
            genre: None,
            file_triggers: vec![],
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
            previews: Vec::new(),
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

}
