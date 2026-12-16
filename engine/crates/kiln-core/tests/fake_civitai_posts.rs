//! 偽の Civitai サーバーで、投稿の画像の取り方（トークンあり・なしを合わせる）と、
//! 混み合ったとき（503）のやり直し、版の作例の画像（4 枚）を確かめる。

use std::sync::{
    Arc,
    atomic::{AtomicUsize, Ordering},
};

use kiln_core::civitai::{CivitaiClient, CivitaiError};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;

fn image(id: u64) -> Value {
    json!({ "id": id, "postId": 31, "url": format!("https://image.example/{id}.png"), "type": "image",
            "width": 832, "height": 1216, "nsfwLevel": "None", "username": "rain-maker",
            "meta": { "prompt": "1girl, umbrella, rain", "steps": 28, "cfgScale": 5, "seed": id } })
}

/// 偽のサーバーを立てる。戻り値は（接続先, 投稿 77 への問い合わせの数）。
async fn spawn() -> (String, Arc<AtomicUsize>) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    let busy_hits = Arc::new(AtomicUsize::new(0));
    let hits = busy_hits.clone();
    tokio::spawn(async move {
        loop {
            let (mut stream, _) = listener.accept().await.unwrap();
            let hits = hits.clone();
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
                let authed = req.to_ascii_lowercase().contains("authorization: bearer test-token");
                let ok = |v: Value| ("200 OK", v.to_string());
                let (status, body) = if line.starts_with("GET /api/v1/images?postId=31&") {
                    // トークンを送ると、アカウントの設定で 12・13 が抜け、まだ公開していない 14 が入る
                    if authed {
                        ok(json!({ "items": [image(11), image(14)], "metadata": {} }))
                    } else {
                        ok(json!({ "items": [image(13), image(11), image(12)], "metadata": {} }))
                    }
                } else if line.starts_with("GET /api/v1/images?postId=32&") {
                    // トークンを送ると失敗する（取れたほうを使う）
                    if authed {
                        ("500 Internal Server Error", "{}".to_string())
                    } else {
                        ok(json!({ "items": [image(21)], "metadata": {} }))
                    }
                } else if line.starts_with("GET /api/v1/posts/77 ") {
                    // 1 回目は混み合っている
                    if hits.fetch_add(1, Ordering::SeqCst) == 0 {
                        ("503 Service Unavailable", r#"{"error":"Server busy, please retry shortly."}"#.to_string())
                    } else {
                        ok(json!({ "id": 77, "title": "雨の駅", "detail": null, "tags": [{ "name": "rain" }],
                                   "user": { "id": 5, "username": "rain-maker" } }))
                    }
                } else if line.starts_with("GET /api/v1/posts/78 ") {
                    ("503 Service Unavailable", "{}".to_string())
                } else if line.starts_with("GET /api/v1/model-versions/9 ") {
                    ok(json!({ "id": 9, "modelId": 3, "name": "v1", "baseModel": "Illustrious", "files": [],
                               "images": [
                                   { "url": "https://image.example/a.png", "type": "image" },
                                   { "url": "https://image.example/v.mp4", "type": "video" },
                                   { "url": "https://image.example/b.png", "type": "image" },
                                   { "url": "https://image.example/c.png" },
                                   { "url": "https://image.example/d.png", "type": "image" },
                                   { "url": "https://image.example/e.png", "type": "image" }
                               ] }))
                } else {
                    ("404 Not Found", "{}".to_string())
                };
                let retry = if status.starts_with("503") { "Retry-After: 0\r\n" } else { "" };
                let head = format!(
                    "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\n{retry}Connection: close\r\n\r\n",
                    body.len()
                );
                let _ = stream.write_all(head.as_bytes()).await;
                let _ = stream.write_all(body.as_bytes()).await;
                let _ = stream.shutdown().await;
            });
        }
    });
    (format!("http://{addr}"), busy_hits)
}

fn ids(list: &[kiln_core::civitai_page::ImageGen]) -> Vec<u64> {
    list.iter().map(|g| g.image_id).collect()
}

#[tokio::test]
async fn post_images_merge_what_the_token_hides_and_adds() {
    let (base, _) = spawn().await;
    // トークンなし: 公開の一覧（id の順）
    let anon = CivitaiClient::new(&base, None);
    assert_eq!(ids(&anon.post_images(31).await.unwrap()), vec![11, 12, 13]);
    // トークンあり: 両方を合わせる（トークンで抜ける 12・13 も、トークンでだけ見える 14 も入る）
    let signed = CivitaiClient::new(&base, Some("test-token".into()));
    assert_eq!(ids(&signed.post_images(31).await.unwrap()), vec![11, 12, 13, 14]);
    // トークンを送ったほうが失敗しても、取れたほうを使う
    assert_eq!(ids(&signed.post_images(32).await.unwrap()), vec![21]);
}

#[tokio::test]
async fn retries_when_civitai_is_busy() {
    let (base, hits) = spawn().await;
    let c = CivitaiClient::new(&base, None);
    let post = c.post(77).await.unwrap().unwrap();
    assert_eq!((post.title.as_str(), post.username.as_deref()), ("雨の駅", Some("rain-maker")));
    assert_eq!(hits.load(Ordering::SeqCst), 2, "503 のあと 1 回やり直す");
    // ずっと混み合っていれば、やり直したうえで「混み合っています」と伝える
    let err = c.post(78).await.unwrap_err();
    assert!(matches!(err, CivitaiError::Busy(503)), "{err:?}");
    assert!(err.to_string().contains("混み合っています"));
}

#[tokio::test]
async fn keeps_four_example_images_of_a_version() {
    let (base, _) = spawn().await;
    let (ver, model_id) = CivitaiClient::new(&base, None).version(9).await.unwrap();
    assert_eq!(model_id, 3);
    // 動画は飛ばし、先頭から 4 枚
    assert_eq!(
        ver.previews,
        ["a", "b", "c", "d"].map(|n| format!("https://image.example/{n}.png"))
    );
    assert_eq!(ver.preview_url.as_deref(), Some("https://image.example/a.png"));
}
