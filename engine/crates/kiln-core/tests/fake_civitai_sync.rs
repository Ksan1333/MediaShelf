//! 偽の Civitai サーバー（サイトの内部の API・tRPC）で、コレクションに入れる・👍 を付ける流れを確かめる。

use std::{
    collections::HashSet,
    sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
    },
    time::Duration,
};

use kiln_core::{
    civitai::{CivitaiClient, CivitaiError, CollectKind},
    civitai_sync::{LikeReport, like_images},
};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use tokio::sync::Mutex;

#[derive(Default)]
struct Server {
    /// サーバーの上で 👍 が付いている画像
    liked: HashSet<u64>,
    /// 付いているのに、確かめると付いていないように見える画像（読み取りの遅れ）
    stale: HashSet<u64>,
    /// 👍 の付け外しで権限がないと断る
    no_social_scope: bool,
    /// 自分の 👍 を読むのを、権限がないと断る
    no_read_scope: bool,
    /// 次の 👍 の付け外しを、回数の制限で断る
    rate_limit_next: bool,
    /// 呼ばれた手続きと、入力
    calls: Vec<(String, Value)>,
}

fn ok(v: Value) -> (u16, Value) {
    (200, json!({"result": {"data": {"json": v}}}))
}

fn trpc_err(status: u16, code: &str, msg: &str) -> (u16, Value) {
    (status, json!({"error": {"json": {"message": msg, "code": -1, "data": {"code": code, "httpStatus": status}}}}))
}

fn handle(st: &mut Server, method: &str, procedure: &str, input: Value) -> (u16, Value) {
    st.calls.push((procedure.to_string(), input.clone()));
    match (method, procedure) {
        ("GET", "reaction.getMyImageReactions") => {
            if st.no_read_scope {
                return trpc_err(403, "FORBIDDEN", "Your API key does not have the required scope for this action");
            }
            let mut out = serde_json::Map::new();
            for id in input["imageIds"].as_array().unwrap().iter().filter_map(Value::as_u64) {
                if st.liked.contains(&id) && !st.stale.contains(&id) {
                    out.insert(id.to_string(), json!(["Like"]));
                }
            }
            ok(Value::Object(out))
        }
        ("POST", "reaction.toggle") => {
            if st.no_social_scope {
                return trpc_err(403, "FORBIDDEN", "Your API key does not have the required scope for this action");
            }
            if st.rate_limit_next {
                st.rate_limit_next = false;
                return trpc_err(429, "TOO_MANY_REQUESTS", "Rate limit exceeded");
            }
            assert_eq!((input["entityType"].as_str(), input["reaction"].as_str()), (Some("image"), Some("Like")));
            let id = input["entityId"].as_u64().unwrap();
            if st.liked.remove(&id) {
                ok(json!("removed"))
            } else {
                st.liked.insert(id);
                ok(json!("created"))
            }
        }
        ("POST", "collection.bulkSaveItems") => ok(json!({"status": "added"})),
        ("POST", "collection.upsert") => ok(json!({
            "id": 99, "name": input["name"], "type": input["type"], "mode": null, "read": input["read"], "userId": 5, "isOwner": true
        })),
        _ => (404, json!({"error": {"json": {"message": "no such procedure", "data": {"code": "NOT_FOUND"}}}})),
    }
}

async fn spawn(st: Server) -> (String, Arc<Mutex<Server>>) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    let state = Arc::new(Mutex::new(st));
    let shared = state.clone();
    tokio::spawn(async move {
        loop {
            let (mut stream, _) = listener.accept().await.unwrap();
            let state = shared.clone();
            tokio::spawn(async move {
                let mut buf: Vec<u8> = Vec::new();
                let mut chunk = vec![0u8; 8192];
                let head_end = loop {
                    let n = stream.read(&mut chunk).await.unwrap();
                    if n == 0 {
                        return;
                    }
                    buf.extend_from_slice(&chunk[..n]);
                    if let Some(p) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                        break p + 4;
                    }
                };
                let head = String::from_utf8_lossy(&buf[..head_end]).to_string();
                let lower = head.to_ascii_lowercase();
                let length: usize = lower
                    .lines()
                    .find_map(|l| l.strip_prefix("content-length:"))
                    .and_then(|v| v.trim().parse().ok())
                    .unwrap_or(0);
                while buf.len() < head_end + length {
                    let n = stream.read(&mut chunk).await.unwrap();
                    if n == 0 {
                        break;
                    }
                    buf.extend_from_slice(&chunk[..n]);
                }
                let mut parts = head.lines().next().unwrap_or("").split(' ');
                let method = parts.next().unwrap_or("").to_string();
                let url = reqwest::Url::parse(&format!("http://x{}", parts.next().unwrap_or("/"))).unwrap();
                let procedure = url.path().trim_start_matches("/api/trpc/").to_string();
                let wrapped: Value = if method == "GET" {
                    url.query_pairs()
                        .find(|(k, _)| k == "input")
                        .and_then(|(_, v)| serde_json::from_str(&v).ok())
                        .unwrap_or(Value::Null)
                } else {
                    serde_json::from_slice(&buf[head_end..]).unwrap_or(Value::Null)
                };
                let (status, body) = if !lower.contains("authorization: bearer test-token") {
                    trpc_err(401, "UNAUTHORIZED", "")
                } else {
                    handle(&mut *state.lock().await, &method, &procedure, wrapped["json"].clone())
                };
                let body = body.to_string();
                let head = format!(
                    "HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                    body.len()
                );
                let _ = stream.write_all(head.as_bytes()).await;
                let _ = stream.write_all(body.as_bytes()).await;
            });
        }
    });
    (format!("http://{addr}"), state)
}

