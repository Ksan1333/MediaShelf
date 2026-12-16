//! 焼成の画面の「別に読み込むもの」: 拡散モデルだけ（UNET 型）のモデル（Anima など）に、テキストエンコーダー・VAE を合わせる。
//!
//! 選んだモデルのファイルの見出しを見て（`kiln_core::parts`）、テキストエンコーダー・VAE が入っていなければ、ComfyUI に置かれている
//! テキストエンコーダー（CLIPLoader）・VAE（VAELoader）の一覧と、勧めるもの、手持ちになくて Hugging Face から入れられるものを返す。

use kiln_core::{
    comfy::ComfyClient,
    models,
    parts::{self, PartFile},
};
use serde::Serialize;
use crate::host::AppHandle;

use crate::AppState;

/// 画面に渡す、選んだモデルに別に読み込むものの情報。
#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ModelPartsInfo {
    /// モデルのファイルの中を見られたか（この PC にない・safetensors でなければ false。そのときは何も足さない）
    pub inspected: bool,
    pub needs_text_encoder: bool,
    pub needs_vae: bool,
    /// 分かったモデルの種類（"Anima"）
    pub family: Option<String>,
    /// 勧める CLIPLoader の type（分からなければ stable_diffusion）
    pub clip_type: String,
    /// ComfyUI の CLIPLoader の type の選択肢
    pub clip_types: Vec<String>,
    /// ComfyUI に置かれているテキストエンコーダー・VAE
    pub text_encoders: Vec<String>,
    pub vaes: Vec<String>,
    pub suggest_text_encoder: Option<String>,
    pub suggest_vae: Option<String>,
    /// 勧めるもののうち、手持ちになくて Hugging Face から入れられるもの
    pub downloads: Vec<PartFile>,
    /// ComfyUI に一覧を聞けなかったときの理由
    pub comfy_error: Option<String>,
}

/// 選んだモデル（checkpoints からの名前）に、別に読み込むものが要るか。要るなら ComfyUI の一覧と勧めるものも。
pub async fn info(app: &AppHandle, base_url: &str, checkpoint: &str) -> Result<ModelPartsInfo, String> {
    let checkpoint = checkpoint.trim().to_string();
    let settings = app.state::<AppState>().store.lock().unwrap().settings().unwrap_or_default();
    let Some(root) = settings.models_root() else {
        return Ok(ModelPartsInfo::default());
    };
    // ファイルの見出しを読む（ドライブを読むので、画面のスレッドの外で）
    let file = root.join("checkpoints").join(&checkpoint);
    let looked = {
        let file = file.clone();
        let root = root.clone();
        crate::host::async_runtime::spawn_blocking(move || {
            let contents = parts::inspect(&file)?;
            let base = models::read_sidecar(&file).map(|s| s.base_model);
            if contents.needs_parts() {
                // 入れたばかりのテキストエンコーダー・VAE を ComfyUI が読み直すように（フォルダの更新日時を今にする）
                models::touch_model_dirs(&root);
            }
            Some((contents, base))
        })
        .await
        .map_err(|e| e.to_string())?
    };
    let Some((contents, base)) = looked else {
        return Ok(ModelPartsInfo::default());
    };
    let family = parts::family_of(&contents, base.as_deref(), &checkpoint);
    let mut out = ModelPartsInfo {
        inspected: true,
        needs_text_encoder: !contents.text_encoder,
        needs_vae: !contents.vae,
        family: family.map(|f| f.name.to_string()),
        clip_type: family.map_or("stable_diffusion", |f| f.clip_type).to_string(),
        ..Default::default()
    };
    if !contents.needs_parts() {
        return Ok(out);
    }
    let client = ComfyClient::new(base_url, "kiln");
    match client.text_encoder_options().await {
        Ok((names, types)) => {
            out.text_encoders = names;
            out.clip_types = types;
        }
        Err(e) => out.comfy_error = Some(e.to_string()),
    }
    if out.comfy_error.is_none() {
        match client.list_vaes().await {
            Ok(list) => out.vaes = list,
            Err(e) => out.comfy_error = Some(e.to_string()),
        }
    }
    if let Some(f) = family {
        out.suggest_text_encoder = f.pick_text_encoder(&out.text_encoders).cloned();
        out.suggest_vae = f.pick_vae(&out.vaes).cloned();
        // ComfyUI に聞けなかったときは、手持ちかどうか分からないので、入れるようには勧めない
        if out.comfy_error.is_none() {
            if out.needs_text_encoder && out.suggest_text_encoder.is_none() {
                out.downloads.push(f.text_encoder);
            }
            if out.needs_vae && out.suggest_vae.is_none() {
                out.downloads.push(f.vae);
            }
        }
    }
    Ok(out)
}
