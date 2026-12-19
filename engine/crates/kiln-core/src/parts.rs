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
//! - Z-Image と Qwen-Image-2.1 も同じ（層の名前は 2026-12-19 に公式のファイルの見出しで確かめた。値の出どころは `docs/spec.md`）。
//!   一体型（テキストエンコーダー・VAE 入り）のファイルでも、設定をそろえるために種類は見分ける

use std::{fs::File, io::Read, path::Path};

use serde::Serialize;

use crate::{prompt::BaseModel, workflow::ModelParts};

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
    /// Z-Image の拡散モデル（`cap_pad_token` がある。ComfyUI の見分け方と同じ。もとの Lumina 2 にはない）
    pub z_image: bool,
    /// Qwen-Image-2.1 の拡散モデル（1 つにまとめた MLP `img_mlp.gate_up` がある。前の Qwen-Image にはない）
    pub qwen_image_21: bool,
    /// Qwen-Image-2.1 の Turbo（注意の設定 `comfy_attention` が入っている）
    pub qwen_image_21_turbo: bool,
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
        if k == "cap_pad_token" || k.ends_with(".cap_pad_token") {
            c.z_image = true;
        }
        if k.contains("transformer_blocks.") && k.contains(".img_mlp.gate_up.") {
            c.qwen_image_21 = true;
        }
        if k.contains("transformer_blocks.") && k.contains(".comfy_attention.") {
            c.qwen_image_21_turbo = true;
        }
    }
    c.qwen_image_21_turbo &= c.qwen_image_21;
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
    /// 要る ComfyUI の最低の版（今までの版で動くなら None）
    pub min_comfy: Option<&'static str>,
    /// このモデルの設定（`prompt::BaseModel`）。決まった種類がなければ None
    #[serde(skip)]
    pub base: Option<BaseModel>,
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
    min_comfy: None,
    base: None,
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
    // Qwen-Image-2.1 の VAE は別のもの
    vae_like: |n| n.contains("qwen") && n.contains("vae") && !is_qwen_21(n),
};

const Z_IMAGE_REPO: &str = "Comfy-Org/z_image_turbo";
const QWEN_21_REPO: &str = "Comfy-Org/Qwen-Image-2.1";
const QWEN_21_LICENSE: &str = "qwen-research（非商用）";

/// Z-Image（Alibaba Tongyi-MAI。ファイルは Comfy-Org の詰め直し）。公式のワークフロー image_z_image_turbo_int8 のとおり。
/// テキストエンコーダーは Qwen3-4B（CLIPLoader の type は lumina2）、VAE は Flux.1 と同じもの。
pub static Z_IMAGE: Family = Family {
    name: "Z-Image",
    clip_type: "lumina2",
    min_comfy: None,
    base: Some(BaseModel::ZImage),
    text_encoder: PartFile {
        kind: "TextEncoder",
        file: "qwen_3_4b_fp8_mixed.safetensors",
        repo: Z_IMAGE_REPO,
        path: "split_files/text_encoders/qwen_3_4b_fp8_mixed.safetensors",
        size: 5_631_994_051,
        sha256: "72450b19758172c5a7273cf7de729d1c17e7f434a104a00167624cba94f68f15",
        license: "apache-2.0",
    },
    vae: PartFile {
        kind: "VAE",
        file: "ae.safetensors",
        repo: Z_IMAGE_REPO,
        path: "split_files/vae/ae.safetensors",
        size: 335_304_388,
        sha256: "afc8e28272cd15db3919bacdb6918ce9c1ed22e96cb12c4d5ed0fba823529e38",
        license: "apache-2.0",
    },
    text_encoder_like: |n| n.contains("qwen") && !n.contains("vl") && ["3-4b", "3_4b", "34b"].iter().any(|s| n.contains(s)),
    vae_like: |n| n.contains("flux") && n.contains("vae") && !n.contains("flux2") && !n.contains("flux.2") && !n.contains("flux_2"),
};

