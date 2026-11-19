//! 焼いた画像と「同じ設定」の作例を探す（窯出しで、焼いた画像のもとになった作例や、似た作例を見るため）。
//!
//! 作例から焼いた画像は、プロンプトがほぼ同じで、モデル・LoRA・ステップなども同じことが多い。
//! プロンプトのタグの重なり（品質タグ・BREAK は除く）を主に、モデル・LoRA（Civitai の版の id、ハッシュ、ファイル名）と
//! シード・ステップ・CFG・サンプラー・大きさが同じかを見て、近い順に並べる。

use serde::Serialize;

use crate::{
    civitai_page::GenResource,
    models::Sidecar,
    store::{ImageRecord, RefImage, image_tag_set},
};

/// 焼いた画像に使った手持ちのモデルを見分ける手がかり（付随情報 .civitai.json と、ファイル名）。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct ModelKey {
    /// Civitai の版の id
    pub version_id: Option<u64>,
    /// SHA-256（小文字の 16 進）
    pub sha256: Option<String>,
    /// ファイル名（フォルダと拡張子を除いたもの）
    pub stem: String,
}

impl ModelKey {
    /// ComfyUI での名前（`Illustrious\a.safetensors` など）と、付随情報から作る。
    pub fn new(name: &str, sidecar: Option<&Sidecar>) -> Self {
        let file = name.rsplit(['/', '\\']).next().unwrap_or(name);
        let stem = file.rsplit_once('.').map_or(file, |(s, _)| s).to_string();
        Self {
            version_id: sidecar.map(|s| s.version_id).filter(|v| *v > 0),
            sha256: sidecar
                .map(|s| s.sha256.trim().to_ascii_lowercase())
                .filter(|s| !s.is_empty()),
            stem,
        }
    }

    /// 作例に書かれたモデルと同じか（版の id → ハッシュの先頭 → 記号と大文字・小文字を無視したファイル名）。
    pub fn same_as(&self, r: &GenResource) -> bool {
        if let (Some(a), Some(b)) = (self.version_id, r.version_id) {
            return a == b;
        }
        if let (Some(sha), Some(h)) = (&self.sha256, &r.hash) {
            let h = h.trim().to_ascii_lowercase();
            if h.len() >= 8 && sha.starts_with(&h) {
                return true;
            }
        }
        let a = loose(&self.stem);
        !a.is_empty() && a == loose(&r.name)
    }
}

fn loose(s: &str) -> String {
    s.chars()
        .filter(|c| c.is_alphanumeric())
        .flat_map(char::to_lowercase)
        .collect()
}

/// 焼いた画像に使ったモデル（チェックポイントと LoRA）。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct ImageModels {
    pub checkpoint: Option<ModelKey>,
    pub loras: Vec<ModelKey>,
}

/// 同じ設定と見た作例。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RefMatch {
    pub ref_id: i64,
    /// プロンプトのタグの重なり（0〜1）
    pub prompt_match: f32,
    /// 同じだった設定（「モデル」「LoRA」「LoRA 1/2」「シード」「ステップ」「CFG」「サンプラー」「大きさ」）
    pub same: Vec<String>,
    /// 並べる順（大きいほど近い）
    pub score: f32,
}

/// タグの重なり（共通 / どちらかにある）。どちらも空なら 0。
fn overlap(a: &[String], b: &[String]) -> f32 {
    let common = a.iter().filter(|t| b.contains(t)).count();
    let union = a.len() + b.len() - common;
    if union == 0 { 0.0 } else { common as f32 / union as f32 }
}

