//! 窯出しの一覧に出す縮小版（サムネイル）。
//!
//! 一覧に元の PNG（1 枚 1〜3 MB・千数百 px）をそのまま並べると、画面（WebView2）が全部を元の大きさで読み込んで持つので重い。
//! 長い辺を [`MAX_EDGE`] px までにした JPEG を作って置いておき、一覧にはそれを出す。
//! 置き場のファイル名は、元のパス・大きさ・更新日時から作る（元を描き直すと別の名前になり、作り直す）。

use std::path::{Path, PathBuf};

use image::{codecs::jpeg::JpegEncoder, ImageReader};
use sha2::{Digest, Sha256};

/// 縮小版の長い辺（px）。一覧のます目（220〜300 CSS px）を、表示の倍率 1.5 でも粗く見せない大きさ
pub const MAX_EDGE: u32 = 512;
const QUALITY: u8 = 82;

/// 元の画像に対応する縮小版の置き場（`dir` の中）。元が読めなければ None。
pub fn cache_path(dir: &Path, src: &Path) -> Option<PathBuf> {
    let meta = std::fs::metadata(src).ok()?;
    let modified = meta
        .modified()
        .ok()
        .and_then(|t| t.duration_since(std::time::UNIX_EPOCH).ok())
        .map(|d| d.as_millis())
        .unwrap_or(0);
    let mut h = Sha256::new();
    h.update(src.to_string_lossy().as_bytes());
    h.update(meta.len().to_le_bytes());
    h.update(modified.to_le_bytes());
    let hex: String = h.finalize()[..16].iter().map(|b| format!("{b:02x}")).collect();
    Some(dir.join(format!("{hex}.jpg")))
}

/// 縮小版を返す（なければ作って置く）。返すのは JPEG の中身。
pub fn get_or_make(dir: &Path, src: &Path) -> Result<Vec<u8>, String> {
    let dst = cache_path(dir, src).ok_or_else(|| format!("画像が見つかりません: {}", src.display()))?;
    if let Ok(bytes) = std::fs::read(&dst) {
        if !bytes.is_empty() {
            return Ok(bytes);
        }
    }
    let bytes = make(src)?;
    std::fs::create_dir_all(dir).map_err(|e| e.to_string())?;
    // 途中で読まれても壊れたものを渡さないよう、別の名前に書いてから置き換える
    static SERIAL: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
    let serial = SERIAL.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let tmp = dst.with_extension(format!("{}-{serial}.tmp", std::process::id()));
    if std::fs::write(&tmp, &bytes).is_ok() && std::fs::rename(&tmp, &dst).is_err() {
        let _ = std::fs::remove_file(&tmp);
    }
    Ok(bytes)
}

/// 元の画像から縮小版の JPEG を作る。元が [`MAX_EDGE`] より小さければ大きさは変えない。
pub fn make(src: &Path) -> Result<Vec<u8>, String> {
    let img = ImageReader::open(src)
        .and_then(|r| r.with_guessed_format())
        .map_err(|e| format!("画像を開けません: {e}"))?
        .decode()
        .map_err(|e| format!("画像を読めません: {e}"))?;
    let small = if img.width().max(img.height()) > MAX_EDGE {
        img.thumbnail(MAX_EDGE, MAX_EDGE)
    } else {
        img
    };
    let rgb = small.to_rgb8();
    let mut out = Vec::new();
    JpegEncoder::new_with_quality(&mut out, QUALITY)
        .encode_image(&rgb)
        .map_err(|e| format!("縮小版を作れません: {e}"))?;
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn makes_a_small_jpeg_once_and_remakes_it_when_the_source_changes() {
        let dir = std::env::temp_dir().join(format!("kiln-thumb-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let src = dir.join("0001.png");
        image::RgbImage::from_fn(832, 1216, |x, y| image::Rgb([(x % 256) as u8, (y % 256) as u8, 90]))
            .save(&src)
            .unwrap();
        let cache = dir.join("thumbs");
        let bytes = get_or_make(&cache, &src).unwrap();
        let thumb = image::load_from_memory(&bytes).unwrap();
        assert_eq!((thumb.width(), thumb.height()), (350, 512), "縦横の比を保って長い辺を 512 に");
        let first = cache_path(&cache, &src).unwrap();
        assert!(first.is_file(), "作ったものを置いておく");
        assert_eq!(get_or_make(&cache, &src).unwrap(), bytes, "2 回目は置いたものを返す");

        // 元を描き直すと（大きさが変わると）別の置き場になる
        image::RgbImage::from_pixel(300, 200, image::Rgb([1, 2, 3])).save(&src).unwrap();
        let second = cache_path(&cache, &src).unwrap();
        assert_ne!(first, second);
        let small = image::load_from_memory(&get_or_make(&cache, &src).unwrap()).unwrap();
        assert_eq!((small.width(), small.height()), (300, 200), "小さい画像は大きくしない");

        assert!(get_or_make(&cache, &dir.join("none.png")).is_err());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
