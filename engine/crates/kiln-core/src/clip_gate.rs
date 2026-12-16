//! ろくろの技術チェック（挽き上がり / へたり の判定）。
//!
//! 動画そのものは読み解かない（ffmpeg を入れない）。ComfyUI のグラフで抜いた見本のコマ（等間隔の PNG）と、
//! 元の画像だけを見る。どれも小さく縮めた灰色の画像にしてから比べる。
//!
//! 1. 一色: 見本のコマの輝度の標準偏差（中央値）が小さい
//! 2. 動いていない: となりの見本のコマの差が、すべて小さい
//! 3. ちらつき・崩れ: となりのコマで明るさが大きく跳ぶ、または差がほかの差の中央値より急に大きい
//! 4. 元の絵から離れた: 最初のコマと元の画像の差が大きい

use serde::{Deserialize, Serialize};

/// 判定のしきい値（差・明るさは 0〜1。1 が画素の最大の差）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ClipGateConfig {
    /// 輝度の標準偏差（0〜255）がこれ未満なら一色
    pub min_luminance_std: f32,
    /// となりの見本のコマの差の最大がこれ未満なら、動いていない
    pub still_max_diff: f32,
    /// となりの見本のコマで、平均の明るさがこれ以上跳んだらちらつき
    pub flicker_brightness_jump: f32,
    /// となりの差が、ほかの差の中央値のこの倍を超え、かつ [`Self::flicker_min_diff`] 以上ならちらつき・崩れ
    pub flicker_ratio: f32,
    pub flicker_min_diff: f32,
    /// 最初のコマと元の画像の差がこれ以上なら、元の絵から離れた
    pub drift_max_diff: f32,
}

impl Default for ClipGateConfig {
    fn default() -> Self {
        Self {
            min_luminance_std: 4.0,
            still_max_diff: 0.006,
            flicker_brightness_jump: 0.18,
            flicker_ratio: 5.0,
            flicker_min_diff: 0.12,
            drift_max_diff: 0.2,
        }
    }
}

/// 判定に使った数値（記録して、窯出しで理由と一緒に見せる）。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClipMetrics {
    /// 見本のコマの輝度の標準偏差の中央値（0〜255）
    pub luminance_std: f32,
    /// となりの見本のコマの差（0〜1）
    pub diffs: Vec<f32>,
    /// 見本のコマの平均の明るさ（0〜1）
    pub brightness: Vec<f32>,
    /// 最初のコマと元の画像の差（元の画像がなければ None）
    pub drift: Option<f32>,
}

/// へたりの理由。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum SlumpReason {
    Blank,
    Still,
    Flicker,
    Drift,
}

impl SlumpReason {
    pub fn label(self) -> &'static str {
        match self {
            SlumpReason::Blank => "真っ黒（一色）",
            SlumpReason::Still => "ほとんど動いていない",
            SlumpReason::Flicker => "ちらつき・崩れ",
            SlumpReason::Drift => "元の絵から離れた",
        }
    }
}

/// 比べるための小さな灰色の画像（[`THUMB`]×[`THUMB`]）。
#[derive(Debug, Clone, PartialEq)]
pub struct Thumb {
    pub luma: Vec<u8>,
    /// 縮める前の輝度の標準偏差（0〜255）
    pub std: f32,
}

pub const THUMB: u32 = 48;

impl Thumb {
    /// PNG・JPEG・WebP を読んで縮める。読めなければ None。
    pub fn from_bytes(bytes: &[u8]) -> Option<Self> {
        let img = image::load_from_memory(bytes).ok()?;
        Some(Self::from_image(&img))
    }

    pub fn from_image(img: &image::DynamicImage) -> Self {
        let gray = img.to_luma8();
        let std = crate::gate::luminance_std(gray.as_raw(), 1);
        let small = image::imageops::resize(&gray, THUMB, THUMB, image::imageops::FilterType::Triangle);
        Self { luma: small.into_raw(), std }
    }

    fn mean(&self) -> f32 {
        if self.luma.is_empty() {
            return 0.0;
        }
        self.luma.iter().map(|&v| v as f32).sum::<f32>() / self.luma.len() as f32 / 255.0
    }

    /// 2 枚の差（画素の差の平均。0〜1）。
    pub fn diff(&self, other: &Thumb) -> f32 {
        let n = self.luma.len().min(other.luma.len());
        if n == 0 {
            return 0.0;
        }
        self.luma
            .iter()
            .zip(&other.luma)
            .map(|(&a, &b)| (a as f32 - b as f32).abs())
            .sum::<f32>()
            / n as f32
            / 255.0
    }
}

fn median(v: &[f32]) -> f32 {
    if v.is_empty() {
        return 0.0;
    }
    let mut s = v.to_vec();
    s.sort_by(f32::total_cmp);
    let m = s.len() / 2;
    if s.len() % 2 == 0 { (s[m - 1] + s[m]) / 2.0 } else { s[m] }
}

/// 数値を測る。`samples` は動画の順の見本のコマ、`source` は元の画像（切り抜いたもの）。
pub fn measure(samples: &[Thumb], source: Option<&Thumb>) -> ClipMetrics {
    let stds: Vec<f32> = samples.iter().map(|t| t.std).collect();
    ClipMetrics {
        luminance_std: median(&stds),
        diffs: samples.windows(2).map(|w| w[0].diff(&w[1])).collect(),
        brightness: samples.iter().map(Thumb::mean).collect(),
        drift: match (samples.first(), source) {
            (Some(first), Some(src)) => Some(first.diff(src)),
            _ => None,
        },
    }
}

