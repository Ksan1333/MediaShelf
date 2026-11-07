//! 品質ゲート。生成した画像を「焼き上がり / ひび割れ / 素焼き」に振り分ける。
//!
//! - ひび割れ: 破綻（真っ黒・ノイズだけの画像、破綻スコア超過、部位チェック不合格）
//! - 素焼き: 指示が通りきっていない（タグ一致率不足、重要タグの欠落）
//!
//! 判定材料（タガーの結果や破綻スコア）は外から渡す。ここでは判断だけを行う。

use serde::{Deserialize, Serialize};

use crate::prompt::{BaseModel, normalize_tag, split_tags};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct GateConfig {
    /// タグ一致率の下限（0〜1）
    pub min_match_rate: f32,
    /// タガーの確信度がこれ以上なら「検出された」とみなす
    pub tag_confidence: f32,
    /// 破綻スコアの上限（0〜1、高いほど破綻）
    pub max_broken_score: f32,
    /// 輝度の標準偏差がこれ未満なら、真っ黒・真っ白などの画像とみなす
    pub min_luminance_std: f32,
}

impl Default for GateConfig {
    fn default() -> Self {
        Self {
            min_match_rate: 0.6,
            tag_confidence: 0.35,
            max_broken_score: 0.4,
            min_luminance_std: 4.0,
        }
    }
}

impl GateConfig {
    pub fn strict() -> Self {
        Self {
            min_match_rate: 0.7,
            max_broken_score: 0.3,
            ..Self::default()
        }
    }
    pub fn lenient() -> Self {
        Self {
            min_match_rate: 0.5,
            max_broken_score: 0.55,
            ..Self::default()
        }
    }
}

/// 判定材料。手に入らないものは None のままでよい（そのチェックは飛ばす）。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Evidence {
    pub luminance_std: Option<f32>,
    /// タガーが推定した (タグ, 確信度)
    pub detected_tags: Option<Vec<(String, f32)>>,
    pub broken_score: Option<f32>,
    /// 部位チェックで不合格になった理由（例: 「顔の検出信頼度が低い」）
    pub part_failures: Vec<String>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum Reason {
    Blank {
        luminance_std: f32,
    },
    BrokenScore {
        score: f32,
        max: f32,
    },
    PartCheck {
        detail: String,
    },
    KeyTagMissing {
        tag: String,
    },
    LowMatch {
        rate: f32,
        min: f32,
    },
    /// ComfyUI での生成自体が失敗した（メモリ不足など）
    Failed {
        detail: String,
    },
}

impl Reason {
    pub fn label(&self) -> String {
        match self {
            Reason::Blank { .. } => "真っ黒・単色に近い画像".into(),
            Reason::BrokenScore { score, max } => format!("破綻スコア {score:.2}（上限 {max:.2}）"),
            Reason::PartCheck { detail } => detail.clone(),
            Reason::KeyTagMissing { tag } => format!("重要タグ「{tag}」が見つからない"),
            Reason::LowMatch { rate, min } => {
                format!(
                    "タグ一致率 {:.0}%（基準 {:.0}%）",
                    rate * 100.0,
                    min * 100.0
                )
            }
            Reason::Failed { detail } => format!("生成に失敗: {detail}"),
        }
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(tag = "verdict", rename_all = "snake_case")]
pub enum Verdict {
    /// 焼き上がり（採用）
    Fired { match_rate: Option<f32> },
    /// ひび割れ（破綻で棄却）
    Cracked { reasons: Vec<Reason> },
    /// 素焼き（指示不足で棄却）
    Bisque { reasons: Vec<Reason> },
}

impl Verdict {
    pub fn accepted(&self) -> bool {
        matches!(self, Verdict::Fired { .. })
    }
}

/// 一致率の計算から外すタグ（品質タグはタガーが推定しない）。
fn is_ignored(tag: &str) -> bool {
    [BaseModel::Pony, BaseModel::Illustrious, BaseModel::Sdxl]
        .iter()
        .flat_map(|b| b.quality_tags())
        .any(|q| normalize_tag(q) == tag)
}

/// プロンプトのタグのうち、画像から検出された割合。比べられるタグがなければ None。
pub fn tag_match_rate(prompt: &str, detected: &[(String, f32)], confidence: f32) -> Option<f32> {
    let wanted: Vec<String> = split_tags(prompt)
        .into_iter()
        .filter(|t| !is_ignored(t))
        .collect();
    if wanted.is_empty() {
        return None;
    }
    let found: Vec<String> = detected
        .iter()
        .filter(|(_, c)| *c >= confidence)
        .map(|(t, _)| normalize_tag(t))
        .collect();
    let hit = wanted.iter().filter(|t| found.contains(t)).count();
    Some(hit as f32 / wanted.len() as f32)
}

/// 画素の輝度の標準偏差。`channels` は 1（グレー）、2（グレー+α）、3（RGB）、4（RGBA）。
pub fn luminance_std(pixels: &[u8], channels: usize) -> f32 {
    if channels == 0 || pixels.len() < channels {
        return 0.0;
    }
    let lum: Vec<f32> = pixels
        .chunks_exact(channels)
        .map(|p| {
            if channels >= 3 {
                0.299 * p[0] as f32 + 0.587 * p[1] as f32 + 0.114 * p[2] as f32
            } else {
                p[0] as f32
            }
        })
        .collect();
    let n = lum.len() as f32;
    let mean = lum.iter().sum::<f32>() / n;
    (lum.iter().map(|l| (l - mean).powi(2)).sum::<f32>() / n).sqrt()
}

/// PNG を復号して輝度の標準偏差を求める（技術チェック用）。読めなければ None。
pub fn png_luminance_std(bytes: &[u8]) -> Option<f32> {
    let mut decoder = png::Decoder::new(bytes);
    decoder.set_transformations(png::Transformations::EXPAND | png::Transformations::STRIP_16);
    let mut reader = decoder.read_info().ok()?;
    let mut buf = vec![0; reader.output_buffer_size()];
    let info = reader.next_frame(&mut buf).ok()?;
    let channels = match info.color_type {
        png::ColorType::Grayscale => 1,
        png::ColorType::GrayscaleAlpha => 2,
        png::ColorType::Rgb => 3,
        png::ColorType::Rgba => 4,
        png::ColorType::Indexed => return None, // EXPAND で RGB(A) になるため通常は来ない
    };
    Some(luminance_std(&buf[..info.buffer_size()], channels))
}

/// 判定結果の種類を保存用の文字列にする。
pub fn verdict_kind(v: &Verdict) -> &'static str {
    match v {
        Verdict::Fired { .. } => "fired",
        Verdict::Cracked { .. } => "cracked",
        Verdict::Bisque { .. } => "bisque",
    }
}

