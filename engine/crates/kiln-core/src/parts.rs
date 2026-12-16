//! 拡散モデルだけ（UNET 型）のモデルを焼くための見分けと、一緒に読み込むテキストエンコーダー・VAE。
//!
//! ふつうのチェックポイントには、拡散モデル・テキストエンコーダー（CLIP）・VAE がそろっている。Anima などは拡散モデルだけを配っていて、
//! テキストエンコーダーと VAE は別のファイル（ComfyUI の models\text_encoders・models\vae）に置く。そのまま CheckpointLoaderSimple で
//! 読むと CLIP が空になり、ComfyUI の CLIPTextEncode が「clip input is invalid: None」で失敗する（何度焼いても同じ）。
//!
//! - ファイルに何が入っているかは、safetensors の見出し（テンソルの名前）で見分ける。名前の先頭は、ComfyUI がチェックポイントから
//!   テキストエンコーダー・VAE を取り出すときのもの（comfy/supported_models の text_encoder_key_prefix・vae_key_prefix）
//! - Anima は、拡散モデルに Qwen3 の出力を受ける層（`llm_adapter`）があることか、Civitai の付随情報のベースモデル・置き場所の
//!   フォルダ名で見分け、公式（Hugging Face の circlestone-labs/Anima の README とワークフロー）と同じテキストエンコーダー・VAE を勧める

use std::{fs::File, io::Read, path::Path};

use serde::Serialize;

use crate::workflow::ModelParts;

/// ComfyUI がチェックポイントの中のテキストエンコーダーとみなす名前の先頭。
const TEXT_ENCODER_PREFIXES: [&str; 4] = ["cond_stage_model.", "conditioner.embedders.", "text_encoders.", "text_encoder."];
/// ComfyUI がチェックポイントの中の VAE とみなす名前の先頭。
const VAE_PREFIXES: [&str; 3] = ["first_stage_model.", "vae.", "pretransform.model."];
/// 見出しの大きさの上限（ふつうは数百 KB。壊れたファイルで大きく読まない）。
const MAX_HEADER: u64 = 64 << 20;

/// モデルのファイルに入っているもの。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Contents {
    /// テキストエンコーダー（CLIP）
    pub text_encoder: bool,
    pub vae: bool,
    /// Anima の拡散モデル（Qwen3 の出力を受ける層 `llm_adapter` がある）
    pub anima: bool,
}

impl Contents {
    /// テキストエンコーダーか VAE を、別のファイルから読む必要があるか。
    pub fn needs_parts(&self) -> bool {
        !self.text_encoder || !self.vae
    }
}

/// テンソルの名前から、入っているものを見分ける。
pub fn contents_of_keys<'a>(keys: impl IntoIterator<Item = &'a str>) -> Contents {
    let mut c = Contents::default();
    for k in keys {
        if TEXT_ENCODER_PREFIXES.iter().any(|p| k.starts_with(p)) {
            c.text_encoder = true;
        }
        if VAE_PREFIXES.iter().any(|p| k.starts_with(p)) {
            c.vae = true;
        }
        if k.contains("llm_adapter.") {
            c.anima = true;
        }
    }
    c
}

/// safetensors のファイルの見出し（先頭の 8 バイトが長さ、続きが JSON）だけを読んで、入っているものを見分ける。
/// safetensors でない・読めなければ None（ckpt などの古い形式は中を見ない）。
pub fn inspect(path: &Path) -> Option<Contents> {
    if !path.extension().is_some_and(|e| e.eq_ignore_ascii_case("safetensors")) {
        return None;
    }
    let mut f = File::open(path).ok()?;
    let mut len = [0u8; 8];
    f.read_exact(&mut len).ok()?;
    let n = u64::from_le_bytes(len);
    if !(2..=MAX_HEADER).contains(&n) {
        return None;
    }
    let mut buf = vec![0u8; n as usize];
    f.read_exact(&mut buf).ok()?;
    let header: serde_json::Map<String, serde_json::Value> = serde_json::from_slice(&buf).ok()?;
    Some(contents_of_keys(header.keys().map(String::as_str).filter(|k| *k != "__metadata__")))
}

