//! 偽の Civitai サーバーで、検索・照合・ダウンロード（再開とハッシュ検証）を通しで確かめる。

use std::sync::{
    Arc,
    atomic::{AtomicBool, Ordering},
};

use kiln_core::{
    civitai::{CivitaiClient, CivitaiError, SearchQuery, part_path},
    models::{Sidecar, destination_dir, read_sidecar, sanitize_name, write_sidecar},
};
use serde_json::json;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;

fn payload() -> Vec<u8> {
    (0..200_000u32).map(|i| (i % 251) as u8).collect()
}

/// メモリ上で計算する（テストを並行に走らせても一時ファイルを取り合わない）。
fn sha_of(bytes: &[u8]) -> String {
    use sha2::{Digest, Sha256};
    Sha256::digest(bytes)
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

/// `last_query` に検索のクエリ文字列を残す。`ignore_range` なら続きからの取得に応じない。
async fn spawn(ignore_range: bool) -> (String, Arc<tokio::sync::Mutex<String>>) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    let last_query = Arc::new(tokio::sync::Mutex::new(String::new()));
    let lq = last_query.clone();
    let data = payload();
    let good_hash = sha_of(&data);
    tokio::spawn(async move {
        loop {
            let (mut stream, _) = listener.accept().await.unwrap();
            let data = data.clone();
            let good_hash = good_hash.clone();
            let lq = lq.clone();
            tokio::spawn(async move {
                let mut buf = vec![0u8; 16384];
                let mut len = 0;
                loop {
                    let n = stream.read(&mut buf[len..]).await.unwrap();
                    len += n;
                    if n == 0 || String::from_utf8_lossy(&buf[..len]).contains("\r\n\r\n") {
                        break;
                    }
                }
                let req = String::from_utf8_lossy(&buf[..len]).to_string();
                let line = req.lines().next().unwrap_or("").to_string();
                let lower = req.to_ascii_lowercase();
                let authed = lower.contains("authorization: bearer test-token");
                let range: Option<usize> = lower
                    .lines()
                    .find_map(|l| l.strip_prefix("range: bytes="))
                    .and_then(|r| {
                        r.trim_end_matches('-')
                            .trim_end_matches("-\r")
                            .trim()
                            .trim_end_matches('-')
                            .parse()
                            .ok()
                    });

                let (status, ctype, body): (&str, &str, Vec<u8>) = if line
                    .starts_with("GET /api/v1/models?")
                {
                    *lq.lock().await = line.split(' ').nth(1).unwrap_or("").to_string();
                    let b = json!({"items": [{"id": 1, "name": "Rain", "type": "LORA", "modelVersions": [{"id": 2, "baseModel": "Illustrious",
                        "files": [{"id": 3, "name": "rain.safetensors", "metadata": {"format": "SafeTensor"}, "primary": true,
                                   "hashes": {"SHA256": good_hash.to_uppercase()}, "downloadUrl": "/files/rain.safetensors"}]}]}],
                        "metadata": {}});
                    ("200 OK", "application/json", b.to_string().into_bytes())
                } else if line
                    .starts_with(&format!("GET /api/v1/model-versions/by-hash/{good_hash}"))
                {
                    let b = json!({"id": 2, "modelId": 1, "name": "v1", "baseModel": "Illustrious", "trainedWords": ["rain"],
                                   "model": {"name": "Rain", "type": "LORA"}, "files": []});
                    ("200 OK", "application/json", b.to_string().into_bytes())
                } else if line.starts_with("GET /api/v1/model-versions/by-hash/") {
                    ("404 Not Found", "application/json", b"{}".to_vec())
                } else if line.starts_with("GET /files/") {
                    if !authed {
                        ("401 Unauthorized", "text/plain", b"no".to_vec())
                    } else if line.starts_with("GET /files/hang") {
                        // 頭だけ送って、そのあと何も送らない
                        let _ = stream.write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 1000\r\n\r\nabc").await;
                        tokio::time::sleep(std::time::Duration::from_secs(30)).await;
                        return;
                    } else if line.starts_with("GET /files/cut") && range.unwrap_or(0) < 150_000 {
                        // 5 万バイトずつ送って、途中で切る
                        let from = range.unwrap_or(0);
                        let head = format!("HTTP/1.1 {}\r\nContent-Length: {}\r\n\r\n", if from > 0 { "206 Partial Content" } else { "200 OK" }, data.len() - from);
                        let _ = stream.write_all(head.as_bytes()).await;
                        let _ = stream.write_all(&data[from..from + 50_000]).await;
                        let _ = stream.shutdown().await;
                        return;
                    } else if range.is_some_and(|from| from >= data.len()) && !ignore_range {
                        ("416 Range Not Satisfiable", "text/plain", Vec::new())
                    } else if let (Some(from), false) = (range, ignore_range) {
                        (
                            "206 Partial Content",
                            "application/octet-stream",
                            data[from..].to_vec(),
                        )
                    } else {
                        ("200 OK", "application/octet-stream", data)
                    }
                } else {
                    ("404 Not Found", "text/plain", b"not found".to_vec())
                };
                let head = format!(
                    "HTTP/1.1 {status}\r\nContent-Type: {ctype}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                    body.len()
                );
                let _ = stream.write_all(head.as_bytes()).await;
                let _ = stream.write_all(&body).await;
            });
        }
    });
    (format!("http://{addr}"), last_query)
}

