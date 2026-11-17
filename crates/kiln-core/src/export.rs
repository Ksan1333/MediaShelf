//! 後処理: 画像の書き出し（リサイズ・形式変換・メタデータの保持／削除）。
//!
//! 書き出しは必ず画像を読み直して符号化し直す。そのため、元の PNG に埋め込まれた生成情報は
//! 「残す」を選んで PNG で書き出したときだけ引き継がれ、それ以外では残らない。

use std::path::{Path, PathBuf};

use image::{DynamicImage, ImageFormat, imageops::FilterType};
use serde::{Deserialize, Serialize};
use thiserror::Error;

use crate::metadata;

#[derive(Debug, Error)]
pub enum ExportError {
    #[error("画像を読み込めません: {0}")]
    Decode(String),
    #[error("画像を書き出せません: {0}")]
    Encode(String),
    #[error("ファイルを保存できません: {0}")]
    Io(#[from] std::io::Error),
    #[error("{0}")]
    Invalid(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ExportFormat {
    #[default]
    Png,
    Jpeg,
    /// 可逆圧縮の WebP
    Webp,
}

impl ExportFormat {
    pub fn extension(self) -> &'static str {
        match self {
            ExportFormat::Png => "png",
            ExportFormat::Jpeg => "jpg",
            ExportFormat::Webp => "webp",
        }
    }

    /// 生成情報（テキストチャンク）を引き継げる形式か。
    pub fn keeps_metadata(self) -> bool {
        self == ExportFormat::Png
    }
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct ExportOptions {
    pub format: ExportFormat,
    /// JPEG の品質（1〜100）
    pub jpeg_quality: u8,
    /// 長辺をこの画素数にそろえる（0 ならそのまま）。拡大もする
    pub long_edge: u32,
    /// 生成情報（プロンプト・シードなど）を残すか。PNG のときだけ有効
    pub keep_metadata: bool,
    /// アップスケール済みの画像があればそちらを使う
    pub prefer_upscaled: bool,
}

impl Default for ExportOptions {
    fn default() -> Self {
        Self {
            format: ExportFormat::Png,
            jpeg_quality: 92,
            long_edge: 0,
            keep_metadata: false,
            prefer_upscaled: true,
        }
    }
}

impl ExportOptions {
    pub fn validate(&self) -> Result<(), ExportError> {
        if !(1..=100).contains(&self.jpeg_quality) {
            return Err(ExportError::Invalid(
                "JPEG の品質は 1〜100 で指定してください".into(),
            ));
        }
        if self.long_edge > 16384 {
            return Err(ExportError::Invalid(
                "長辺は 16384 画素までにしてください".into(),
            ));
        }
        Ok(())
    }
}

/// 長辺を `long_edge` にそろえたときの大きさ（縦横比を保つ）。0 ならそのまま。
pub fn fit_long_edge(width: u32, height: u32, long_edge: u32) -> (u32, u32) {
    if long_edge == 0 || width == 0 || height == 0 {
        return (width, height);
    }
    let long = width.max(height) as f64;
    let scale = long_edge as f64 / long;
    let w = ((width as f64 * scale).round() as u32).max(1);
    let h = ((height as f64 * scale).round() as u32).max(1);
    (w, h)
}

pub fn decode(bytes: &[u8]) -> Result<DynamicImage, ExportError> {
    image::load_from_memory(bytes).map_err(|e| ExportError::Decode(e.to_string()))
}

/// 指定の大きさに変える（Lanczos3）。同じ大きさなら何もしない。
pub fn resize(img: DynamicImage, width: u32, height: u32) -> DynamicImage {
    if img.width() == width && img.height() == height {
        img
    } else {
        img.resize_exact(width, height, FilterType::Lanczos3)
    }
}

/// PNG に符号化する。`chunks` はテキストチャンクとして書き込む。
pub fn encode_png(img: &DynamicImage, chunks: &[(String, String)]) -> Result<Vec<u8>, ExportError> {
    let enc_err = |e: png::EncodingError| ExportError::Encode(e.to_string());
    let (color, data): (png::ColorType, Vec<u8>) = if img.color().has_alpha() {
        (png::ColorType::Rgba, img.to_rgba8().into_raw())
    } else {
        (png::ColorType::Rgb, img.to_rgb8().into_raw())
    };
    let mut out = Vec::new();
    {
        let mut enc = png::Encoder::new(&mut out, img.width(), img.height());
        enc.set_color(color);
        enc.set_depth(png::BitDepth::Eight);
        for (key, value) in chunks {
            // 読み取り側（metadata）は tEXt を1バイト1文字で読むので、そのまま書き戻せば元のバイト列に戻る
            if value.chars().all(|c| (c as u32) < 256) {
                enc.add_text_chunk(key.clone(), value.clone())
                    .map_err(enc_err)?;
            } else {
                enc.add_itxt_chunk(key.clone(), value.clone())
                    .map_err(enc_err)?;
            }
        }
        let mut writer = enc.write_header().map_err(enc_err)?;
        writer.write_image_data(&data).map_err(enc_err)?;
    }
    Ok(out)
}

fn encode(
    img: &DynamicImage,
    opts: &ExportOptions,
    chunks: &[(String, String)],
) -> Result<Vec<u8>, ExportError> {
    let enc_err = |e: image::ImageError| ExportError::Encode(e.to_string());
    match opts.format {
        ExportFormat::Png => encode_png(img, if opts.keep_metadata { chunks } else { &[] }),
        ExportFormat::Jpeg => {
            let mut out = Vec::new();
            let rgb = DynamicImage::ImageRgb8(img.to_rgb8()); // JPEG は透過を持てない
            let enc =
                image::codecs::jpeg::JpegEncoder::new_with_quality(&mut out, opts.jpeg_quality);
            rgb.write_with_encoder(enc).map_err(enc_err)?;
            Ok(out)
        }
        ExportFormat::Webp => {
            let mut out = Vec::new();
            let img = if img.color().has_alpha() {
                DynamicImage::ImageRgba8(img.to_rgba8())
            } else {
                DynamicImage::ImageRgb8(img.to_rgb8())
            };
            let enc = image::codecs::webp::WebPEncoder::new_lossless(&mut out);
            img.write_with_encoder(enc).map_err(enc_err)?;
            Ok(out)
        }
    }
}

/// 画像のバイト列を書き出し用に変換する。`meta_source` は生成情報を引き継ぐ元の PNG（省略時は `src`）。
pub fn export_bytes(
    src: &[u8],
    meta_source: Option<&[u8]>,
    opts: &ExportOptions,
) -> Result<Vec<u8>, ExportError> {
    opts.validate()?;
    let img = decode(src)?;
    let (w, h) = fit_long_edge(img.width(), img.height(), opts.long_edge);
    let img = resize(img, w, h);
    let chunks = if opts.keep_metadata {
        metadata::read_text_chunks(meta_source.unwrap_or(src)).unwrap_or_default()
    } else {
        Vec::new()
    };
    encode(&img, opts, &chunks)
}

/// アップスケールの仕上げ: ComfyUI が返した拡大画像を `factor` 倍（元の大きさ基準）にそろえ、
/// 元の画像の生成情報を引き継いだ PNG にする。
pub fn finish_upscale(
    original: &[u8],
    upscaled: &[u8],
    factor: f32,
) -> Result<Vec<u8>, ExportError> {
    if !(1.0..=8.0).contains(&factor) {
        return Err(ExportError::Invalid(
            "倍率は 1〜8 倍で指定してください".into(),
        ));
    }
    let base = decode(original)?;
    let up = decode(upscaled)?;
    let w = ((base.width() as f32 * factor).round() as u32).max(1);
    let h = ((base.height() as f32 * factor).round() as u32).max(1);
    let up = resize(up, w, h);
    let chunks = metadata::read_text_chunks(original).unwrap_or_default();
    encode_png(&up, &chunks)
}

/// 画像ファイルの大きさ（幅, 高さ）。頭の部分だけ読む。PNG・JPEG・WebP でなければ None。
pub fn image_size(path: &Path) -> Option<(u32, u32)> {
    let reader = image::ImageReader::open(path).ok()?.with_guessed_format().ok()?;
    if !matches!(reader.format(), Some(ImageFormat::Png | ImageFormat::Jpeg | ImageFormat::WebP)) {
        return None;
    }
    reader.into_dimensions().ok()
}

/// 画像の形式を中身から判断する（拡張子は信用しない）。
pub fn sniff(bytes: &[u8]) -> Option<ExportFormat> {
    match image::guess_format(bytes).ok()? {
        ImageFormat::Png => Some(ExportFormat::Png),
        ImageFormat::Jpeg => Some(ExportFormat::Jpeg),
        ImageFormat::WebP => Some(ExportFormat::Webp),
        _ => None,
    }
}

/// `dir` の中で使われていないファイル名を選ぶ（`name.png` → `name-2.png` …）。
pub fn unique_path(dir: &Path, stem: &str, ext: &str) -> PathBuf {
    let stem = crate::models::sanitize_name(stem);
    let stem = if stem.is_empty() {
        "kiln".to_string()
    } else {
        stem
    };
    let first = dir.join(format!("{stem}.{ext}"));
    if !first.exists() {
        return first;
    }
    (2..)
        .map(|n| dir.join(format!("{stem}-{n}.{ext}")))
        .find(|p| !p.exists())
        .expect("いずれ空きが見つかる")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample(w: u32, h: u32, alpha: bool) -> DynamicImage {
        if alpha {
            DynamicImage::ImageRgba8(image::RgbaImage::from_fn(w, h, |x, y| {
                image::Rgba([x as u8, y as u8, 128, 200])
            }))
        } else {
            DynamicImage::ImageRgb8(image::RgbImage::from_fn(w, h, |x, y| {
                image::Rgb([x as u8, y as u8, 64])
            }))
        }
    }

    fn png_with_text(w: u32, h: u32) -> Vec<u8> {
        encode_png(
            &sample(w, h, false),
            &[
                ("prompt".into(), "{\"3\":{}}".into()),
                ("parameters".into(), "猫, 雨".into()),
            ],
        )
        .unwrap()
    }

    #[test]
    fn long_edge_keeps_aspect_ratio() {
        assert_eq!(fit_long_edge(832, 1216, 2048), (1401, 2048));
        assert_eq!(fit_long_edge(1024, 1024, 512), (512, 512));
        assert_eq!(fit_long_edge(1216, 832, 0), (1216, 832));
        assert_eq!(fit_long_edge(1000, 1, 10), (10, 1));
    }

    #[test]
    fn strips_metadata_by_default() {
        let src = png_with_text(16, 8);
        assert_eq!(metadata::read_text_chunks(&src).unwrap().len(), 2);
        let out = export_bytes(&src, None, &ExportOptions::default()).unwrap();
        assert!(metadata::read_text_chunks(&out).unwrap().is_empty());
        assert_eq!(decode(&out).unwrap().width(), 16);
    }

    #[test]
    fn keeps_metadata_when_asked_including_non_latin1() {
        let src = png_with_text(16, 8);
        let opts = ExportOptions {
            keep_metadata: true,
            ..Default::default()
        };
        let out = export_bytes(&src, None, &opts).unwrap();
        let chunks = metadata::read_text_chunks(&out).unwrap();
        assert!(chunks.contains(&("prompt".into(), "{\"3\":{}}".into())));
        assert!(chunks.contains(&("parameters".into(), "猫, 雨".into())));
    }

    #[test]
    fn converts_formats_and_resizes() {
        let src = encode_png(&sample(40, 20, true), &[]).unwrap();
        let jpg = export_bytes(
            &src,
            None,
            &ExportOptions {
                format: ExportFormat::Jpeg,
                long_edge: 20,
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(sniff(&jpg), Some(ExportFormat::Jpeg));
        let img = decode(&jpg).unwrap();
        assert_eq!((img.width(), img.height()), (20, 10));

        let webp = export_bytes(
            &src,
            None,
            &ExportOptions {
                format: ExportFormat::Webp,
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(sniff(&webp), Some(ExportFormat::Webp));
        // 可逆なので画素がそのまま戻る
        assert_eq!(
            decode(&webp).unwrap().to_rgba8(),
            sample(40, 20, true).to_rgba8()
        );
    }

    #[test]
    fn rejects_bad_options() {
        let src = png_with_text(4, 4);
        let bad = ExportOptions {
            jpeg_quality: 0,
            ..Default::default()
        };
        assert!(matches!(
            export_bytes(&src, None, &bad),
            Err(ExportError::Invalid(_))
        ));
        assert!(matches!(
            export_bytes(b"not an image", None, &ExportOptions::default()),
            Err(ExportError::Decode(_))
        ));
    }

    #[test]
    fn upscale_is_resized_to_factor_and_keeps_original_metadata() {
        let original = png_with_text(10, 6);
        // ComfyUI の 4x モデルが返した想定（メタデータはアップスケール側のもの）
        let upscaled = encode_png(
            &sample(40, 24, false),
            &[("prompt".into(), "upscale graph".into())],
        )
        .unwrap();
        let out = finish_upscale(&original, &upscaled, 2.0).unwrap();
        let img = decode(&out).unwrap();
        assert_eq!((img.width(), img.height()), (20, 12));
        let chunks = metadata::read_text_chunks(&out).unwrap();
        assert!(chunks.contains(&("prompt".into(), "{\"3\":{}}".into())));
        assert!(!chunks.iter().any(|(_, v)| v == "upscale graph"));
        assert!(finish_upscale(&original, &upscaled, 0.5).is_err());
    }

    #[test]
    fn picks_unused_file_names() {
        let dir = std::env::temp_dir().join(format!("kiln-export-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let a = unique_path(&dir, "0001-fired", "png");
        std::fs::write(&a, b"x").unwrap();
        let b = unique_path(&dir, "0001-fired", "png");
        assert_eq!(b.file_name().unwrap(), "0001-fired-2.png");
        assert_eq!(unique_path(&dir, "../evil", "png").parent().unwrap(), dir);
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn reads_the_size_of_an_image_file() {
        let dir = std::env::temp_dir().join(format!("kiln-size-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let png = dir.join("a.png");
        std::fs::write(&png, encode_png(&sample(24, 40, false), &[]).unwrap()).unwrap();
        assert_eq!(image_size(&png), Some((24, 40)));
        // 拡張子が違っても中身で読む
        let named_jpg = dir.join("b.jpg");
        std::fs::copy(&png, &named_jpg).unwrap();
        assert_eq!(image_size(&named_jpg), Some((24, 40)));
        // 画像でないもの・ないファイル
        let text = dir.join("c.png");
        std::fs::write(&text, b"not an image").unwrap();
        assert_eq!(image_size(&text), None);
        assert_eq!(image_size(&dir.join("none.png")), None);
        std::fs::remove_dir_all(&dir).unwrap();
    }
}
