//! モデル・設定の自動選択。
//!
//! 次の順に手がかりを重ねて、焼成の設定を提案する。後のものほど優先する。
//! 1. ベースモデルごとの定番の設定
//! 2. モデル名の手がかり（Lightning / Turbo / Hyper / LCM などの少ステップ向けモデル）
//! 3. 自分の記録: 同じモデルで★の高い画像に多かった設定（3枚以上あるとき）
//!
//! ベースモデル自体も、Civitai の付随情報（チェックポイントの baseModel）から推測する。

use serde::{Deserialize, Serialize};

use crate::{
    prompt::{BaseModel, Orientation},
    trend::TrendRow,
};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AutoInput {
    pub base_model: BaseModel,
    pub orientation: Orientation,
    /// 選んでいるチェックポイントのファイル名（空でもよい）
    #[serde(default)]
    pub checkpoint: String,
    /// チェックポイントの付随情報にあるベースモデル（例: "Illustrious"）
    #[serde(default)]
    pub checkpoint_base: Option<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Recommendation {
    pub base_model: BaseModel,
    pub width: u32,
    pub height: u32,
    pub steps: u32,
    pub cfg: f32,
    pub sampler: String,
    pub scheduler: String,
    /// なぜその設定にしたか（画面に出す）
    pub reasons: Vec<String>,
}

/// ★がこれ以上の画像を「自分の記録」として使う。
pub const LIKED: u8 = 4;
/// 自分の記録を使うのに必要な枚数。
pub const MIN_LIKED: usize = 3;

/// Civitai の baseModel の文字列を、Kiln のベースモデルに読み替える。
pub fn base_from_civitai(s: &str) -> Option<BaseModel> {
    let t = s.to_ascii_lowercase();
    if let Some(b) = crate::parts::family_named(s).and_then(|f| f.base) {
        Some(b)
    } else if t.contains("pony") {
        Some(BaseModel::Pony)
    } else if t.contains("illustrious") || t.contains("noobai") {
        Some(BaseModel::Illustrious)
    } else if t.contains("flux") {
        Some(BaseModel::Flux)
    } else if t.contains("sdxl") || t.contains("sd xl") {
        Some(BaseModel::Sdxl)
    } else if t.contains("1.5") || t.contains("sd 1") {
        Some(BaseModel::Sd15)
    } else {
        None
    }
}

/// ベースモデルごとの定番: (ステップ数, CFG, サンプラー, スケジューラー)
fn defaults(base: BaseModel) -> (u32, f32, &'static str, &'static str) {
    match base {
        BaseModel::Sd15 => (25, 7.0, "dpmpp_2m", "karras"),
        BaseModel::Sdxl => (30, 6.0, "dpmpp_2m", "karras"),
        BaseModel::Pony => (25, 7.0, "euler_ancestral", "normal"),
        BaseModel::Illustrious => (28, 5.5, "euler_ancestral", "normal"),
        BaseModel::Flux => (20, 1.0, "euler", "simple"),
        // 公式の ComfyUI のワークフローの値（image_z_image_turbo・image_qwen_image_2_1_t2i。2026-12-19）
        BaseModel::ZImage => (8, 1.0, "res_multistep", "simple"),
        BaseModel::QwenImage => (25, 1.0, "euler", "simple"),
    }
}

/// モデル名から、少ステップ向けのモデルかを読み取る: (ステップ数, CFG, サンプラー, スケジューラー, 理由)
fn name_hint(base: BaseModel, checkpoint: &str) -> Option<(u32, f32, &'static str, &'static str, &'static str)> {
    let n = checkpoint.to_ascii_lowercase();
    // Z-Image は、もともと少ステップ（Turbo）の値。SDXL の Turbo の値を当てない
    if base == BaseModel::ZImage {
        return None;
    }
    if base == BaseModel::QwenImage {
        return n.contains("turbo").then_some((8, 1.0, "euler", "simple", "Qwen-Image-2.1 の Turbo なので、公式の 8 ステップにしました"));
    }
    if n.contains("lcm") {
        Some((
            8,
            1.5,
            "lcm",
            "sgm_uniform",
            "モデル名に LCM とあるため、少ステップ・低 CFG にしました",
        ))
    } else if n.contains("lightning") {
        Some((
            8,
            2.0,
            "euler",
            "sgm_uniform",
            "モデル名に Lightning とあるため、少ステップ・低 CFG にしました",
        ))
    } else if n.contains("hyper") {
        Some((
            8,
            2.0,
            "euler",
            "sgm_uniform",
            "モデル名に Hyper とあるため、少ステップ・低 CFG にしました",
        ))
    } else if n.contains("turbo") {
        Some((
            6,
            2.0,
            "euler_ancestral",
            "normal",
            "モデル名に Turbo とあるため、少ステップ・低 CFG にしました",
        ))
    } else if n.contains("dmd") {
        Some((
            8,
            1.0,
            "lcm",
            "normal",
            "モデル名に DMD とあるため、少ステップ・CFG 1 にしました",
        ))
    } else {
        None
    }
}

fn median(mut v: Vec<f32>) -> Option<f32> {
    if v.is_empty() {
        return None;
    }
    v.sort_by(|a, b| a.total_cmp(b));
    let n = v.len();
    Some(if n % 2 == 1 {
        v[n / 2]
    } else {
        (v[n / 2 - 1] + v[n / 2]) / 2.0
    })
}

fn most<'a>(items: impl Iterator<Item = &'a str>) -> Option<String> {
    let mut counts: Vec<(&str, usize)> = Vec::new();
    for i in items {
        match counts.iter_mut().find(|(k, _)| *k == i) {
            Some(c) => c.1 += 1,
            None => counts.push((i, 1)),
        }
    }
    // 同数なら先に出てきた方
    counts
        .iter()
        .fold(None::<(&str, usize)>, |best, &(k, c)| match best {
            Some((_, bc)) if bc >= c => best,
            _ => Some((k, c)),
        })
        .map(|(k, _)| k.to_string())
}

