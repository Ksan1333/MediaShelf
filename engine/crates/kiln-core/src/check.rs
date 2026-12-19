//! 焼成前の設定チェック。焼いてから失敗に気づくより先に、よくある設定ミスを知らせる。

use serde::{Deserialize, Serialize};

use crate::prompt::{BaseModel, split_tags};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Level {
    /// 動くが、品質が落ちる可能性がある
    Info,
    /// 失敗や破綻の可能性が高い
    Warn,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Warning {
    pub level: Level,
    pub message: String,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LoraInfo {
    pub name: String,
    /// 付随情報のベースモデル（例: "Illustrious"）。分からなければ None
    pub base_model: Option<String>,
    pub trigger_words: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PreflightInput {
    pub base_model: BaseModel,
    /// チェックポイントの付随情報のベースモデル。分からなければ None（選択中のベースモデルを使う）
    pub checkpoint_base: Option<String>,
    pub positive: String,
    pub width: u32,
    pub height: u32,
    pub steps: u32,
    pub cfg: f32,
    pub loras: Vec<LoraInfo>,
}

/// 系統（アーキテクチャ）。同じ系統なら一応動く。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum Family {
    Sd15,
    Sdxl,
    Flux,
    /// Anima（SDXL 系とは中の作りが別。LoRA は Anima 用のものしか効かない）
    Anima,
    ZImage,
    QwenImage21,
}

/// Civitai のベースモデル名や Kiln のベースモデルを (系統, 細かい種類) にする。
fn classify(name: &str) -> Option<(Family, &'static str)> {
    let n = name.to_ascii_lowercase();
    // 「Anima」は 1 語で見る（「Animagine」などは SDXL 系なので含めない）
    let anima = n
        .split(|c: char| !c.is_ascii_alphanumeric())
        .any(|w| w == "anima");
    let known = crate::parts::family_named(name).and_then(|f| f.base);
    if anima {
        Some((Family::Anima, "anima"))
    } else if known == Some(BaseModel::ZImage) || n == "z_image" {
        Some((Family::ZImage, "Z-Image"))
    } else if known == Some(BaseModel::QwenImage) || n == "qwen_image" {
        Some((Family::QwenImage21, "Qwen-Image-2.1"))
    } else if n.contains("illustrious") || n.contains("noobai") {
        Some((Family::Sdxl, "illustrious"))
    } else if n.contains("pony") {
        Some((Family::Sdxl, "pony"))
    } else if n.contains("sdxl") || n == "sdxl" {
        Some((Family::Sdxl, "sdxl"))
    } else if n.contains("flux") {
        Some((Family::Flux, "flux"))
    } else if n.contains("sd 1.5") || n.contains("sd1.5") || n == "sd15" {
        Some((Family::Sd15, "sd15"))
    } else {
        None
    }
}

fn base_name(b: BaseModel) -> &'static str {
    match b {
        BaseModel::Sd15 => "sd15",
        BaseModel::Sdxl => "sdxl",
        BaseModel::Pony => "pony",
        BaseModel::Illustrious => "illustrious",
        BaseModel::Flux => "flux",
        BaseModel::ZImage => "z_image",
        BaseModel::QwenImage => "qwen_image",
    }
}

pub fn preflight(i: &PreflightInput) -> Vec<Warning> {
    let mut out = Vec::new();
    let mut warn = |level: Level, message: String| out.push(Warning { level, message });

    if i.positive.trim().is_empty() {
        warn(Level::Warn, "本文が空です".into());
    }

    // 解像度: 学習時の画素数から大きく外れると、構図が崩れたり人物が増えたりしやすい
    let (ideal, label) = if i.base_model == BaseModel::Sd15 {
        (512.0 * 512.0, "512×512")
    } else {
        (1024.0 * 1024.0, "1024×1024")
    };
    let area = (i.width as f64) * (i.height as f64);
    if area > ideal * 1.6 {
        warn(
            Level::Warn,
            format!(
                "解像度 {}×{} は大きすぎます（{label} 前後の画素数が目安）。人物が増えるなどの破綻が起きやすくなります",
                i.width, i.height
            ),
        );
    } else if area < ideal * 0.55 {
        warn(
            Level::Info,
            format!(
                "解像度 {}×{} は小さめです（{label} 前後の画素数が目安）。細部が崩れやすくなります",
                i.width, i.height
            ),
        );
    }
    if i.width % 8 != 0 || i.height % 8 != 0 {
        warn(Level::Warn, "幅と高さは 8 の倍数にしてください".into());
    }

    // ステップ数と CFG
    // Z-Image と Qwen-Image-2.1 は、少ないステップ・CFG 1 が公式の値
    let few_steps = matches!(i.base_model, BaseModel::ZImage | BaseModel::QwenImage);
    if i.steps < if few_steps { 4 } else { 12 } {
        warn(
            Level::Warn,
            format!("ステップ数 {} は少なすぎます（{} が目安）", i.steps, if few_steps { "8 以上" } else { "20〜35" }),
        );
    } else if i.steps > 80 {
        warn(
            Level::Info,
            format!(
                "ステップ数 {} は多めです。時間のわりに品質はあまり上がりません",
                i.steps
            ),
        );
    }
    if few_steps {
        if i.cfg > 2.0 && i.base_model == BaseModel::ZImage {
            warn(Level::Warn, format!("Z-Image では CFG は 1 にします（今は {}）", i.cfg));
        }
    } else if i.base_model == BaseModel::Flux {
        if i.cfg > 2.0 {
            warn(
                Level::Warn,
                format!("Flux 系では CFG は 1 前後にします（今は {}）", i.cfg),
            );
        }
    } else if i.cfg < 3.0 {
        warn(
            Level::Info,
            format!(
                "CFG {} は低めです。指示が効きにくくなります（4〜8 が目安）",
                i.cfg
            ),
        );
    } else if i.cfg > 12.0 {
        warn(
            Level::Warn,
            format!(
                "CFG {} は高すぎます。色が焼けたり破綻しやすくなります（4〜8 が目安）",
                i.cfg
            ),
        );
    }

    // LoRA とモデルの系統
    let ckpt = i
        .checkpoint_base
        .as_deref()
        .and_then(classify)
        .or_else(|| classify(base_name(i.base_model)));
    let body = i.positive.to_lowercase();
    let body_tags = split_tags(&i.positive);
    for l in &i.loras {
        if let (Some((cf, ck)), Some((lf, lk))) = (ckpt, l.base_model.as_deref().and_then(classify))
        {
            if cf != lf && (cf == Family::Anima || lf == Family::Anima) {
                // Anima と SDXL 系などは中の作りが別で、LoRA の重みが読み込まれない（エラーにならず、効かないだけ）
                warn(
                    Level::Warn,
                    format!(
                        "LoRA「{}」は {} 向けで、モデル（{}）と系統が違います。Anima と SDXL 系などは中の作りが別なので、この LoRA は読み込まれず効きません（エラーにはならず、LoRA なしと同じ絵になります）。{}",
                        l.name,
                        l.base_model.as_deref().unwrap_or(""),
                        if cf == Family::Anima { "Anima" } else { ck },
                        if cf == Family::Anima {
                            "ベースモデルが「Anima」の LoRA を使ってください"
                        } else {
                            "Anima のモデルで使ってください"
                        }
                    ),
                );
            } else if cf != lf {
                warn(
                    Level::Warn,
                    format!(
                        "LoRA「{}」は {} 向けで、モデル（{}）と系統が違います。効かないか、生成に失敗する可能性が高いです",
                        l.name,
                        l.base_model.as_deref().unwrap_or(""),
                        ck
                    ),
                );
            } else if ck != lk {
                warn(
                    Level::Info,
                    format!(
                        "LoRA「{}」は {} 向けです。モデル（{ck}）でも動きますが、効きが弱いことがあります",
                        l.name,
                        l.base_model.as_deref().unwrap_or("")
                    ),
                );
            }
        }
        let missing: Vec<&String> = l
            .trigger_words
            .iter()
            .filter(|w| !w.trim().is_empty() && !body.contains(&w.to_lowercase()))
            .collect();
        if !missing.is_empty() {
            warn(
                Level::Warn,
                format!(
                    "LoRA「{}」のトリガー語が本文にありません: {}",
                    l.name,
                    missing
                        .iter()
                        .map(|s| s.as_str())
                        .collect::<Vec<_>>()
                        .join(", ")
                ),
            );
        }
    }

    if body_tags.len() > 60 {
        warn(
            Level::Info,
            format!(
                "タグが {} 個あります。多すぎると後ろのタグが効きにくくなります",
                body_tags.len()
            ),
        );
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn input() -> PreflightInput {
        PreflightInput {
            base_model: BaseModel::Illustrious,
            checkpoint_base: None,
            positive: "masterpiece, 1girl, rain".into(),
            width: 832,
            height: 1216,
            steps: 28,
            cfg: 5.5,
            loras: vec![],
        }
    }

    #[test]
    fn good_settings_have_no_warnings() {
        assert!(preflight(&input()).is_empty());
    }

    #[test]
    fn flags_resolution_steps_and_cfg() {
        let w = preflight(&PreflightInput {
            width: 1536,
            height: 1536,
            steps: 8,
            cfg: 15.0,
            ..input()
        });
        assert_eq!(w.len(), 3);
        assert!(w.iter().all(|x| x.level == Level::Warn));
        let sd15 = preflight(&PreflightInput {
            base_model: BaseModel::Sd15,
            width: 512,
            height: 768,
            ..input()
        });
        assert!(sd15.is_empty());
        let odd = preflight(&PreflightInput {
            width: 830,
            ..input()
        });
        assert!(odd.iter().any(|x| x.message.contains("8 の倍数")));
        let flux = preflight(&PreflightInput {
            base_model: BaseModel::Flux,
            cfg: 5.0,
            ..input()
        });
        assert!(flux[0].message.contains("Flux"));
    }

    #[test]
    fn the_official_values_of_the_new_models_have_no_warnings() {
        for (base_model, steps) in [(BaseModel::ZImage, 8), (BaseModel::QwenImage, 25), (BaseModel::QwenImage, 8)] {
            let w = preflight(&PreflightInput { base_model, steps, cfg: 1.0, positive: "A photo of a rainy street at night.".into(), ..input() });
            assert!(w.is_empty(), "{base_model:?}: {:?}", w.iter().map(|x| &x.message).collect::<Vec<_>>());
        }
        let w = preflight(&PreflightInput { base_model: BaseModel::ZImage, steps: 8, cfg: 5.0, positive: "A photo.".into(), ..input() });
        assert!(w[0].message.contains("CFG は 1"));
    }

    #[test]
    fn flags_lora_family_and_trigger_words() {
        let lora = |base: &str, words: &[&str]| LoraInfo {
            name: "x".into(),
            base_model: Some(base.into()),
            trigger_words: words.iter().map(|s| s.to_string()).collect(),
        };
        // 系統が違う（SD 1.5 の LoRA を SDXL 系のモデルに）
        let w = preflight(&PreflightInput {
            loras: vec![lora("SD 1.5", &[])],
            ..input()
        });
        assert_eq!(w[0].level, Level::Warn);
        // 同じ SDXL 系だが種類が違う（Pony の LoRA を Illustrious に）
        let w = preflight(&PreflightInput {
            loras: vec![lora("Pony", &[])],
            ..input()
        });
        assert_eq!(w[0].level, Level::Info);
        // チェックポイントの付随情報があればそちらを優先
        let w = preflight(&PreflightInput {
            checkpoint_base: Some("Pony".into()),
            loras: vec![lora("Pony", &[])],
            ..input()
        });
        assert!(w.is_empty());
        // トリガー語の抜け
        let w = preflight(&PreflightInput {
            loras: vec![lora("Illustrious", &["rain light", "rain"])],
            ..input()
        });
        assert_eq!(w.len(), 1);
        assert!(w[0].message.contains("rain light") && !w[0].message.contains("rain light, rain"));
        // Anima のモデルに Illustrious の LoRA（とその逆）は、効かないと知らせる
        let w = preflight(&PreflightInput {
            checkpoint_base: Some("Anima".into()),
            loras: vec![lora("Illustrious", &[])],
            ..input()
        });
        assert_eq!(w[0].level, Level::Warn);
        assert!(w[0].message.contains("読み込まれず効きません") && w[0].message.contains("「Anima」の LoRA"));
        let w = preflight(&PreflightInput {
            loras: vec![lora("Anima", &[])],
            ..input()
        });
        assert_eq!(w[0].level, Level::Warn);
        assert!(w[0].message.contains("Anima のモデルで使ってください"));
        // Anima 同士は何も言わない
        let w = preflight(&PreflightInput {
            checkpoint_base: Some("Anima".into()),
            loras: vec![lora("Anima", &[])],
            ..input()
        });
        assert!(w.is_empty());
        // Animagine（SDXL 系）は Anima ではない
        assert_eq!(classify("Animagine XL").map(|c| c.1), None);
        assert_eq!(classify("Anima Preview").map(|c| c.1), Some("anima"));
    }

    #[test]
    fn empty_body_and_too_many_tags() {
        assert!(
            preflight(&PreflightInput {
                positive: " ".into(),
                ..input()
            })[0]
                .message
                .contains("空")
        );
        let many = (0..70)
            .map(|i| format!("tag{i}"))
            .collect::<Vec<_>>()
            .join(", ");
        assert!(
            preflight(&PreflightInput {
                positive: many,
                ..input()
            })[0]
                .message
                .contains("70")
        );
    }
}