/// Qwen-Image-2.1（Alibaba Qwen。ファイルは Comfy-Org の詰め直し）。公式のワークフロー image_qwen_image_2_1_t2i のとおり、
/// テキストエンコーダーは Qwen3-VL-8B（CLIPLoader の type は qwen_image）。12 GB の GPU 向けに、公式の軽い版（W4A8）を勧める。
pub static QWEN_IMAGE_21: Family = Family {
    name: "Qwen-Image-2.1",
    clip_type: "qwen_image",
    min_comfy: Some("0.37.0"),
    base: Some(BaseModel::QwenImage),
    text_encoder: PartFile {
        kind: "TextEncoder",
        file: "qwen3vl_8b_w4a8.safetensors",
        repo: QWEN_21_REPO,
        path: "text_encoders/qwen3vl_8b_w4a8.safetensors",
        size: 6_312_105_364,
        sha256: "7754425e55e7bea2bfde4dde59a4cc236cb44e5ee9c215ea66ef8d47012824eb",
        license: QWEN_21_LICENSE,
    },
    vae: PartFile {
        kind: "VAE",
        file: "qwen_image_2.1_vae_bf16.safetensors",
        repo: QWEN_21_REPO,
        path: "vae/qwen_image_2.1_vae_bf16.safetensors",
        size: 675_509_688,
        sha256: "bb21f7473051e1ac368515dd3f2e15cd44d7a11748ee8823e1ddca3e4876b7c9",
        license: QWEN_21_LICENSE,
    },
    text_encoder_like: |n| ["qwen3vl", "qwen3-vl", "qwen3_vl", "qwen_3_vl"].iter().any(|s| n.contains(s)) && n.contains("8b"),
    vae_like: |n| n.contains("vae") && is_qwen_21(n),
};

/// 名前が Qwen-Image-2.1 のものか（前の Qwen-Image・2509・2511・2512 は別のモデル）。
fn is_qwen_21(s: &str) -> bool {
    let n: String = s.to_lowercase().chars().filter(char::is_ascii_alphanumeric).collect();
    n.contains("qwenimage21") || n.contains("qwen21")
}

/// サイトのベースモデルの名前・置き場所のフォルダ名から（ファイル名では決めない）。
pub fn family_named(s: &str) -> Option<&'static Family> {
    let n: String = s.to_lowercase().chars().filter(char::is_ascii_alphanumeric).collect();
    if n == "anima" {
        Some(&ANIMA)
    } else if n.starts_with("zimage") {
        Some(&Z_IMAGE)
    } else if is_qwen_21(s) {
        Some(&QWEN_IMAGE_21)
    } else {
        None
    }
}

/// 拡散モデルだけのモデルの種類を見分ける（見出し・Civitai の付随情報のベースモデル・置き場所のフォルダ名）。分からなければ None。
pub fn family_of(contents: &Contents, base_model: Option<&str>, name: &str) -> Option<&'static Family> {
    if contents.anima {
        return Some(&ANIMA);
    }
    if contents.z_image {
        return Some(&Z_IMAGE);
    }
    if contents.qwen_image_21 {
        return Some(&QWEN_IMAGE_21);
    }
    let path = name.replace('\\', "/");
    let folder = path.rsplit_once('/').map(|(d, _)| d).unwrap_or("");
    base_model.and_then(family_named).or_else(|| folder.split('/').find_map(family_named))
}

/// 蒸留した Qwen-Image-2.1（Turbo）か。見出しで分からなければ、ファイル名で見る。
pub fn is_qwen_turbo(contents: &Contents, family: Option<&Family>, name: &str) -> bool {
    family.is_some_and(|f| f.base == Some(BaseModel::QwenImage)) && (contents.qwen_image_21_turbo || file_key(name).contains("turbo"))
}

/// 版の文字列（"0.37.0"・"v0.49.0"）を比べられる形に。読めなければ None。
fn version(s: &str) -> Option<[u32; 3]> {
    let mut out = [0; 3];
    let mut parts = s.trim().trim_start_matches('v').split(['.', '-', '+']);
    for (i, slot) in out.iter_mut().enumerate() {
        match parts.next().map(str::parse) {
            Some(Ok(n)) => *slot = n,
            _ if i == 0 => return None,
            _ => break,
        }
    }
    Some(out)
}

