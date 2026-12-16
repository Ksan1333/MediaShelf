//! 偽の Ollama / OpenAI 互換サーバーを立てて、本文づくりとモデル一覧を通しで確かめる。

use kiln_core::{
    llm::{self, LlmConfig, LlmError, LlmProvider},
    prompt::BaseModel,
};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;

async fn read_request(stream: &mut tokio::net::TcpStream) -> String {
    let mut buf = vec![0u8; 1 << 16];
    let mut len = 0;
    loop {
        let n = stream.read(&mut buf[len..]).await.unwrap();
        len += n;
        let text = String::from_utf8_lossy(&buf[..len]).to_string();
        if let Some(end) = text.find("\r\n\r\n") {
            let cl = text
                .lines()
                .find_map(|l| {
                    l.to_ascii_lowercase()
                        .strip_prefix("content-length:")
                        .map(|v| v.trim().parse::<usize>().unwrap())
                })
                .unwrap_or(0);
            if len >= end + 4 + cl || n == 0 {
                return text;
            }
        } else if n == 0 {
            return text;
        }
    }
}

/// `/api/chat` などに決まった応答を返すサーバー。受け取ったリクエスト本文は検査用に返す。
async fn spawn(reply: Value) -> (String, tokio::sync::mpsc::Receiver<Value>) {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    let (tx, rx) = tokio::sync::mpsc::channel(4);
    tokio::spawn(async move {
        loop {
            let (mut stream, _) = listener.accept().await.unwrap();
            let req = read_request(&mut stream).await;
            let line = req.lines().next().unwrap_or("").to_string();
            let body_text = req.split("\r\n\r\n").nth(1).unwrap_or("").to_string();
            let out = if line.starts_with("GET /api/tags") {
                json!({"models": [{"name": "qwen3:8b"}, {"name": "gemma3:4b"}]})
            } else if line.starts_with("GET /v1/models") {
                json!({"data": [{"id": "local-model"}]})
            } else {
                if let Ok(v) = serde_json::from_str(&body_text) {
                    let _ = tx.send(v).await;
                }
                reply.clone()
            };
            let body = out.to_string();
            let head = format!(
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                body.len()
            );
            stream.write_all(head.as_bytes()).await.unwrap();
            stream.write_all(body.as_bytes()).await.unwrap();
        }
    });
    (format!("http://{addr}"), rx)
}

#[tokio::test]
async fn ollama_draft_end_to_end() {
    let content = json!({"body": "best quality, 1girl, holding umbrella, train station, night, rain", "note": "雨の夜の駅"}).to_string();
    let (url, mut seen) =
        spawn(json!({"message": {"role": "assistant", "content": content}})).await;
    let cfg = LlmConfig {
        base_url: url,
        model: "qwen3:8b".into(),
        ..Default::default()
    };

    let d = llm::draft(&cfg, BaseModel::Illustrious, "雨の夜の駅で傘を差す女性")
        .await
        .unwrap();
    assert_eq!(
        d.body,
        "1girl, holding umbrella, train station, night, rain"
    );
    assert_eq!(d.note.as_deref(), Some("雨の夜の駅"));

    let sent = seen.recv().await.unwrap();
    assert_eq!(sent["model"], "qwen3:8b");
    assert_eq!(sent["format"], "json");
    assert_eq!(sent["messages"][1]["content"], "雨の夜の駅で傘を差す女性");

    assert_eq!(
        llm::list_models(&cfg).await.unwrap(),
        vec!["qwen3:8b", "gemma3:4b"]
    );
}

#[tokio::test]
async fn openai_compatible_draft_and_models() {
    let (url, _seen) = spawn(json!({"choices": [{"message": {"content": "{\"body\": \"A cabin in a misty forest.\"}"}}]})).await;
    let cfg = LlmConfig {
        provider: LlmProvider::OpenAiCompatible,
        base_url: url,
        model: "local-model".into(),
        unload_after: false,
    };
    assert_eq!(
        llm::draft(&cfg, BaseModel::Flux, "霧の森の小屋")
            .await
            .unwrap()
            .body,
        "A cabin in a misty forest."
    );
    assert_eq!(llm::list_models(&cfg).await.unwrap(), vec!["local-model"]);
}

#[tokio::test]
async fn unreachable_server_is_reported() {
    let cfg = LlmConfig {
        base_url: "http://127.0.0.1:1".into(),
        model: "x".into(),
        ..Default::default()
    };
    assert!(matches!(
        llm::draft(&cfg, BaseModel::Sdxl, "x").await,
        Err(LlmError::Unreachable(_))
    ));
}

#[tokio::test]
async fn revise_returns_several_cleaned_options() {
    let content = json!({"items": [
        {"body": "1girl, holding umbrella, rain, night, train station", "note": "傘を前に出しました"},
        {"body": "best quality, 1girl, umbrella, rain, neon lights", "note": "ネオンを足しました"}
    ]})
    .to_string();
    let (url, mut seen) =
        spawn(json!({"message": {"role": "assistant", "content": content}})).await;
    let cfg = LlmConfig {
        base_url: url,
        model: "qwen3:8b".into(),
        ..Default::default()
    };
    let req = llm::ReviseRequest {
        mode: llm::ReviseMode::Improve,
        body: "1girl, rain, umbrella".into(),
        instruction: String::new(),
        issues: vec!["指示したタグが出ていません: umbrella".into()],
        count: 2,
    };
    let out = llm::revise(&cfg, BaseModel::Illustrious, &req)
        .await
        .unwrap();
    assert_eq!(out.len(), 2);
    assert_eq!(out[1].body, "1girl, umbrella, rain, neon lights");
    let sent = seen.recv().await.unwrap();
    assert!(
        sent["messages"][1]["content"]
            .as_str()
            .unwrap()
            .contains("umbrella")
    );

    let empty = llm::ReviseRequest {
        body: "  ".into(),
        ..req
    };
    assert!(
        llm::revise(&cfg, BaseModel::Illustrious, &empty)
            .await
            .is_err()
    );
}

#[tokio::test]
async fn reviews_an_image_with_a_vision_model() {
    let content =
        json!({"score": 3, "follows": false, "issues": ["傘がない"], "note": "雨は出ている"})
            .to_string();
    let (url, mut seen) =
        spawn(json!({"message": {"role": "assistant", "content": content}})).await;
    let cfg = LlmConfig {
        base_url: url,
        model: "text-model".into(),
        ..Default::default()
    };
    let png = kiln_core::export::encode_png(&image::DynamicImage::new_rgb8(32, 48), &[]).unwrap();
    let r = llm::review(&cfg, "qwen2.5vl:7b", "1girl, umbrella, rain", &png)
        .await
        .unwrap();
    assert_eq!((r.score, r.follows), (3, false));
    assert_eq!(r.issues, ["傘がない"]);
    let sent = seen.recv().await.unwrap();
    assert_eq!(
        sent["model"], "qwen2.5vl:7b",
        "本文づくりとは別のモデルを使う"
    );
    assert!(
        !sent["messages"][1]["images"][0]
            .as_str()
            .unwrap()
            .is_empty()
    );

    assert!(matches!(
        llm::review(&cfg, " ", "x", &png).await,
        Err(LlmError::NoModel)
    ));
}