/// 設定を提案する。`history` は傾向分析と同じ画像の記録。
pub fn recommend(input: &AutoInput, history: &[TrendRow]) -> Recommendation {
    let mut reasons = Vec::new();
    let mut base = input.base_model;
    if let Some(b) = input.checkpoint_base.as_deref().and_then(base_from_civitai) {
        if b != base {
            reasons.push(format!(
                "モデルの付随情報（{}）に合わせてベースモデルを変えました",
                input.checkpoint_base.as_deref().unwrap_or("")
            ));
            base = b;
        }
    }
    let (w, h) = base.resolution(input.orientation);
    let (mut steps, mut cfg, sampler, scheduler) = defaults(base);
    let (mut sampler, mut scheduler) = (sampler.to_string(), scheduler.to_string());
    reasons.push("ベースモデルの定番の設定から始めました".to_string());

    if let Some((s, c, sa, sc, why)) = name_hint(base, &input.checkpoint) {
        (steps, cfg, sampler, scheduler) = (s, c, sa.into(), sc.into());
        reasons.push(why.to_string());
    }

    let liked: Vec<&TrendRow> = history
        .iter()
        .filter(|r| {
            r.rating >= LIKED
                && !input.checkpoint.is_empty()
                && r.checkpoint.as_deref() == Some(input.checkpoint.as_str())
        })
        .collect();
    if liked.len() >= MIN_LIKED {
        if let Some(s) = median(
            liked
                .iter()
                .filter_map(|r| r.steps.map(|s| s as f32))
                .collect(),
        ) {
            steps = s.round() as u32;
        }
        if let Some(c) = median(liked.iter().filter_map(|r| r.cfg).collect()) {
            cfg = (c * 2.0).round() / 2.0;
        }
        if let Some(s) = most(liked.iter().filter_map(|r| r.sampler.as_deref())) {
            sampler = s;
        }
        if let Some(s) = most(liked.iter().filter_map(|r| r.scheduler.as_deref())) {
            scheduler = s;
        }
        reasons.push(format!(
            "このモデルで★{LIKED}以上を付けた {} 枚に多かった設定を使いました",
            liked.len()
        ));
    } else if !input.checkpoint.is_empty() {
        reasons.push(format!("このモデルで★{LIKED}以上の画像が {MIN_LIKED} 枚たまると、自分の好みに合わせます（今 {} 枚）", liked.len()));
    }

    Recommendation {
        base_model: base,
        width: w,
        height: h,
        steps,
        cfg,
        sampler,
        scheduler,
        reasons,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn input(base: BaseModel, ckpt: &str) -> AutoInput {
        AutoInput {
            base_model: base,
            orientation: Orientation::Portrait,
            checkpoint: ckpt.into(),
            checkpoint_base: None,
        }
    }

    fn liked(ckpt: &str, steps: u32, cfg: f32, sampler: &str) -> TrendRow {
        TrendRow {
            rating: 5,
            checkpoint: Some(ckpt.into()),
            steps: Some(steps),
            cfg: Some(cfg),
            sampler: Some(sampler.into()),
            scheduler: Some("karras".into()),
            ..Default::default()
        }
    }

    #[test]
    fn maps_civitai_base_models() {
        assert_eq!(base_from_civitai("Pony"), Some(BaseModel::Pony));
        assert_eq!(
            base_from_civitai("Illustrious"),
            Some(BaseModel::Illustrious)
        );
        assert_eq!(base_from_civitai("NoobAI"), Some(BaseModel::Illustrious));
        assert_eq!(base_from_civitai("SDXL 1.0"), Some(BaseModel::Sdxl));
        assert_eq!(base_from_civitai("Flux.1 D"), Some(BaseModel::Flux));
        assert_eq!(base_from_civitai("SD 1.5"), Some(BaseModel::Sd15));
        assert_eq!(base_from_civitai("Other"), None);
    }

    #[test]
    fn starts_from_base_model_defaults() {
        let r = recommend(&input(BaseModel::Flux, ""), &[]);
        assert_eq!(
            (r.steps, r.cfg, r.sampler.as_str(), r.scheduler.as_str()),
            (20, 1.0, "euler", "simple")
        );
        let r = recommend(&input(BaseModel::Sd15, ""), &[]);
        assert_eq!((r.width, r.height), (512, 768));
    }

    /// 公式の ComfyUI のワークフローの値（2026-12-19 に写した。変えるときは公式を見てから）。
    #[test]
    fn z_image_and_qwen_image_use_the_official_values() {
        let of = |base: &str, file: &str| {
            let mut i = input(BaseModel::Illustrious, file);
            i.checkpoint_base = Some(base.into());
            let r = recommend(&i, &[]);
            (r.base_model, r.steps, r.cfg, r.sampler, r.scheduler)
        };
        assert_eq!(of("ZImageTurbo", "z-image-turbo-fp8-aio.safetensors"), (BaseModel::ZImage, 8, 1.0, "res_multistep".into(), "simple".into()));
        assert_eq!(of("Qwen-Image-2.1", "qwen_image_2.1_int8_convrot.safetensors"), (BaseModel::QwenImage, 25, 1.0, "euler".into(), "simple".into()));
        assert_eq!(of("Qwen-Image-2.1", "qwen_image_2.1_turbo_int8_convrot.safetensors"), (BaseModel::QwenImage, 8, 1.0, "euler".into(), "simple".into()));
    }

    #[test]
    fn follows_checkpoint_metadata_and_name() {
        let mut i = input(BaseModel::Sdxl, "waiNSFWIllustrious_v140.safetensors");
        i.checkpoint_base = Some("Illustrious".into());
        let r = recommend(&i, &[]);
        assert_eq!(r.base_model, BaseModel::Illustrious);
        assert_eq!(r.cfg, 5.5);

        let r = recommend(
            &input(BaseModel::Sdxl, "juggernautXL_lightning.safetensors"),
            &[],
        );
        assert_eq!((r.steps, r.cfg), (8, 2.0));
        assert!(r.reasons.iter().any(|x| x.contains("Lightning")));
    }

    #[test]
    fn prefers_own_liked_history_for_the_same_checkpoint() {
        let ckpt = "a.safetensors";
        let mut hist = vec![
            liked(ckpt, 30, 6.0, "dpmpp_2m"),
            liked(ckpt, 34, 6.5, "dpmpp_2m"),
            liked(ckpt, 26, 5.0, "euler"),
        ];
        hist.push(liked("other.safetensors", 60, 12.0, "ddim"));
        hist.push(TrendRow {
            rating: 2,
            ..liked(ckpt, 99, 20.0, "ddim")
        });
        let r = recommend(&input(BaseModel::Illustrious, ckpt), &hist);
        assert_eq!(
            (r.steps, r.cfg, r.sampler.as_str(), r.scheduler.as_str()),
            (30, 6.0, "dpmpp_2m", "karras")
        );
        assert!(r.reasons.last().unwrap().contains("3 枚"));

        let r = recommend(&input(BaseModel::Illustrious, ckpt), &hist[..2]);
        assert_eq!(r.steps, 28, "2枚では定番のまま");
        assert!(r.reasons.last().unwrap().contains("今 2 枚"));
    }
}