/// 間をあける代わりに、呼ばれた回数を数える。
async fn like(base: &str, ids: &[u64]) -> (LikeReport, usize) {
    let client = CivitaiClient::new(base, Some("test-token".into()));
    let paced = AtomicUsize::new(0);
    let r = like_images(
        &client,
        ids,
        || {
            paced.fetch_add(1, Ordering::SeqCst);
            std::future::ready(())
        },
        Duration::ZERO,
    )
    .await;
    (r, paced.load(Ordering::SeqCst))
}

fn toggles(st: &Server) -> usize {
    st.calls.iter().filter(|(p, _)| p == "reaction.toggle").count()
}

#[tokio::test]
async fn likes_only_what_is_not_liked_and_puts_back_what_it_took_off() {
    let (base, state) = spawn(Server {
        liked: HashSet::from([2, 3]),
        stale: HashSet::from([3]),
        ..Default::default()
    })
    .await;
    let (r, paced) = like(&base, &[1, 2, 3, 4, 1]).await;
    // 2 は付いていたのでそのまま。3 は確かめたときに付いていないように見え、外してしまったので付け直す
    assert_eq!(r, LikeReport { liked: 2, already: 2, failed: 0, error: None });
    let st = state.lock().await;
    assert_eq!(st.liked, HashSet::from([1, 2, 3, 4]));
    assert_eq!(toggles(&st), 4, "1・3・3（付け直し）・4");
    assert_eq!(paced, 4, "付け外しのたびに間をあける");
}

#[tokio::test]
async fn retries_once_after_the_rate_limit() {
    let (base, state) = spawn(Server { rate_limit_next: true, ..Default::default() }).await;
    let (r, _) = like(&base, &[5, 6]).await;
    assert_eq!((r.liked, r.failed), (2, 0));
    assert_eq!(state.lock().await.liked, HashSet::from([5, 6]));
}

#[tokio::test]
async fn stops_when_the_key_cannot_like() {
    let (base, state) = spawn(Server { no_social_scope: true, ..Default::default() }).await;
    let (r, _) = like(&base, &[7, 8, 9]).await;
    assert_eq!((r.liked, r.failed), (0, 3));
    assert!(r.error.as_deref().unwrap().contains("Social の Write"), "{:?}", r.error);
    assert_eq!(toggles(&*state.lock().await), 1, "同じ理由で断られるので、続けない");
}

#[tokio::test]
async fn does_not_toggle_without_knowing_what_is_liked() {
    let (base, state) = spawn(Server {
        liked: HashSet::from([10]),
        no_read_scope: true,
        ..Default::default()
    })
    .await;
    let (r, paced) = like(&base, &[10, 11]).await;
    assert_eq!((r.liked, r.failed, paced), (0, 2, 0));
    assert!(r.error.as_deref().unwrap().contains("Profile & Settings"), "{:?}", r.error);
    let st = state.lock().await;
    assert_eq!(toggles(&st), 0, "付いている 10 を外さない");
    assert!(st.liked.contains(&10));
}

#[tokio::test]
async fn collects_in_chunks_and_creates_private_collections() {
    let (base, state) = spawn(Server::default()).await;
    let client = CivitaiClient::new(&base, Some("test-token".into()));
    let ids: Vec<u64> = (1..=150).collect();
    client.collect(12, CollectKind::Image, &ids).await.unwrap();
    client.collect(13, CollectKind::Model, &[4201]).await.unwrap();
    let c = client.create_collection("参考画像", CollectKind::Image).await.unwrap();
    assert_eq!((c.id, c.name.as_str(), c.kind.as_str(), c.read.as_str()), (99, "参考画像", "Image", "Private"));

    let st = state.lock().await;
    let saves: Vec<&Value> = st.calls.iter().filter(|(p, _)| p == "collection.bulkSaveItems").map(|(_, v)| v).collect();
    assert_eq!(saves.len(), 3);
    assert_eq!((saves[0]["collectionId"].as_u64(), saves[0]["imageIds"].as_array().map(Vec::len)), (Some(12), Some(100)));
    assert_eq!(saves[1]["imageIds"].as_array().map(Vec::len), Some(50));
    assert_eq!((saves[2]["collectionId"].as_u64(), saves[2]["modelIds"].clone()), (Some(13), json!([4201])));
    let upsert = &st.calls.iter().find(|(p, _)| p == "collection.upsert").unwrap().1;
    assert_eq!(upsert["write"], "Private");
}

#[tokio::test]
async fn writes_need_a_valid_token() {
    let (base, _) = spawn(Server::default()).await;
    let none = CivitaiClient::new(&base, None);
    assert!(matches!(none.collect(1, CollectKind::Image, &[1]).await, Err(CivitaiError::NeedAccountToken)));
    let wrong = CivitaiClient::new(&base, Some("other".into()));
    assert!(matches!(wrong.toggle_like(1).await, Err(CivitaiError::TokenRejected)));
}