/// 焼いた画像と同じ設定の作例を、近い順に `limit` 件まで。
///
/// プロンプトのタグが半分以上重なるもの、またはモデルが同じでタグが 3 割以上重なるか同じシードのものを選ぶ。
pub fn refs_like(img: &ImageRecord, models: &ImageModels, refs: &[RefImage], limit: usize) -> Vec<RefMatch> {
    let tags = image_tag_set(&img.positive, &[]);
    let mut out: Vec<RefMatch> = Vec::new();
    for r in refs {
        let g = r.generation.as_ref();
        let prompt = if r.prompt.is_empty() { g.map(|g| g.prompt.as_str()).unwrap_or("") } else { r.prompt.as_str() };
        let prompt_match = overlap(&tags, &image_tag_set(prompt, &[]));
        let resources: &[GenResource] = g.map(|g| g.resources.as_slice()).unwrap_or(&[]);
        let ckpt = models.checkpoint.as_ref().is_some_and(|k| {
            resources
                .iter()
                .any(|res| res.kind == "Checkpoint" && k.same_as(res))
        });
        let ref_loras: Vec<&GenResource> = resources.iter().filter(|res| res.kind == "LORA").collect();
        let lora_hits = models
            .loras
            .iter()
            .filter(|k| ref_loras.iter().any(|res| k.same_as(res)))
            .count();
        let lora_total = models.loras.len().max(ref_loras.len());

        let mut same: Vec<String> = Vec::new();
        if ckpt {
            same.push("モデル".into());
        }
        if lora_hits > 0 {
            same.push(if lora_hits == lora_total { "LoRA".into() } else { format!("LoRA {lora_hits}/{lora_total}") });
        }
        let mut params = 0u32;
        if let Some(g) = g {
            let mut hit = |ok: bool, label: &str| {
                if ok {
                    params += 1;
                    same.push(label.into());
                }
            };
            hit(img.seed.is_some() && img.seed == g.seed, "シード");
            hit(img.steps.is_some() && img.steps == g.steps, "ステップ");
            hit(
                matches!((img.cfg, g.cfg), (Some(a), Some(b)) if (a - b).abs() < 0.01),
                "CFG",
            );
            hit(
                img.sampler.is_some()
                    && img.sampler == g.sampler
                    && (img.scheduler.is_none() || g.scheduler.is_none() || img.scheduler == g.scheduler),
                "サンプラー",
            );
            let size = (img.width, img.height);
            hit(
                size.0 > 0 && (size == (g.width, g.height) || size == (g.gen_width, g.gen_height)),
                "大きさ",
            );
        }
        let seed = same.iter().any(|s| s == "シード");
        if !(prompt_match >= 0.5 || (ckpt && (prompt_match >= 0.3 || seed))) {
            continue;
        }
        let lora_part = if lora_total == 0 { 0.0 } else { lora_hits as f32 / lora_total as f32 };
        let score = prompt_match * 0.6
            + if ckpt { 0.15 } else { 0.0 }
            + lora_part * 0.1
            + params as f32 / 5.0 * 0.15;
        out.push(RefMatch { ref_id: r.id, prompt_match, same, score });
    }
    out.sort_by(|a, b| b.score.total_cmp(&a.score).then(a.ref_id.cmp(&b.ref_id)));
    out.truncate(limit);
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::civitai_page::ImageGen;

    fn image(positive: &str) -> ImageRecord {
        ImageRecord {
            id: 1,
            run_id: None,
            path: "a.png".into(),
            verdict: "fired".into(),
            reasons: Vec::new(),
            seed: Some(42),
            positive: positive.into(),
            negative: String::new(),
            checkpoint: Some("Illustrious\\rain-mix_v2.safetensors".into()),
            width: 832,
            height: 1216,
            rating: 0,
            created_at: 0,
            tags: Vec::new(),
            upscaled: None,
            steps: Some(28),
            cfg: Some(5.0),
            sampler: Some("euler_ancestral".into()),
            scheduler: Some("normal".into()),
            loras: vec!["Illustrious\\paper-style.safetensors".into()],
            review: None,
            init_image: None,
            init_denoise: None,
            marks: vec![],
        }
    }

    fn ref_of(id: i64, prompt: &str, resources: Vec<GenResource>, seed: Option<u64>) -> RefImage {
        let g = ImageGen {
            image_id: id as u64,
            media: "image".into(),
            prompt: prompt.into(),
            seed,
            steps: Some(28),
            cfg: Some(5.0),
            sampler: Some("euler_ancestral".into()),
            scheduler: Some("normal".into()),
            width: 832,
            height: 1216,
            resources,
            ..Default::default()
        };
        RefImage {
            id,
            source: "civitai".into(),
            source_id: id.to_string(),
            post_id: None,
            page_url: String::new(),
            file: format!("refs/civitai/1/{id}.png"),
            thumb: None,
            width: 832,
            height: 1216,
            nsfw_level: String::new(),
            author: None,
            base_model: String::new(),
            prompt: prompt.into(),
            negative: String::new(),
            generation: Some(g),
            saved_at: 0,
            favorite_at: None,
        }
    }

    fn res(kind: &str, name: &str, version_id: Option<u64>, hash: Option<&str>) -> GenResource {
        GenResource { kind: kind.into(), name: name.into(), weight: 1.0, version_id, hash: hash.map(str::to_string) }
    }

    #[test]
    fn finds_the_refs_an_image_was_fired_from() {
        let img = image("masterpiece, best quality, 1girl, rain, station, umbrella, night");
        let side = Sidecar { version_id: 501, sha256: "ABCDEF0123456789".into(), ..Default::default() };
        let models = ImageModels {
            checkpoint: Some(ModelKey::new("Illustrious\\rain-mix_v2.safetensors", Some(&side))),
            loras: vec![ModelKey::new("Illustrious\\paper-style.safetensors", None)],
        };
        let refs = vec![
            // 同じプロンプト・同じモデル（版の id）・同じ LoRA（ファイル名）・同じシード
            ref_of(10, "1girl, rain, station, umbrella, night", vec![res("Checkpoint", "Rain Mix", Some(501), None), res("LORA", "paper_style", None, None)], Some(42)),
            // 同じプロンプトで、モデルはハッシュの先頭（AutoV2）で同じ。シードは違う
            ref_of(11, "1girl, rain, station, umbrella, night, BREAK", vec![res("Checkpoint", "", None, Some("abcdef0123"))], Some(7)),
            // プロンプトが違い、モデルも違う
            ref_of(12, "1boy, desert, noon", vec![res("Checkpoint", "", Some(999), None)], Some(42)),
            // プロンプトは少し重なるだけだが、モデルとシードが同じ
            ref_of(13, "1girl, beach, sunset, smile", vec![res("Checkpoint", "", Some(501), None)], Some(42)),
        ];
        let got = refs_like(&img, &models, &refs, 10);
        assert_eq!(got.iter().map(|m| m.ref_id).collect::<Vec<_>>(), vec![10, 11, 13]);
        assert!((got[0].prompt_match - 1.0).abs() < 1e-6, "品質タグを除いて同じ");
        assert_eq!(got[0].same, vec!["モデル", "LoRA", "シード", "ステップ", "CFG", "サンプラー", "大きさ"]);
        assert_eq!(got[1].same[0], "モデル");
        assert!(!got[1].same.contains(&"シード".to_string()));
        assert_eq!(refs_like(&img, &models, &refs, 1).len(), 1);
        // 手持ちのモデルが分からなくても、プロンプトで探せる
        let got = refs_like(&img, &ImageModels::default(), &refs, 10);
        assert_eq!(got.iter().map(|m| m.ref_id).collect::<Vec<_>>(), vec![10, 11]);
    }

    #[test]
    fn tells_models_apart() {
        let side = Sidecar { version_id: 7, sha256: "00ff".repeat(16), ..Default::default() };
        let k = ModelKey::new("loras/Anima/Rain_Style-v1.safetensors", Some(&side));
        assert_eq!(k.stem, "Rain_Style-v1");
        assert!(k.same_as(&res("LORA", "x", Some(7), None)));
        assert!(!k.same_as(&res("LORA", "Rain_Style-v1", Some(8), None)), "版の id が違えば、名前が同じでも違う");
        assert!(k.same_as(&res("LORA", "", None, Some("00FF00FF00"))));
        assert!(k.same_as(&res("LORA", "rain style v1", None, None)));
        assert!(!k.same_as(&res("LORA", "rain style v2", None, None)));
        assert!(!ModelKey::new("", None).same_as(&res("LORA", "", None, None)));
    }
}