/// 数値から判定する。へたりの理由（重いものから）を返し、空なら挽き上がり。
pub fn evaluate(m: &ClipMetrics, cfg: &ClipGateConfig) -> Vec<SlumpReason> {
    let mut out = Vec::new();
    if m.luminance_std < cfg.min_luminance_std {
        out.push(SlumpReason::Blank);
        // 一色なら、動き・ちらつきは見ても意味がない
        return out;
    }
    let max_diff = m.diffs.iter().copied().fold(0.0f32, f32::max);
    if !m.diffs.is_empty() && max_diff < cfg.still_max_diff {
        out.push(SlumpReason::Still);
    }
    let jump = m
        .brightness
        .windows(2)
        .map(|w| (w[0] - w[1]).abs())
        .fold(0.0f32, f32::max);
    let med = median(&m.diffs);
    let spike = m.diffs.len() >= 3
        && m.diffs.iter().any(|&d| d >= cfg.flicker_min_diff && d > med * cfg.flicker_ratio);
    if jump >= cfg.flicker_brightness_jump || spike {
        out.push(SlumpReason::Flicker);
    }
    if m.drift.is_some_and(|d| d >= cfg.drift_max_diff) {
        out.push(SlumpReason::Drift);
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn flat(v: u8) -> Thumb {
        Thumb { luma: vec![v; (THUMB * THUMB) as usize], std: 0.0 }
    }

    /// 縦の帯の模様を `shift` 画素ずらしたもの（動いている絵のかわり）
    fn stripes(shift: u32, base: u8) -> Thumb {
        let luma = (0..THUMB * THUMB)
            .map(|i| {
                let x = (i % THUMB + shift) % 16;
                if x < 8 { base } else { base.saturating_add(120) }
            })
            .collect();
        Thumb { luma, std: 60.0 }
    }

    #[test]
    fn a_blank_clip_slumps() {
        let s: Vec<Thumb> = (0..9).map(|_| flat(3)).collect();
        assert_eq!(evaluate(&measure(&s, None), &ClipGateConfig::default()), vec![SlumpReason::Blank]);
    }

    #[test]
    fn a_still_clip_slumps() {
        let s: Vec<Thumb> = (0..9).map(|_| stripes(0, 40)).collect();
        let m = measure(&s, Some(&stripes(0, 40)));
        assert_eq!(evaluate(&m, &ClipGateConfig::default()), vec![SlumpReason::Still]);
    }

    #[test]
    fn a_moving_clip_is_shaped() {
        let s: Vec<Thumb> = (0..9).map(|i| stripes(i / 3, 40)).collect();
        let m = measure(&s, Some(&stripes(0, 40)));
        assert!(m.diffs.iter().any(|&d| d > 0.006));
        assert!(evaluate(&m, &ClipGateConfig::default()).is_empty(), "{m:?}");
    }

    #[test]
    fn a_brightness_jump_is_flicker() {
        let mut s: Vec<Thumb> = (0..9).map(|i| stripes(i / 3, 40)).collect();
        s[5] = stripes(1, 110);
        let r = evaluate(&measure(&s, None), &ClipGateConfig::default());
        assert!(r.contains(&SlumpReason::Flicker), "{r:?}");
    }

    #[test]
    fn drifting_from_the_source_slumps() {
        let s: Vec<Thumb> = (0..9).map(|i| stripes(i / 3, 40)).collect();
        let r = evaluate(&measure(&s, Some(&stripes(4, 40))), &ClipGateConfig::default());
        assert_eq!(r, vec![SlumpReason::Drift]);
    }

    #[test]
    fn reads_png_bytes() {
        let img = image::DynamicImage::ImageRgb8(image::RgbImage::from_fn(64, 32, |x, _| {
            image::Rgb(if x < 32 { [0, 0, 0] } else { [255, 255, 255] })
        }));
        let mut bytes = Vec::new();
        img.write_to(&mut std::io::Cursor::new(&mut bytes), image::ImageFormat::Png).unwrap();
        let t = Thumb::from_bytes(&bytes).unwrap();
        assert_eq!(t.luma.len(), (THUMB * THUMB) as usize);
        assert!(t.std > 100.0);
        assert!(Thumb::from_bytes(b"not an image").is_none());
    }

    /// 実機の試し用: `KILN_CLIP_DIR` の kiln_preview_0..8.png と `KILN_CLIP_SOURCE` で数値を出す
    #[test]
    #[ignore]
    fn measure_dir() {
        let dir = std::path::PathBuf::from(std::env::var("KILN_CLIP_DIR").expect("KILN_CLIP_DIR"));
        let samples: Vec<Thumb> = (0..9)
            .filter_map(|i| std::fs::read(dir.join(format!("kiln_preview_{i}.png"))).ok())
            .filter_map(|b| Thumb::from_bytes(&b))
            .collect();
        let source = std::env::var("KILN_CLIP_SOURCE").ok().and_then(|p| std::fs::read(p).ok()).and_then(|b| Thumb::from_bytes(&b));
        let m = measure(&samples, source.as_ref());
        println!("METRICS {}", serde_json::to_string(&m).unwrap());
        println!("VERDICT {:?}", evaluate(&m, &ClipGateConfig::default()));
    }
}