/// 一緒に読み込むファイル 1 つ（Hugging Face から入れられるもの）。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PartFile {
    /// Kiln の配置の種類（"TextEncoder" は models\text_encoders、"VAE" は models\vae）
    pub kind: &'static str,
    /// ファイル名（ComfyUI の一覧で探す名前）
    pub file: &'static str,
    /// Hugging Face のリポジトリと、その中の場所
    pub repo: &'static str,
    pub path: &'static str,
    pub size: u64,
    pub sha256: &'static str,
    pub license: &'static str,
}

/// 拡散モデルだけを配るモデルの種類と、一緒に読み込むもの。
#[derive(Debug, Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Family {
    pub name: &'static str,
    /// CLIPLoader の type
    pub clip_type: &'static str,
    pub text_encoder: PartFile,
    pub vae: PartFile,
    /// 名前が違っても使えるテキストエンコーダー・VAE か（ファイル名を小文字にしたもの。量子化した版など）
    #[serde(skip)]
    pub text_encoder_like: fn(&str) -> bool,
    #[serde(skip)]
    pub vae_like: fn(&str) -> bool,
}

/// Anima（CircleStone Labs と Comfy Org）。公式の README と ComfyUI のワークフローのとおり、テキストエンコーダーは
/// Qwen3 0.6B（CLIPLoader の type は stable_diffusion）、VAE は Qwen-Image の VAE。
pub static ANIMA: Family = Family {
    name: "Anima",
    clip_type: "stable_diffusion",
    text_encoder: PartFile {
        kind: "TextEncoder",
        file: "qwen_3_06b_base.safetensors",
        repo: "circlestone-labs/Anima",
        path: "split_files/text_encoders/qwen_3_06b_base.safetensors",
        size: 1_192_135_096,
        sha256: "cd2a512003e2f9f3cd3c32a9c3573f820bb28c940f73c57b1ddaa983d9223eba",
        license: "circlestone-labs-non-commercial-license",
    },
    vae: PartFile {
        kind: "VAE",
        file: "qwen_image_vae.safetensors",
        repo: "circlestone-labs/Anima",
        path: "split_files/vae/qwen_image_vae.safetensors",
        size: 253_806_246,
        sha256: "a70580f0213e67967ee9c95f05bb400e8fb08307e017a924bf3441223e023d1f",
        license: "circlestone-labs-non-commercial-license",
    },
    text_encoder_like: |n| n.contains("qwen") && ["0.6b", "06b", "0_6b", "0-6b"].iter().any(|s| n.contains(s)),
    vae_like: |n| n.contains("qwen") && n.contains("vae"),
};

/// 拡散モデルだけのモデルの種類を見分ける（見出し・Civitai の付随情報のベースモデル・置き場所のフォルダ名）。分からなければ None。
pub fn family_of(contents: &Contents, base_model: Option<&str>, name: &str) -> Option<&'static Family> {
    let is_anima = |s: &str| s.trim().eq_ignore_ascii_case("anima");
    let path = name.replace('\\', "/");
    let folder = path.rsplit_once('/').map(|(d, _)| d).unwrap_or("");
    (contents.anima || base_model.is_some_and(is_anima) || folder.split('/').any(is_anima)).then_some(&ANIMA)
}

/// フォルダを除いたファイル名（小文字）。
fn file_key(name: &str) -> String {
    name.rsplit(['/', '\\']).next().unwrap_or(name).to_lowercase()
}

impl Family {
    /// ComfyUI の一覧から、勧めるテキストエンコーダー（同じファイル名を先に、なければ使える名前のもの）。
    pub fn pick_text_encoder<'a>(&self, options: &'a [String]) -> Option<&'a String> {
        pick(options, self.text_encoder.file, self.text_encoder_like)
    }

    /// ComfyUI の一覧から、勧める VAE。
    pub fn pick_vae<'a>(&self, options: &'a [String]) -> Option<&'a String> {
        pick(options, self.vae.file, self.vae_like)
    }
}

