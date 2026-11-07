//! ファイルのダウンロード（Civitai と Hugging Face で共通）: 中断からの再開、SHA256 の照合、中止。

use std::{
    io::{Read, Write},
    path::{Path, PathBuf},
};

use sha2::{Digest, Sha256};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum FetchError {
    #[error("接続できません: {0}")]
    Unreachable(String),
    /// 200 番台以外の応答（呼び出し側が、401/403 などをそのサービスに合った言葉にする）
    #[error("{0} を返しました")]
    Status(u16),
    #[error("ファイルの書き込みに失敗しました: {0}")]
    Io(#[from] std::io::Error),
    #[error(
        "ダウンロードしたファイルのハッシュが一致しません（破損の可能性があるため削除しました）"
    )]
    HashMismatch,
    #[error("ダウンロードを中止しました")]
    Cancelled,
}

/// `url` のファイルを `dest` にダウンロードする。戻り値はファイルの SHA256（小文字の16進）。
///
/// - 途中のデータは `<dest>.part` に置き、次回は続きから取得する
/// - `expected_sha256` があれば照合し、一致しなければ `.part` を削除してエラー
/// - `progress(受信済み, 全体)` を適宜呼ぶ。`cancelled()` が true になったら中断（`.part` は残す）
pub async fn fetch_to_file(
    http: &reqwest::Client,
    url: &str,
    bearer: Option<&str>,
    dest: &Path,
    expected_sha256: Option<&str>,
    mut progress: impl FnMut(u64, Option<u64>),
    cancelled: impl Fn() -> bool,
) -> Result<String, FetchError> {
    if let Some(parent) = dest.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let part = part_path(dest);
    let mut hasher = Sha256::new();
    let mut have = 0u64;
    if part.exists() {
        // 既にある分をハッシュに含めてから続きを取る
        let mut f = std::fs::File::open(&part)?;
        let mut buf = vec![0u8; 1 << 20];
        loop {
            let n = f.read(&mut buf)?;
            if n == 0 {
                break;
            }
            hasher.update(&buf[..n]);
            have += n as u64;
        }
    }

    let mut req = http.get(url);
    if let Some(t) = bearer {
        req = req.bearer_auth(t);
    }
    if have > 0 {
        req = req.header(reqwest::header::RANGE, format!("bytes={have}-"));
    }
    let mut res = req
        .send()
        .await
        .map_err(|e| FetchError::Unreachable(e.to_string()))?;
    let status = res.status().as_u16();
    if !(200..300).contains(&status) {
        return Err(FetchError::Status(status));
    }
    // サーバーが続きからの取得に応じなかった（200）場合は最初からやり直す
    if have > 0 && status != 206 {
        have = 0;
        hasher = Sha256::new();
    }
    let total = res.content_length().map(|n| n + have);
    let mut file = std::fs::OpenOptions::new()
        .create(true)
        .write(true)
        .append(have > 0)
        .truncate(have == 0)
        .open(&part)?;
    progress(have, total);
    while let Some(chunk) = res
        .chunk()
        .await
        .map_err(|e| FetchError::Unreachable(e.to_string()))?
    {
        if cancelled() {
            return Err(FetchError::Cancelled);
        }
        file.write_all(&chunk)?;
        hasher.update(&chunk);
        have += chunk.len() as u64;
        progress(have, total);
    }
    file.flush()?;
    drop(file);

    let digest = to_hex(&hasher.finalize());
    if let Some(expected) = expected_sha256 {
        if !digest.eq_ignore_ascii_case(expected) {
            let _ = std::fs::remove_file(&part);
            return Err(FetchError::HashMismatch);
        }
    }
    std::fs::rename(&part, dest)?;
    Ok(digest)
}

pub fn part_path(dest: &Path) -> PathBuf {
    let mut name = dest.file_name().unwrap_or_default().to_os_string();
    name.push(".part");
    dest.with_file_name(name)
}

pub(crate) fn to_hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

/// ファイルの SHA256（手持ちのモデルの照合用）。
pub fn file_sha256(path: &Path) -> std::io::Result<String> {
    let mut f = std::fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buf = vec![0u8; 1 << 20];
    loop {
        let n = f.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(to_hex(&hasher.finalize()))
}