fn temp_dir(tag: &str) -> std::path::PathBuf {
    let d = std::env::temp_dir().join(format!("kiln-civ-{tag}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&d);
    std::fs::create_dir_all(&d).unwrap();
    d
}

#[tokio::test]
async fn search_sends_filters() {
    let (base, last) = spawn(false).await;
    let c = CivitaiClient::new(&base, None);
    let page = c
        .search(&SearchQuery {
            query: "rain".into(),
            kind: "LORA".into(),
            base_model: "Illustrious".into(),
            ..Default::default()
        })
        .await
        .unwrap();
    assert_eq!(
        page.items[0].versions[0].main_file().unwrap().name,
        "rain.safetensors"
    );
    let q = last.lock().await.clone();
    for part in [
        "query=rain",
        "types=LORA",
        "baseModels=Illustrious",
        "nsfw=false",
        "sort=Most+Downloaded",
    ] {
        assert!(q.contains(part), "{q} に {part} がない");
    }
}

#[tokio::test]
async fn downloads_verifies_and_places_with_sidecar() {
    let (base, _) = spawn(false).await;
    let c = CivitaiClient::new(&base, Some("test-token".into()));
    let page = c.search(&SearchQuery::default()).await.unwrap();
    let (model, version) = (&page.items[0], &page.items[0].versions[0]);
    let file = version.main_file().unwrap();

    let root = temp_dir("place");
    let dir = destination_dir(&root, &model.kind, &version.base_model, true).unwrap();
    let dest = dir.join(sanitize_name(&file.name));
    let mut last = (0, None);
    let digest = c
        .download(
            &format!("{base}{}", file.download_url),
            &dest,
            file.sha256.as_deref(),
            |a, b| last = (a, b),
            || false,
        )
        .await
        .unwrap();
    assert_eq!(std::fs::read(&dest).unwrap(), payload());
    assert_eq!(last, (200_000, Some(200_000)));
    assert_eq!(
        dest,
        root.join("loras")
            .join("Illustrious")
            .join("rain.safetensors")
    );
    assert!(!part_path(&dest).exists());

    write_sidecar(
        &dest,
        &Sidecar {
            model_id: model.id,
            sha256: digest.clone(),
            trained_words: version.trained_words.clone(),
            ..Default::default()
        },
    )
    .unwrap();
    assert_eq!(read_sidecar(&dest).unwrap().sha256, digest);

    // ハッシュから照合できる
    let (ver, model_id, name, kind) = c.by_hash(&digest).await.unwrap().unwrap();
    assert_eq!(
        (ver.id, model_id, name.as_str(), kind.as_str()),
        (2, 1, "Rain", "LORA")
    );
    assert!(c.by_hash("0000").await.unwrap().is_none());
    std::fs::remove_dir_all(&root).ok();
}

#[tokio::test]
async fn resumes_from_partial_file() {
    for ignore_range in [false, true] {
        let (base, _) = spawn(ignore_range).await;
        let c = CivitaiClient::new(&base, Some("test-token".into()));
        let root = temp_dir(&format!("resume-{ignore_range}"));
        let dest = root.join("m.safetensors");
        // 途中まで落ちている状態を作る
        std::fs::write(part_path(&dest), &payload()[..50_000]).unwrap();
        let expected = sha_of(&payload());
        c.download(
            &format!("{base}/files/m"),
            &dest,
            Some(&expected),
            |_, _| {},
            || false,
        )
        .await
        .unwrap();
        assert_eq!(
            std::fs::read(&dest).unwrap(),
            payload(),
            "ignore_range={ignore_range}"
        );
        std::fs::remove_dir_all(&root).ok();
    }
}

/// 途中で何度切れても、自分でつなぎ直して続きを取る（2026-12-22: 前は 1 度途切れると失敗にしていた）。
#[tokio::test]
async fn continues_by_itself_when_the_connection_is_cut() {
    let (base, _) = spawn(false).await;
    let c = CivitaiClient::new(&base, Some("test-token".into()));
    let root = temp_dir("cut");
    let dest = root.join("m.safetensors");
    let mut seen = Vec::new();
    c.download(&format!("{base}/files/cut"), &dest, Some(&sha_of(&payload())), |a, _| seen.push(a), || false).await.unwrap();
    assert_eq!(std::fs::read(&dest).unwrap(), payload());
    assert!(seen.is_sorted(), "進み具合が戻らない: {seen:?}");
    std::fs::remove_dir_all(&root).ok();
}

#[tokio::test]
async fn finishes_when_the_partial_file_is_already_whole() {
    let (base, _) = spawn(false).await;
    let c = CivitaiClient::new(&base, Some("test-token".into()));
    let root = temp_dir("whole");
    let dest = root.join("m.safetensors");
    let expected = sha_of(&payload());
    // 全部そろっていれば、そのまま名前を付ける
    std::fs::write(part_path(&dest), payload()).unwrap();
    c.download(&format!("{base}/files/m"), &dest, Some(&expected), |_, _| {}, || false).await.unwrap();
    assert_eq!(std::fs::read(&dest).unwrap(), payload());
    // 中身が違えば、最初から取り直す
    std::fs::remove_file(&dest).unwrap();
    std::fs::write(part_path(&dest), vec![7u8; 200_000]).unwrap();
    c.download(&format!("{base}/files/m"), &dest, Some(&expected), |_, _| {}, || false).await.unwrap();
    assert_eq!(std::fs::read(&dest).unwrap(), payload());
    std::fs::remove_dir_all(&root).ok();
}

#[tokio::test]
async fn cancels_while_nothing_arrives() {
    let (base, _) = spawn(false).await;
    let c = CivitaiClient::new(&base, Some("test-token".into()));
    let root = temp_dir("hang");
    let started = std::time::Instant::now();
    let r = c
        .download(&format!("{base}/files/hang"), &root.join("m.safetensors"), None, |_, _| {}, || started.elapsed().as_millis() > 500)
        .await;
    assert!(matches!(r, Err(CivitaiError::Cancelled)));
    assert!(started.elapsed().as_secs() < 10);
    std::fs::remove_dir_all(&root).ok();
}

#[tokio::test]
async fn hash_mismatch_auth_and_cancel() {
    let (base, _) = spawn(false).await;
    let root = temp_dir("errors");
    let dest = root.join("m.safetensors");

    let c = CivitaiClient::new(&base, Some("test-token".into()));
    let r = c
        .download(
            &format!("{base}/files/m"),
            &dest,
            Some("deadbeef"),
            |_, _| {},
            || false,
        )
        .await;
    assert!(matches!(r, Err(CivitaiError::HashMismatch)));
    assert!(
        !dest.exists() && !part_path(&dest).exists(),
        "壊れたファイルは残さない"
    );

    let wrong = CivitaiClient::new(&base, Some("wrong".into()));
    assert!(matches!(
        wrong
            .download(&format!("{base}/files/m"), &dest, None, |_, _| {}, || false)
            .await,
        Err(CivitaiError::Denied(401))
    ));

    let stop = AtomicBool::new(true);
    let r = c
        .download(
            &format!("{base}/files/m"),
            &dest,
            None,
            |_, _| {},
            || stop.load(Ordering::SeqCst),
        )
        .await;
    assert!(matches!(r, Err(CivitaiError::Cancelled)));
    assert!(!dest.exists());
    std::fs::remove_dir_all(&root).ok();
}
