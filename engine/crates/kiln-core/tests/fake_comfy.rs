//! 偽の ComfyUI サーバーを立てて、投入 → 完了待ち → 画像取得 → メタデータ読み取りを通しで確かめる。

use std::sync::{
    Arc,
    atomic::{AtomicUsize, Ordering},
};
use std::time::Duration;

use kiln_core::{
    comfy::{ComfyClient, ComfyError, WaitPolicy},
    metadata,
    workflow::{GenParams, Workflow},
};
use serde_json::{Value, json};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use tokio::sync::Mutex;

#[derive(Default)]
struct FakeState {
    /// 履歴を何回目の問い合わせで「完了」にするか
    ready_after: usize,
    history_calls: AtomicUsize,
    last_prompt: Mutex<Option<Value>>,
    fail: bool,
    /// 最初の何回の履歴の問い合わせを、返事を遅らせるか（重い処理の最中のまね）
    slow_history: usize,
    slow_ms: u64,
    /// `/queue` の答え: "running"・"pending"・"none"（空）。None なら 404（古い ComfyUI のまね）
    queue: Option<&'static str>,
    /// 取り消し（`POST /queue` の delete）・中断（`POST /interrupt`）された回数
    deletes: AtomicUsize,
    interrupts: AtomicUsize,
}