/// 判定理由を画面に出す文言の一覧にする。
pub fn verdict_reasons(v: &Verdict) -> Vec<String> {
    match v {
        Verdict::Fired { .. } => Vec::new(),
        Verdict::Cracked { reasons } | Verdict::Bisque { reasons } => {
            reasons.iter().map(Reason::label).collect()
        }
    }
}

/// 判定する。ひび割れ（破綻）を素焼き（指示不足）より優先する。
pub fn evaluate(prompt: &str, key_tags: &[String], ev: &Evidence, cfg: &GateConfig) -> Verdict {
    let mut cracked = Vec::new();
    if let Some(std) = ev.luminance_std {
        if std < cfg.min_luminance_std {
            cracked.push(Reason::Blank { luminance_std: std });
        }
    }
    if let Some(score) = ev.broken_score {
        if score > cfg.max_broken_score {
            cracked.push(Reason::BrokenScore {
                score,
                max: cfg.max_broken_score,
            });
        }
    }
    cracked.extend(
        ev.part_failures
            .iter()
            .map(|d| Reason::PartCheck { detail: d.clone() }),
    );
    if !cracked.is_empty() {
        return Verdict::Cracked { reasons: cracked };
    }

    let mut bisque = Vec::new();
    let mut rate = None;
    if let Some(detected) = &ev.detected_tags {
        let found: Vec<String> = detected
            .iter()
            .filter(|(_, c)| *c >= cfg.tag_confidence)
            .map(|(t, _)| normalize_tag(t))
            .collect();
        for key in key_tags {
            let k = normalize_tag(key);
            if !found.contains(&k) {
                bisque.push(Reason::KeyTagMissing { tag: key.clone() });
            }
        }
        rate = tag_match_rate(prompt, detected, cfg.tag_confidence);
        if let Some(r) = rate {
            if r < cfg.min_match_rate {
                bisque.push(Reason::LowMatch {
                    rate: r,
                    min: cfg.min_match_rate,
                });
            }
        }
    }
    if !bisque.is_empty() {
        return Verdict::Bisque { reasons: bisque };
    }
    Verdict::Fired { match_rate: rate }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tags(list: &[(&str, f32)]) -> Option<Vec<(String, f32)>> {
        Some(list.iter().map(|(t, c)| (t.to_string(), *c)).collect())
    }

    const PROMPT: &str = "masterpiece, best quality, 1girl, umbrella, rain, night, train_station";

    #[test]
    fn match_rate_ignores_quality_tags_and_low_confidence() {
        let detected = tags(&[
            ("1girl", 0.9),
            ("umbrella", 0.8),
            ("rain", 0.2),
            ("night", 0.6),
        ])
        .unwrap();
        // 対象は 1girl, umbrella, rain, night, train station の5つ。rain は確信度不足
        assert_eq!(tag_match_rate(PROMPT, &detected, 0.35), Some(3.0 / 5.0));
        assert_eq!(
            tag_match_rate("masterpiece, best quality", &detected, 0.35),
            None
        );
    }

    #[test]
    fn good_image_is_fired() {
        let ev = Evidence {
            luminance_std: Some(52.0),
            detected_tags: tags(&[
                ("1girl", 0.9),
                ("umbrella", 0.8),
                ("rain", 0.7),
                ("night", 0.6),
            ]),
            broken_score: Some(0.12),
            ..Default::default()
        };
        let v = evaluate(PROMPT, &[], &ev, &GateConfig::default());
        assert!(v.accepted());
        assert_eq!(
            v,
            Verdict::Fired {
                match_rate: Some(0.8)
            }
        );
    }

    #[test]
    fn blank_or_broken_image_is_cracked_even_if_tags_match() {
        let ev = Evidence {
            luminance_std: Some(1.0),
            detected_tags: tags(&[("1girl", 0.9)]),
            broken_score: Some(0.7),
            ..Default::default()
        };
        let Verdict::Cracked { reasons } = evaluate(PROMPT, &[], &ev, &GateConfig::default())
        else {
            panic!("ひび割れになるはず")
        };
        assert_eq!(reasons.len(), 2);
        assert!(reasons[0].label().contains("真っ黒"));
    }

    #[test]
    fn missing_key_tag_or_low_match_is_bisque() {
        let ev = Evidence {
            detected_tags: tags(&[("1girl", 0.9), ("rain", 0.8)]),
            ..Default::default()
        };
        let Verdict::Bisque { reasons } = evaluate(
            PROMPT,
            &["umbrella".to_string()],
            &ev,
            &GateConfig::default(),
        ) else {
            panic!("素焼きになるはず")
        };
        assert_eq!(
            reasons[0],
            Reason::KeyTagMissing {
                tag: "umbrella".into()
            }
        );
        assert!(matches!(reasons[1], Reason::LowMatch { .. }));
    }

    #[test]
    fn missing_evidence_skips_checks() {
        assert_eq!(
            evaluate(PROMPT, &[], &Evidence::default(), &GateConfig::default()),
            Verdict::Fired { match_rate: None }
        );
    }

    #[test]
    fn part_failures_crack() {
        let ev = Evidence {
            part_failures: vec!["顔の検出信頼度が低い".into()],
            ..Default::default()
        };
        assert!(matches!(
            evaluate(PROMPT, &[], &ev, &GateConfig::default()),
            Verdict::Cracked { .. }
        ));
    }

    #[test]
    fn luminance_std_detects_flat_images() {
        let black = vec![0u8; 4 * 100];
        assert_eq!(luminance_std(&black, 4), 0.0);
        let stripes: Vec<u8> = (0..100)
            .flat_map(|i| {
                if i % 2 == 0 {
                    [0, 0, 0]
                } else {
                    [255, 255, 255]
                }
            })
            .collect();
        assert!(luminance_std(&stripes, 3) > 100.0);
    }

    fn encode_png(width: u32, height: u32, color: png::ColorType, data: &[u8]) -> Vec<u8> {
        let mut out = Vec::new();
        {
            let mut enc = png::Encoder::new(&mut out, width, height);
            enc.set_color(color);
            enc.set_depth(png::BitDepth::Eight);
            enc.write_header().unwrap().write_image_data(data).unwrap();
        }
        out
    }

    #[test]
    fn png_luminance_detects_black_and_textured_images() {
        let black = encode_png(8, 8, png::ColorType::Rgb, &[0u8; 8 * 8 * 3]);
        assert_eq!(png_luminance_std(&black), Some(0.0));
        let checker: Vec<u8> = (0..64)
            .map(|i| if (i / 8 + i % 8) % 2 == 0 { 0 } else { 255 })
            .collect();
        let gray = encode_png(8, 8, png::ColorType::Grayscale, &checker);
        assert!(png_luminance_std(&gray).unwrap() > 100.0);
        assert_eq!(png_luminance_std(b"not a png"), None);

        let ev = Evidence {
            luminance_std: png_luminance_std(&black),
            ..Default::default()
        };
        let v = evaluate("1girl", &[], &ev, &GateConfig::default());
        assert_eq!(verdict_kind(&v), "cracked");
        assert_eq!(
            verdict_reasons(&v),
            vec!["真っ黒・単色に近い画像".to_string()]
        );
    }

    #[test]
    fn presets_order() {
        assert!(GateConfig::strict().min_match_rate > GateConfig::default().min_match_rate);
        assert!(GateConfig::lenient().max_broken_score > GateConfig::default().max_broken_score);
    }
}