/// 動いている ComfyUI（`have`）が、要る版より古いか。版が分からなければ、止めない。
pub fn too_old(have: Option<&str>, need: Option<&str>) -> bool {
    matches!((have.and_then(version), need.and_then(version)), (Some(h), Some(n)) if h < n)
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
        assert_eq!(sdxl, Contents { text_encoder: true, vae: true, ..Default::default() });
        assert!(!sdxl.needs_parts());
        // ComfyUI で 1 つにまとめたもの（text_encoders.・vae.）
        let aio = contents_of_keys(["model.diffusion_model.layers.0.attention.qkv.weight", "text_encoders.qwen3_4b.transformer.model.norm.weight", "vae.decoder.conv_in.weight"]);
        assert!(!aio.needs_parts());
        // SD 1.5（cond_stage_model.）
        assert!(contents_of_keys(["cond_stage_model.transformer.text_model.final_layer_norm.weight"]).text_encoder);
        // Anima の拡散モデルだけのファイル
        let anima = contents_of_keys(["net.blocks.0.self_attn.q_proj.weight", "net.llm_adapter.blocks.0.cross_attn.q_proj.weight", "net.final_layer.linear.weight"]);
        assert_eq!(anima, Contents { anima: true, ..Default::default() });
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
        assert_eq!(inspect(&file), Some(Contents { anima: true, ..Default::default() }));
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

    /// 公式のファイルの見出しにある名前（2026-12-19 に Hugging Face から見出しだけを取って確かめた）。
    #[test]
    fn knows_z_image_and_qwen_image_21_by_their_layers() {
        let z = contents_of_keys(["cap_embedder.0.weight", "cap_pad_token", "layers.0.attention.qkv.weight", "noise_refiner.0.attention.qkv.weight", "x_pad_token"]);
        assert_eq!(z, Contents { z_image: true, ..Default::default() });
        assert_eq!(family_of(&z, None, "rain.safetensors").map(|f| (f.name, f.clip_type, f.min_comfy)), Some(("Z-Image", "lumina2", None)));
        // 一体型（テキストエンコーダー・VAE 入り）でも種類は分かる
        let aio = contents_of_keys(["model.diffusion_model.cap_pad_token", "text_encoders.qwen3_4b.transformer.model.norm.weight", "vae.decoder.conv_in.weight"]);
        assert!(aio.z_image && !aio.needs_parts());
        // Lumina 2 には cap_pad_token がない
        assert_eq!(contents_of_keys(["cap_embedder.0.weight", "noise_refiner.0.attention.qkv.weight"]), Contents::default());

        let q = contents_of_keys(["transformer_blocks.0.img_mlp.gate_up.weight", "txt_in.text_norm.weight", "img_in.weight"]);
        assert_eq!(q, Contents { qwen_image_21: true, ..Default::default() });
        let f = family_of(&q, None, "rain.safetensors").unwrap();
        assert_eq!((f.name, f.clip_type, f.min_comfy), ("Qwen-Image-2.1", "qwen_image", Some("0.37.0")));
        assert!(!is_qwen_turbo(&q, Some(f), "qwen_image_2.1_int8_convrot.safetensors"));
        assert!(is_qwen_turbo(&q, Some(f), r"Qwen\qwen_image_2.1_turbo_bf16.safetensors"));
        let turbo = contents_of_keys(["transformer_blocks.0.attn.comfy_attention.config", "transformer_blocks.0.img_mlp.gate_up.weight"]);
        assert!(is_qwen_turbo(&turbo, Some(f), "rain.safetensors"));
        // 前の Qwen-Image（gate_up がない）は、別のモデル
        assert_eq!(contents_of_keys(["transformer_blocks.0.img_mlp.net.0.proj.weight", "txt_in.weight"]), Contents::default());
        assert!(!is_qwen_turbo(&z, Some(&Z_IMAGE), "z_image_turbo.safetensors"));
    }

    #[test]
    fn knows_the_new_families_by_base_model_and_folder() {
        let name = |base: Option<&str>, file: &str| family_of(&Contents::default(), base, file).map(|f| f.name);
        for base in ["ZImageTurbo", "Z-Image Turbo", "ZImageBase"] {
            assert_eq!(name(Some(base), "rain.safetensors"), Some("Z-Image"), "{base}");
        }
        assert_eq!(name(None, r"Z-Image\rain.safetensors"), Some("Z-Image"));
        assert_eq!(name(Some("Qwen Image 2.1"), "rain.safetensors"), Some("Qwen-Image-2.1"));
        assert_eq!(name(None, "Qwen-Image-2.1/rain.safetensors"), Some("Qwen-Image-2.1"));
        // 前の Qwen-Image・ファイル名だけでは決めない
        for base in ["Qwen", "Qwen-Image", "Qwen-Image-2512", "Illustrious"] {
            assert_eq!(name(Some(base), "rain.safetensors"), None, "{base}");
        }
        assert_eq!(name(None, "z_image_rain.safetensors"), None);
    }

    /// 組ごとに違うテキストエンコーダー・VAE を勧める（名前が似ていても混ざらない）。
    #[test]
    fn each_family_gets_its_own_parts() {
        let te: Vec<String> = ["qwen_3_06b_base.safetensors", "qwen_3_4b.safetensors", "qwen3vl_8b_int8_convrot.safetensors", "umt5_xxl_fp8.safetensors"].map(String::from).to_vec();
        let vae: Vec<String> = ["qwen_image_vae.safetensors", "ae.safetensors", "qwen_image_2.1_vae_bf16.safetensors", "wan2.2_vae.safetensors"].map(String::from).to_vec();
        let pick = |f: &Family| (f.pick_text_encoder(&te).unwrap().as_str().to_string(), f.pick_vae(&vae).unwrap().as_str().to_string());
        assert_eq!(pick(&ANIMA), ("qwen_3_06b_base.safetensors".into(), "qwen_image_vae.safetensors".into()));
        assert_eq!(pick(&Z_IMAGE), ("qwen_3_4b.safetensors".into(), "ae.safetensors".into()));
        assert_eq!(pick(&QWEN_IMAGE_21), ("qwen3vl_8b_int8_convrot.safetensors".into(), "qwen_image_2.1_vae_bf16.safetensors".into()));
        assert_eq!(ANIMA.pick_vae(&["qwen_image_2.1_vae_bf16.safetensors".to_string()]), None);
        assert_eq!(QWEN_IMAGE_21.pick_vae(&["qwen_image_vae.safetensors".to_string()]), None);
        assert_eq!(Z_IMAGE.pick_text_encoder(&["qwen3vl_4b.safetensors".to_string()]), None);
        for f in [&ANIMA, &Z_IMAGE, &QWEN_IMAGE_21] {
            for p in [&f.text_encoder, &f.vae] {
                assert!(p.sha256.len() == 64 && p.path.ends_with(p.file) && p.size > 0, "{}", p.file);
            }
        }
    }

    #[test]
    fn compares_comfyui_versions() {
        assert!(too_old(Some("0.34.0"), Some("0.37.0")));
        assert!(too_old(Some("v0.9.9"), Some("0.37.0")), "文字ではなく数で比べる");
        assert!(!too_old(Some("0.37.0"), Some("0.37.0")) && !too_old(Some("0.49.0"), Some("0.37.0")) && !too_old(Some("1.0"), Some("0.37.0")));
        // 分からない・要らないなら、止めない
        assert!(!too_old(None, Some("0.37.0")) && !too_old(Some("nightly"), Some("0.37.0")) && !too_old(Some("0.1.0"), None));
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
        assert!(missing(&Contents { text_encoder: true, vae: true, ..Default::default() }, None).is_empty());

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