fn png_with_prompt(prompt: &Value) -> Vec<u8> {
    fn crc32(data: &[u8]) -> u32 {
        let mut crc = 0xFFFF_FFFFu32;
        for &b in data {
            crc ^= b as u32;
            for _ in 0..8 {
                crc = if crc & 1 != 0 {
                    (crc >> 1) ^ 0xEDB8_8320
                } else {
                    crc >> 1
                };
            }
        }
        !crc
    }
    let mut out = vec![0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];
    let mut push = |kind: &[u8], data: &[u8]| {
        out.extend((data.len() as u32).to_be_bytes());
        let mut body = kind.to_vec();
        body.extend(data);
        out.extend(&body);
        out.extend(crc32(&body).to_be_bytes());
    };
    push(b"IHDR", &[0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
    let mut text = b"prompt\0".to_vec();
    text.extend(prompt.to_string().as_bytes());
    push(b"tEXt", &text);
    push(b"IEND", &[]);
    out
}

async fn respond(stream: &mut tokio::net::TcpStream, status: &str, ctype: &str, body: &[u8]) {
    let head = format!(
        "HTTP/1.1 {status}\r\nContent-Type: {ctype}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    );
    // 待ちきれずに切られた問い合わせ（返事を遅らせたとき）には書けないので、失敗は気にしない
    let _ = stream.write_all(head.as_bytes()).await;
    let _ = stream.write_all(body).await;
}

async fn spawn_fake(state: Arc<FakeState>) -> String {
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    let addr = listener.local_addr().unwrap();
    tokio::spawn(async move {
        loop {
            let (mut stream, _) = listener.accept().await.unwrap();
            let state = state.clone();
            tokio::spawn(async move {
                let mut buf = vec![0u8; 1 << 20];
                let mut len = 0;
                // ヘッダーと本文を読み切る
                loop {
                    let n = stream.read(&mut buf[len..]).await.unwrap();
                    len += n;
                    let text = String::from_utf8_lossy(&buf[..len]);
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
                            break;
                        }
                    } else if n == 0 {
                        break;
                    }
                }
                let req = String::from_utf8_lossy(&buf[..len]).to_string();
                let line = req.lines().next().unwrap_or("");
                let body = req.split("\r\n\r\n").nth(1).unwrap_or("");

                if line.starts_with("POST /prompt") {
                    let v: Value = serde_json::from_str(body).unwrap();
                    if v["prompt"]["4"]["inputs"]["ckpt_name"] == "missing.safetensors" {
                        let err = json!({"error": {"message": "Value not in list: ckpt_name"}});
                        return respond(
                            &mut stream,
                            "400 Bad Request",
                            "application/json",
                            err.to_string().as_bytes(),
                        )
                        .await;
                    }
                    *state.last_prompt.lock().await = Some(v["prompt"].clone());
                    let ok = json!({"prompt_id": "p-1", "number": 0, "node_errors": {}});
                    respond(
                        &mut stream,
                        "200 OK",
                        "application/json",
                        ok.to_string().as_bytes(),
                    )
                    .await;
                } else if line.starts_with("GET /queue") && state.queue.is_some() {
                    let item = json!([0, "p-1", {}, {}, []]);
                    let body = match state.queue {
                        Some("running") => json!({"queue_running": [item], "queue_pending": []}),
                        Some("pending") => json!({"queue_running": [[0, "other", {}, {}, []]], "queue_pending": [item]}),
                        _ => json!({"queue_running": [], "queue_pending": []}),
                    };
                    respond(&mut stream, "200 OK", "application/json", body.to_string().as_bytes()).await;
                } else if line.starts_with("POST /queue") {
                    if body.contains("\"delete\"") && body.contains("p-1") {
                        state.deletes.fetch_add(1, Ordering::SeqCst);
                    }
                    respond(&mut stream, "200 OK", "application/json", b"{}").await;
                } else if line.starts_with("POST /interrupt") {
                    state.interrupts.fetch_add(1, Ordering::SeqCst);
                    respond(&mut stream, "200 OK", "application/json", b"{}").await;
                } else if line.starts_with("GET /history/p-1") {
                    let n = state.history_calls.fetch_add(1, Ordering::SeqCst) + 1;
                    if n <= state.slow_history {
                        tokio::time::sleep(Duration::from_millis(state.slow_ms)).await;
                    }
                    let body = if n < state.ready_after {
                        json!({})
                    } else if state.fail {
                        json!({"p-1": {"status": {"status_str": "error", "messages": [["execution_error", {"exception_message": "CUDA out of memory"}]]}, "outputs": {}}})
                    } else {
                        json!({"p-1": {"status": {"status_str": "success", "completed": true}, "outputs": {
                            "9": {"images": [{"filename": "kiln_00001_.png", "subfolder": "", "type": "output"}]},
                            "kiln_tagger": {"tags": ["1girl, umbrella, rain, solo"]}
                        }}})
                    };
                    respond(
                        &mut stream,
                        "200 OK",
                        "application/json",
                        body.to_string().as_bytes(),
                    )
                    .await;
                } else if line.starts_with("GET /view?filename=kiln_00001_.png") {
                    let prompt = state.last_prompt.lock().await.clone().unwrap();
                    respond(
                        &mut stream,
                        "200 OK",
                        "image/png",
                        &png_with_prompt(&prompt),
                    )
                    .await;
                } else if line.starts_with("GET /object_info/WD14Tagger%7Cpysssss") {
                    let s = json!({"WD14Tagger|pysssss": {"input": {"required": {"model": [["wd-eva02-large-tagger-v3"]]}}}});
                    respond(
                        &mut stream,
                        "200 OK",
                        "application/json",
                        s.to_string().as_bytes(),
                    )
                    .await;
                } else if line.starts_with("POST /upload/image") {
                    // フォームの項目がそろっていることを確かめてから受け付ける
                    let ok = req.contains("name=\"image\"; filename=\"0001.png\"")
                        && req.contains("name=\"overwrite\"")
                        && req.contains("kiln-up");
                    if ok {
                        let s =
                            json!({"name": "0001.png", "subfolder": "kiln-up", "type": "input"});
                        respond(
                            &mut stream,
                            "200 OK",
                            "application/json",
                            s.to_string().as_bytes(),
                        )
                        .await;
                    } else {
                        respond(&mut stream, "400 Bad Request", "text/plain", b"bad form").await;
                    }
                } else if line.starts_with("GET /object_info/UpscaleModelLoader") {
                    let s = json!({"UpscaleModelLoader": {"input": {"required": {"model_name": [["4x-UltraSharp.pth", "RealESRGAN_x2.pth"]]}}}});
                    respond(
                        &mut stream,
                        "200 OK",
                        "application/json",
                        s.to_string().as_bytes(),
                    )
                    .await;
                } else if line.starts_with("GET /system_stats") {
                    let s = json!({"system": {"comfyui_version": "0.3.60"}, "devices": [{"name": "cuda:0 test", "vram_total": 16, "vram_free": 8}]});
                    respond(
                        &mut stream,
                        "200 OK",
                        "application/json",
                        s.to_string().as_bytes(),
                    )
                    .await;
                } else {
                    respond(&mut stream, "404 Not Found", "text/plain", b"not found").await;
                }
            });
        }
    });
    format!("http://{addr}")
}

fn params() -> GenParams {
    GenParams {
        positive: "1girl, rain".into(),
        negative: "lowres".into(),
        seed: 1234,
        ..Default::default()
    }
}

#[tokio::test]
async fn fires_one_image_end_to_end() {
    let state = Arc::new(FakeState {
        ready_after: 3,
        ..Default::default()
    });
    let client = ComfyClient::new(spawn_fake(state.clone()).await, "kiln-test");

    let stats = client.system_stats().await.unwrap();
    assert_eq!(stats.devices[0].name, "cuda:0 test");

    let graph = Workflow::default_txt2img().apply(&params());
    let id = client.queue_prompt(&graph).await.unwrap();
    assert_eq!(id, "p-1");

    let images = client
        .wait_for_images(&id, Duration::from_millis(10), Duration::from_secs(5))
        .await
        .unwrap();
    assert_eq!(
        state.history_calls.load(Ordering::SeqCst),
        3,
        "完了するまで問い合わせを続ける"
    );

    let bytes = client.fetch_image(&images[0]).await.unwrap();
    let meta = metadata::extract(&bytes).unwrap();
    let summary = metadata::summarize_comfy(meta.comfy_prompt.as_ref().unwrap()).unwrap();
    assert_eq!(summary.seed, Some(1234));
    assert_eq!(summary.positive.as_deref(), Some("1girl, rain"));
}

#[tokio::test]
async fn tagger_output_feeds_the_quality_gate() {
    use kiln_core::{
        gate::{self, Evidence, GateConfig},
        workflow::{TAGGER_NODE_ID, TaggerOptions},
    };
    let state = Arc::new(FakeState {
        ready_after: 1,
        ..Default::default()
    });
    let client = ComfyClient::new(spawn_fake(state.clone()).await, "kiln-test");

    let models = client.tagger_models().await.unwrap();
    assert_eq!(models, vec!["wd-eva02-large-tagger-v3"]);

    let p = GenParams {
        positive: "masterpiece, 1girl, umbrella, rain, night".into(),
        ..params()
    };
    let t = TaggerOptions {
        model: models[0].clone(),
        threshold: 0.35,
        character_threshold: 0.85,
        declared: Vec::new(),
    };
    let graph = Workflow::default_txt2img().apply_with_tagger(&p, &t);
    let result = client
        .run_to_completion(&graph, Duration::from_millis(10), Duration::from_secs(5))
        .await
        .unwrap();
    let tags = result.tags.unwrap();
    assert_eq!(tags, vec!["1girl", "umbrella", "rain", "solo"]);
    // 投入したグラフにタガーが入っていた
    assert!(
        state
            .last_prompt
            .lock()
            .await
            .as_ref()
            .unwrap()
            .get(TAGGER_NODE_ID)
            .is_some()
    );

    // 1girl, umbrella, rain, night のうち3つが見つかった（75%）→ 基準 60% を超えるので焼き上がり
    let ev = Evidence {
        detected_tags: Some(tags.into_iter().map(|t| (t, 1.0)).collect()),
        ..Default::default()
    };
    let v = gate::evaluate(&p.positive, &[], &ev, &GateConfig::default());
    assert_eq!(gate::verdict_kind(&v), "fired");
    // 重要タグ night が見つからなければ素焼き
    let v = gate::evaluate(
        &p.positive,
        &["night".to_string()],
        &ev,
        &GateConfig::default(),
    );
    assert_eq!(gate::verdict_kind(&v), "bisque");
}

#[tokio::test]
async fn reports_rejection_and_execution_errors() {
    let state = Arc::new(FakeState {
        ready_after: 1,
        fail: true,
        ..Default::default()
    });
    let client = ComfyClient::new(spawn_fake(state).await, "kiln-test");

    let bad = Workflow::default_txt2img().apply(&GenParams {
        checkpoint: Some("missing.safetensors".into()),
        ..params()
    });
    match client.queue_prompt(&bad).await {
        Err(ComfyError::Rejected(msg)) => assert!(msg.contains("ckpt_name")),
        other => panic!("投入は拒否されるはず: {other:?}"),
    }

    let id = client
        .queue_prompt(&Workflow::default_txt2img().apply(&params()))
        .await
        .unwrap();
    match client
        .wait_for_images(&id, Duration::from_millis(10), Duration::from_secs(5))
        .await
    {
        Err(ComfyError::ExecutionFailed(msg)) => assert_eq!(msg, "CUDA out of memory"),
        other => panic!("実行エラーになるはず: {other:?}"),
    }
}

#[tokio::test]
async fn times_out_and_reports_unreachable() {
    let state = Arc::new(FakeState {
        ready_after: usize::MAX,
        ..Default::default()
    });
    let client = ComfyClient::new(spawn_fake(state).await, "kiln-test");
    let id = client
        .queue_prompt(&Workflow::default_txt2img().apply(&params()))
        .await
        .unwrap();
    assert!(matches!(
        client
            .wait_for_images(&id, Duration::from_millis(10), Duration::from_millis(50))
            .await,
        Err(ComfyError::Timeout(_))
    ));

    let nowhere = ComfyClient::new("http://127.0.0.1:1", "kiln-test");
    assert!(matches!(
        nowhere.system_stats().await,
        Err(ComfyError::Unreachable(_))
    ));
}

/// 返事を遅らせる偽の ComfyUI と、それを待つ決まりを短くしたクライアント
async fn busy_client(state: Arc<FakeState>, wait: WaitPolicy) -> (ComfyClient, String) {
    let client = ComfyClient::new(spawn_fake(state).await, "kiln-test")
        .with_request_timeout(Duration::from_millis(100))
        .with_wait_policy(wait);
    let id = client
        .queue_prompt(&Workflow::default_txt2img().apply(&params()))
        .await
        .unwrap();
    (client, id)
}

#[tokio::test]
async fn keeps_waiting_while_comfyui_is_too_busy_to_answer() {
    // モデルの読み込み中など、問い合わせが時間切れになっても止めずに待つ（前は「接続できません」で焼成が止まった）
    let state = Arc::new(FakeState {
        ready_after: 3,
        slow_history: 2,
        slow_ms: 400,
        ..Default::default()
    });
    let wait = WaitPolicy { busy_grace: Duration::from_secs(5), ..Default::default() };
    let (client, id) = busy_client(state.clone(), wait).await;
    let images = client
        .wait_for_images(&id, Duration::from_millis(10), Duration::from_secs(5))
        .await
        .unwrap();
    assert_eq!(images[0].filename, "kiln_00001_.png");
    assert!(state.history_calls.load(Ordering::SeqCst) >= 3);
}

#[tokio::test]
async fn gives_up_when_comfyui_stays_silent_too_long() {
    let state = Arc::new(FakeState {
        ready_after: usize::MAX,
        slow_history: usize::MAX,
        slow_ms: 400,
        ..Default::default()
    });
    let wait = WaitPolicy { busy_grace: Duration::from_millis(300), ..Default::default() };
    let (client, id) = busy_client(state, wait).await;
    assert!(matches!(
        client.wait_for_images(&id, Duration::from_millis(10), Duration::from_secs(5)).await,
        Err(ComfyError::NotResponding(1))
    ));
}

#[tokio::test]
async fn does_not_count_the_time_waiting_in_the_queue() {
    // ほかの生成の後ろで順番を待っている間は、生成の時間の上限に数えない
    let state = Arc::new(FakeState {
        ready_after: 30,
        queue: Some("pending"),
        ..Default::default()
    });
    let wait = WaitPolicy { queue_check_every: Duration::from_millis(5), ..Default::default() };
    let (client, id) = busy_client(state, wait).await;
    let images = client
        .wait_for_images(&id, Duration::from_millis(10), Duration::from_millis(60))
        .await
        .unwrap();
    assert_eq!(images.len(), 1);
}

#[tokio::test]
async fn reports_a_prompt_that_vanished_from_comfyui() {
    let state = Arc::new(FakeState {
        ready_after: usize::MAX,
        queue: Some("none"),
        ..Default::default()
    });
    let wait = WaitPolicy { queue_check_every: Duration::from_millis(5), ..Default::default() };
    let (client, id) = busy_client(state, wait).await;
    assert!(matches!(
        client.wait_for_images(&id, Duration::from_millis(10), Duration::from_secs(5)).await,
        Err(ComfyError::Lost)
    ));
}

#[tokio::test]
async fn cancels_the_prompt_it_stopped_waiting_for() {
    // 待つのをやめた生成は、実行中なら中断する（見放した生成が次の生成を待たせないように）
    let state = Arc::new(FakeState {
        ready_after: usize::MAX,
        queue: Some("running"),
        ..Default::default()
    });
    let wait = WaitPolicy { queue_check_every: Duration::from_millis(5), ..Default::default() };
    let (client, id) = busy_client(state.clone(), wait).await;
    assert!(matches!(
        client.wait_for_images(&id, Duration::from_millis(10), Duration::from_millis(80)).await,
        Err(ComfyError::Timeout(_))
    ));
    assert_eq!(state.interrupts.load(Ordering::SeqCst), 1);

    // 順番待ちなら、順番待ちから外す
    let pending = Arc::new(FakeState { queue: Some("pending"), ..Default::default() });
    let (client, id) = busy_client(pending.clone(), WaitPolicy::default()).await;
    client.cancel_prompt(&id).await;
    assert_eq!(pending.deletes.load(Ordering::SeqCst), 1);
    assert_eq!(pending.interrupts.load(Ordering::SeqCst), 0);
}

#[tokio::test]
async fn uploads_an_image_and_lists_upscale_models() {
    let state = Arc::new(FakeState::default());
    let client = ComfyClient::new(spawn_fake(state).await, "kiln-test");
    let models = client.list_upscale_models().await.unwrap();
    assert_eq!(models, vec!["4x-UltraSharp.pth", "RealESRGAN_x2.pth"]);
    let name = client
        .upload_image(b"\x89PNG fake".to_vec(), "0001.png", "kiln-up")
        .await
        .unwrap();
    assert_eq!(name, "kiln-up/0001.png");
    let graph = kiln_core::workflow::upscale_graph(&name, &models[0], "kiln/up");
    assert_eq!(graph["1"]["inputs"]["image"], "kiln-up/0001.png");
}
