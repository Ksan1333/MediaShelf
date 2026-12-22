//! ファイルのダウンロード（Civitai と Hugging Face で共通）: 中断からの再開、SHA256 の照合、中止。

use std::{
    future::Future,
    io::{Read, Write},
    path::{Path, PathBuf},
    time::{Duration, Instant},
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

/// 何も届かないまま待つ時間の上限（過ぎたら、つなぎ直して続きを取る）
const STALL: Duration = Duration::from_secs(30);

/// 途切れたときにつなぎ直すまでの秒数。少しでも届いたら、また初めから数える
const RETRY_AFTER: [u64; 6] = [1, 2, 4, 8, 15, 30];

/// 通信を待つ。待っている間も取り消しを見る。[`STALL`] のあいだ何も届かなければ、切れたとみなす。
async fn wait<T>(
    work: impl Future<Output = reqwest::Result<T>>,
    cancelled: &impl Fn() -> bool,
) -> Result<T, FetchError> {
    tokio::pin!(work);
    let until = Instant::now() + STALL;
    loop {
        if cancelled() {
            return Err(FetchError::Cancelled);
        }
        match tokio::time::timeout(Duration::from_millis(300), &mut work).await {
            Ok(r) => return r.map_err(|e| FetchError::Unreachable(e.to_string())),
            Err(_) if Instant::now() >= until => {
                return Err(FetchError::Unreachable(format!(
                    "{} 秒のあいだ何も届きませんでした",
                    STALL.as_secs()
                )));
            }
            Err(_) => {}
        }
    }
}

/// `url` のファイルを `dest` にダウンロードする。戻り値はファイルの SHA256（小文字の16進）。
///
/// - 途中のデータは `<dest>.part` に置き、次回は続きから取得する
/// - 途切れた・何も届かなくなった・サーバーが混んでいる（429・5xx）ときは、[`RETRY_AFTER`] だけ待って自分で続きを取る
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
            if cancelled() {
                return Err(FetchError::Cancelled);
            }
        }
    }

    let mut failures = 0;
    let digest = loop {
        let before = have;
        let tried = fetch_rest(http, url, bearer, &part, expected_sha256, &mut have, &mut hasher, &mut progress, &cancelled).await;
        let error = match tried {
            Ok(()) => break to_hex(&hasher.finalize()),
            Err(e @ (FetchError::Unreachable(_) | FetchError::Status(429 | 500..=599))) => e,
            Err(e) => return Err(e),
        };
        if have > before {
            failures = 0;
        }
        let Some(&seconds) = RETRY_AFTER.get(failures) else {
            return Err(match error {
                FetchError::Unreachable(m) if have > 0 => FetchError::Unreachable(format!("{m}（もう一度押すと続きから取ります）")),
                e => e,
            });
        };
        failures += 1;
        let until = Instant::now() + Duration::from_secs(seconds);
        while Instant::now() < until {
            if cancelled() {
                return Err(FetchError::Cancelled);
            }
            tokio::time::sleep(Duration::from_millis(200)).await;
        }
    };
    if let Some(expected) = expected_sha256 {
        if !digest.eq_ignore_ascii_case(expected) {
            let _ = std::fs::remove_file(&part);
            return Err(FetchError::HashMismatch);
        }
    }
    std::fs::rename(&part, dest)?;
    Ok(digest)
}

/// 続き（`have` から）を最後まで取る。途中で途切れたら、書けた所までを `have` と `hasher` に残してエラーを返す。
#[allow(clippy::too_many_arguments)]
async fn fetch_rest(
    http: &reqwest::Client,
    url: &str,
    bearer: Option<&str>,
    part: &Path,
    expected_sha256: Option<&str>,
    have: &mut u64,
    hasher: &mut Sha256,
    progress: &mut impl FnMut(u64, Option<u64>),
    cancelled: &impl Fn() -> bool,
) -> Result<(), FetchError> {
    let ask = |from: u64| {
        let mut req = http.get(url);
        if let Some(t) = bearer {
            req = req.bearer_auth(t);
        }
        if from > 0 {
            req = req.header(reqwest::header::RANGE, format!("bytes={from}-"));
        }
        req.send()
    };
    let mut res = wait(ask(*have), cancelled).await?;
    if res.status().as_u16() == 416 && *have > 0 {
        // 続きがない: もう全部ある（前に、名前を付ける直前で止まった）か、途中のデータが違う
        let total = res
            .headers()
            .get(reqwest::header::CONTENT_RANGE)
            .and_then(|v| v.to_str().ok()?.rsplit('/').next()?.parse::<u64>().ok());
        let digest = to_hex(&hasher.clone().finalize());
        let whole = match expected_sha256 {
            Some(expected) => digest.eq_ignore_ascii_case(expected),
            None => total == Some(*have),
        };
        if whole {
            progress(*have, Some(*have));
            return Ok(());
        }
        *have = 0;
        *hasher = Sha256::new();
        res = wait(ask(0), cancelled).await?;
    }
    let status = res.status().as_u16();
    if !(200..300).contains(&status) {
        return Err(FetchError::Status(status));
    }
    // サーバーが続きからの取得に応じなかった（200）場合は最初からやり直す
    if *have > 0 && status != 206 {
        *have = 0;
        *hasher = Sha256::new();
    }
    let total = res.content_length().map(|n| n + *have);
    let mut file = std::fs::OpenOptions::new()
        .create(true)
        .write(true)
        .append(*have > 0)
        .truncate(*have == 0)
        .open(part)?;
    progress(*have, total);
    while let Some(chunk) = wait(res.chunk(), cancelled).await? {
        file.write_all(&chunk)?;
        hasher.update(&chunk);
        *have += chunk.len() as u64;
        progress(*have, total);
    }
    file.flush()?;
    Ok(())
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