fn pick<'a>(options: &'a [String], file: &str, like: fn(&str) -> bool) -> Option<&'a String> {
    let want = file.to_lowercase();
    options
        .iter()
        .find(|o| file_key(o) == want)
        .or_else(|| options.iter().find(|o| like(&file_key(o))))
}

/// 焼く前に、別に読み込むものが足りているかを確かめる。足りないものの呼び名（なければ空）。
pub fn missing(contents: &Contents, parts: Option<&ModelParts>) -> Vec<&'static str> {
    let mut out = Vec::new();
    if !contents.text_encoder && parts.and_then(ModelParts::text_encoder_name).is_none() {
        out.push("テキストエンコーダー（CLIP）");
    }
    if !contents.vae && parts.and_then(ModelParts::vae_name).is_none() {
        out.push("VAE");
    }
    out
}

/// 足りないときの知らせ（焼き始める前に出す）。
pub fn missing_message(model: &str, family: Option<&Family>, missing: &[&str]) -> String {
    let mut s = format!(
        "「{model}」は拡散モデルだけ（UNET 型）のファイルで、{}が入っていません。生成の画面の「別に読み込むもの」で選んでください",
        missing.join("と")
    );
    if let Some(f) = family {
        s.push_str(&format!(
            "（{} なら、テキストエンコーダーは {}、VAE は {}。手持ちになければ、その欄の「Hugging Face から入れる」で入れられます）",
            f.name, f.text_encoder.file, f.vae.file
        ));
    }
    s
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn tells_full_checkpoints_from_diffusion_only_files() {
        // SDXL 系のチェックポイント（拡散モデル・CLIP・VAE）
        let sdxl = contents_of_keys(["model.diffusion_model.input_blocks.0.0.weight", "conditioner.embedders.0.transformer.text_model.embeddings.position_ids", "first_stage_model.decoder.conv_in.weight"]);
        assert_eq!(sdxl, Contents { text_encoder: true, vae: true, anima: false });
        assert!(!sdxl.needs_parts());
        // ComfyUI で 1 つにまとめたもの（text_encoders.・vae.）
        let aio = contents_of_keys(["model.diffusion_model.layers.0.attention.qkv.weight", "text_encoders.qwen3_4b.transformer.model.norm.weight", "vae.decoder.conv_in.weight"]);
        assert!(!aio.needs_parts());
        // SD 1.5（cond_stage_model.）
        assert!(contents_of_keys(["cond_stage_model.transformer.text_model.final_layer_norm.weight"]).text_encoder);
        // Anima の拡散モデルだけのファイル
        let anima = contents_of_keys(["net.blocks.0.self_attn.q_proj.weight", "net.llm_adapter.blocks.0.cross_attn.q_proj.weight", "net.final_layer.linear.weight"]);
        assert_eq!(anima, Contents { text_encoder: false, vae: false, anima: true });
        assert!(anima.needs_parts());
    }

    #[test]
    fn reads_only_the_header_of_a_safetensors_file() {
        let dir = std::env::temp_dir().join(format!("kiln-parts-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let file = dir.join("rain-unet-v1.safetensors");
        let header = br#"{"__metadata__":{"format":"pt"},"net.llm_adapter.norm.weight":{"dtype":"BF16","shape":[2],"data_offsets":[0,4]}}"#;
        let mut bytes = (header.len() as u64).to_le_bytes().to_vec();
        bytes.extend_from_slice(header);
        bytes.extend_from_slice(&[0, 0, 0, 0]);
        std::fs::write(&file, &bytes).unwrap();
        assert_eq!(inspect(&file), Some(Contents { text_encoder: false, vae: false, anima: true }));
        // 壊れた見出し・safetensors でないもの・ないファイルは見ない
        std::fs::write(dir.join("broken.safetensors"), [255u8; 16]).unwrap();
        assert_eq!(inspect(&dir.join("broken.safetensors")), None);
        std::fs::write(dir.join("old.ckpt"), &bytes).unwrap();
        assert_eq!(inspect(&dir.join("old.ckpt")), None);
        assert_eq!(inspect(&dir.join("none.safetensors")), None);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn knows_anima_and_picks_its_text_encoder_and_vae() {
        let plain = Contents::default();
        let by_keys = Contents { anima: true, ..plain };
        assert_eq!(family_of(&by_keys, None, "rain-unet-v1.safetensors").map(|f| f.name), Some("Anima"));
        assert_eq!(family_of(&plain, Some("Anima"), "rain-unet-v1.safetensors").map(|f| f.name), Some("Anima"));
        assert_eq!(family_of(&plain, None, r"Anima\rain-unet-v1.safetensors").map(|f| f.name), Some("Anima"));
        assert!(family_of(&plain, Some("Illustrious"), r"Illustrious\rain-maker.safetensors").is_none());
        // ファイル名だけに Anima と入っていても、それだけでは決めない
        assert!(family_of(&plain, None, "anima-like-sdxl.safetensors").is_none());

        // 同じファイル名を先に（フォルダ・大文字小文字は問わない）、なければ使える名前のもの
        let te = vec!["qwen3-4b-rain.safetensors".to_string(), r"Anima\Qwen_3_06B_Base.safetensors".to_string()];
        assert_eq!(ANIMA.pick_text_encoder(&te).map(String::as_str), Some(r"Anima\Qwen_3_06B_Base.safetensors"));
        let te = vec!["qwen3-4b-rain.safetensors".to_string(), "qwen3-0.6b-fp8.safetensors".to_string()];
        assert_eq!(ANIMA.pick_text_encoder(&te).map(String::as_str), Some("qwen3-0.6b-fp8.safetensors"));
        // 4B の Qwen3（Z-Image など）は勧めない
        assert_eq!(ANIMA.pick_text_encoder(&["qwen3-4b-rain.safetensors".to_string()]), None);
        let vae = vec!["rain-vae.safetensors".to_string(), "qwen_image_vae_fp16.safetensors".to_string()];
        assert_eq!(ANIMA.pick_vae(&vae).map(String::as_str), Some("qwen_image_vae_fp16.safetensors"));
        assert_eq!(ANIMA.pick_vae(&["rain-vae.safetensors".to_string()]), None);
    }

    #[test]
    fn says_what_is_missing_before_firing() {
        let anima = Contents { anima: true, ..Default::default() };
        assert_eq!(missing(&anima, None), vec!["テキストエンコーダー（CLIP）", "VAE"]);
        let parts = ModelParts { text_encoder: Some("qwen_3_06b_base.safetensors".into()), clip_type: String::new(), vae: None };
        assert_eq!(missing(&anima, Some(&parts)), vec!["VAE"]);
        let both = ModelParts { vae: Some("qwen_image_vae.safetensors".into()), ..parts };
        assert!(missing(&anima, Some(&both)).is_empty());
        // ふつうのチェックポイントは何も要らない
        assert!(missing(&Contents { text_encoder: true, vae: true, anima: false }, None).is_empty());

        let msg = missing_message(r"Anima\rain-unet-v1.safetensors", Some(&ANIMA), &missing(&anima, None));
        assert!(msg.contains("テキストエンコーダー（CLIP）とVAE"), "{msg}");
        assert!(msg.contains("qwen_3_06b_base.safetensors") && msg.contains("qwen_image_vae.safetensors"), "{msg}");
        assert!(!missing_message("rain-unet-v1.safetensors", None, &["VAE"]).contains("Hugging Face"));
    }

    /// 手元のモデルのファイルで確かめる（ふだんは飛ばす）。KILN_PARTS_FILES にパスを ; 区切りで渡し、
    /// `cargo test -p kiln-core parts::tests::inspects_local_files -- --ignored --nocapture` で動かす。
    #[test]
    #[ignore]
    fn inspects_local_files() {
        for p in std::env::var("KILN_PARTS_FILES").unwrap_or_default().split(';').filter(|p| !p.is_empty()) {
            let c = inspect(Path::new(p));
            println!("{p}: {c:?} family={:?}", c.as_ref().and_then(|c| family_of(c, None, p)).map(|f| f.name));
        }
    }
}
