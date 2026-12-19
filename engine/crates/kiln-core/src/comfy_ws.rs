//! ComfyUI の WebSocket（`/ws`）で、生成の進み具合（サンプラーのステップ）を受け取る。
//!
//! ComfyUI は、`/prompt` に送った `client_id` と同じ `clientId` でつないだ WebSocket に、
//! `progress`（`{"value": 5, "max": 28, "prompt_id": "…", "node": "3"}`）などの知らせを送る。
//! ここには、受け取るだけの最小限の WebSocket（ping には pong を返す。https の ComfyUI には使わない）と、
//! ステップから 1 枚の進み具合を見積もる計算を置く。

use serde_json::Value;
use std::collections::HashMap;
use std::io::{self, Read, Write};
use std::net::{Shutdown, TcpStream, ToSocketAddrs};
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

/// ComfyUI からの知らせ（進み具合に使うものだけ）。
#[derive(Debug, Clone, PartialEq)]
pub enum WsMessage {
    /// ノードのステップ（サンプラー・タイルごとの拡大など）
    Progress {
        prompt_id: Option<String>,
        node: Option<String>,
        value: f64,
        max: f64,
    },
    /// 実行しているノードが変わった（`node` が None なら、その prompt が終わった）
    Executing {
        prompt_id: Option<String>,
        node: Option<String>,
    },
    /// キャッシュから出した（実行しなかった）ノード
    Cached {
        prompt_id: Option<String>,
        nodes: Vec<String>,
    },
}

impl WsMessage {
    pub fn prompt_id(&self) -> Option<&str> {
        match self {
            Self::Progress { prompt_id, .. } | Self::Executing { prompt_id, .. } | Self::Cached { prompt_id, .. } => {
                prompt_id.as_deref()
            }
        }
    }
}

/// ノードの id（ComfyUI は文字で送るが、数で送るものにも合わせる）
fn node_id(v: Option<&Value>) -> Option<String> {
    let v = v?;
    v.as_str()
        .map(str::to_string)
        .or_else(|| v.as_u64().map(|n| n.to_string()))
}

/// WebSocket の文字の知らせを読む。進み具合に使わない知らせは None。
pub fn parse_message(text: &str) -> Option<WsMessage> {
    let v: Value = serde_json::from_str(text).ok()?;
    let data = v.get("data")?;
    let prompt_id = data
        .get("prompt_id")
        .and_then(Value::as_str)
        .map(str::to_string);
    match v.get("type")?.as_str()? {
        "progress" => Some(WsMessage::Progress {
            prompt_id,
            node: node_id(data.get("node")),
            value: data.get("value")?.as_f64()?,
            max: data.get("max")?.as_f64()?,
        }),
        "executing" => Some(WsMessage::Executing {
            prompt_id,
            node: node_id(data.get("node")),
        }),
        "execution_cached" => Some(WsMessage::Cached {
            prompt_id,
            nodes: data
                .get("nodes")
                .and_then(Value::as_array)
                .map(|a| a.iter().filter_map(|n| node_id(Some(n))).collect())
                .unwrap_or_default(),
        }),
        _ => None,
    }
}

/// 1 枚（1 つの prompt）の進み具合の見積もり。
///
/// ステップのあるノード（ワークフローで `inputs.steps` が数のサンプラー）を、ステップ数で重み付けして足し合わせる。
/// ワークフローから分からないノードが進み具合を送ってきたら（SamplerCustomAdvanced・タイルごとの拡大など）、
/// そのステップ数を重みにして足す。見せる値は戻らない（重みが増えて割合が下がっても、前の値のままにする）。
#[derive(Debug, Clone, Default)]
pub struct PromptProgress {
    /// ノード → 重み（ステップ数）
    weights: Vec<(String, f64)>,
    /// ノード → 終わった割合（0〜1）
    done: HashMap<String, f64>,
    /// 今ステップを進めているノードと、そのステップ・全体のステップ
    step: Option<(String, u32, u32)>,
    shown: f64,
}

impl PromptProgress {
    /// ワークフロー（API 形式）から、ステップのあるノードを数える。
    pub fn for_graph(graph: &Value) -> Self {
        let mut weights = Vec::new();
        // Turbo の sigma で焼くときは、もとのサンプラーは記録のためだけに残っていて、動かない（そのステップは SamplerCustom が知らせる）
        let turbo = graph.get(crate::workflow::TURBO_SAMPLER_ID).is_some();
        if turbo {
            weights.push((crate::workflow::TURBO_SAMPLER_ID.to_string(), crate::workflow::QWEN_TURBO_STEPS as f64));
        }
        for (id, n) in graph.as_object().into_iter().flatten() {
            let class = n.get("class_type").and_then(Value::as_str).unwrap_or("");
            if turbo && class == "KSampler" && id != "kiln_hires_sampler" {
                continue;
            }
            // スケジューラー（BasicScheduler など）はステップ数を持つが、自分では進まない（進むのはサンプラー）
            if class.ends_with("Scheduler") {
                continue;
            }
            let Some(steps) = n.pointer("/inputs/steps").and_then(Value::as_f64) else {
                continue;
            };
            if steps <= 0.0 {
                continue;
            }
            // KSamplerAdvanced は start_at_step から end_at_step までだけ進む
            let start = n
                .pointer("/inputs/start_at_step")
                .and_then(Value::as_f64)
                .unwrap_or(0.0);
            let end = n
                .pointer("/inputs/end_at_step")
                .and_then(Value::as_f64)
                .unwrap_or(steps)
                .min(steps);
            weights.push((id.clone(), (end - start).max(1.0)));
        }
        weights.sort_by(|a, b| a.0.cmp(&b.0));
        Self {
            weights,
            ..Default::default()
        }
    }

    pub fn apply(&mut self, msg: &WsMessage) {
        match msg {
            WsMessage::Progress { node, value, max, .. } => {
                if *max <= 0.0 {
                    return;
                }
                let node = node.clone().unwrap_or_default();
                if !self.weights.iter().any(|(id, _)| *id == node) {
                    self.weights.push((node.clone(), *max));
                }
                self.done.insert(node.clone(), (value / max).clamp(0.0, 1.0));
                self.step = Some((node, value.max(0.0).round() as u32, max.round() as u32));
            }
            WsMessage::Executing { node, .. } => {
                // ほかのノードに移った: ステップを進めていたノードは終わった
                if let Some((prev, _, _)) = &self.step {
                    if node.as_deref() != Some(prev.as_str()) {
                        self.done.insert(prev.clone(), 1.0);
                    }
                }
                // 全部終わった
                if node.is_none() {
                    for (id, _) in &self.weights {
                        self.done.insert(id.clone(), 1.0);
                    }
                }
            }
            WsMessage::Cached { nodes, .. } => {
                for n in nodes {
                    if self.weights.iter().any(|(id, _)| id == n) {
                        self.done.insert(n.clone(), 1.0);
                    }
                }
            }
        }
    }

    /// 0〜1。ステップのあるノードがなければ、終わるまで 0。
    pub fn fraction(&mut self) -> f64 {
        let total: f64 = self.weights.iter().map(|(_, w)| w).sum();
        if total > 0.0 {
            let got: f64 = self
                .weights
                .iter()
                .map(|(id, w)| w * self.done.get(id).copied().unwrap_or(0.0))
                .sum();
            self.shown = self.shown.max((got / total).clamp(0.0, 1.0));
        }
        self.shown
    }

    /// 今のノードのステップ（例: 18 / 28）
    pub fn step(&self) -> Option<(u32, u32)> {
        self.step.as_ref().map(|(_, v, m)| (*v, *m))
    }
}

/// 受け取った 1 つの枠（frame）。
struct Frame {
    fin: bool,
    opcode: u8,
    payload: Vec<u8>,
}

/// 1 つの知らせの上限（ComfyUI のプレビュー画像でも十分に収まる大きさ）
const MAX_FRAME: u64 = 64 * 1024 * 1024;

fn invalid(msg: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, msg.to_string())
}

/// 呼ぶたびに変わる 16 バイト（WebSocket の鍵と、送る枠の目隠し用。暗号の強さは要らない）
fn fresh_bytes() -> [u8; 16] {
    use std::sync::atomic::AtomicU64;
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let n = COUNTER.fetch_add(1, Ordering::Relaxed);
    let mut out = [0u8; 16];
    out[..8].copy_from_slice(&nanos.to_le_bytes());
    out[8..].copy_from_slice(&(n ^ nanos.rotate_left(17)).to_le_bytes());
    out
}

/// 受け取るだけの WebSocket（ComfyUI の `/ws`）。
pub struct WsClient {
    stream: TcpStream,
    buf: Vec<u8>,
    /// 分けて送られた知らせ（continuation）を組み立てているところ（種類, 中身）
    partial: Option<(u8, Vec<u8>)>,
}

impl WsClient {
    /// `base`（`http://127.0.0.1:8188` など）の `/ws?clientId=…` につなぐ。
    /// `poll` は読み取りを待つ長さ（その間隔で [`next_text`](Self::next_text) が止める合図を見る）。
    pub fn connect(base: &str, client_id: &str, timeout: Duration, poll: Duration) -> io::Result<Self> {
        let url = reqwest::Url::parse(base.trim()).map_err(|e| invalid(&e.to_string()))?;
        if url.scheme() != "http" {
            return Err(io::Error::new(
                io::ErrorKind::Unsupported,
                "http の ComfyUI にだけつなぎます",
            ));
        }
        if !client_id
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_')
        {
            return Err(invalid("clientId に使えない文字があります"));
        }
        let host = url.host_str().ok_or_else(|| invalid("接続先がありません"))?;
        let port = url.port_or_known_default().unwrap_or(80);
        let addr = (host, port)
            .to_socket_addrs()?
            .next()
            .ok_or_else(|| invalid("接続先が見つかりません"))?;
        let mut stream = TcpStream::connect_timeout(&addr, timeout)?;
        stream.set_read_timeout(Some(timeout))?;
        stream.set_write_timeout(Some(timeout))?;
        let _ = stream.set_nodelay(true);
        let path = format!("{}/ws?clientId={client_id}", url.path().trim_end_matches('/'));
        let host_header = match url.port() {
            Some(p) => format!("{host}:{p}"),
            None => host.to_string(),
        };
        let key = {
            use base64::Engine as _;
            base64::engine::general_purpose::STANDARD.encode(fresh_bytes())
        };
        write!(
            stream,
            "GET {path} HTTP/1.1\r\nHost: {host_header}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"
        )?;
        // 返事の見出し（空行まで）
        let mut buf: Vec<u8> = Vec::new();
        let mut tmp = [0u8; 4096];
        let head_end = loop {
            if let Some(i) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                break i + 4;
            }
            if buf.len() > 64 * 1024 {
                return Err(invalid("返事の見出しが長すぎます"));
            }
            let n = stream.read(&mut tmp)?;
            if n == 0 {
                return Err(io::ErrorKind::UnexpectedEof.into());
            }
            buf.extend_from_slice(&tmp[..n]);
        };
        let head = String::from_utf8_lossy(&buf[..head_end]).into_owned();
        let switched = head
            .lines()
            .next()
            .and_then(|l| l.split_whitespace().nth(1))
            == Some("101");
        if !switched {
            return Err(invalid(&format!(
                "WebSocket に切り替わりませんでした: {}",
                head.lines().next().unwrap_or("")
            )));
        }
        stream.set_read_timeout(Some(poll))?;
        Ok(Self {
            stream,
            buf: buf.split_off(head_end),
            partial: None,
        })
    }

    /// 次の文字の知らせを待つ。`stop` が立つか、相手が閉じたら None。
    pub fn next_text(&mut self, stop: &AtomicBool) -> io::Result<Option<String>> {
        let mut tmp = [0u8; 16 * 1024];
        loop {
            while let Some(f) = self.take_frame()? {
                match f.opcode {
                    // 文字・バイナリ（プレビュー画像。使わない）
                    0x1 | 0x2 if f.fin => {
                        if f.opcode == 0x1 {
                            return Ok(Some(String::from_utf8_lossy(&f.payload).into_owned()));
                        }
                    }
                    0x1 | 0x2 => self.partial = Some((f.opcode, f.payload)),
                    // 続き
                    0x0 => {
                        if let Some((op, mut data)) = self.partial.take() {
                            data.extend_from_slice(&f.payload);
                            if !f.fin {
                                self.partial = Some((op, data));
                            } else if op == 0x1 {
                                return Ok(Some(String::from_utf8_lossy(&data).into_owned()));
                            }
                        }
                    }
                    0x8 => {
                        let _ = self.send(0x8, &[]);
                        return Ok(None);
                    }
                    0x9 => self.send(0xA, &f.payload)?,
                    _ => {}
                }
            }
            if stop.load(Ordering::SeqCst) {
                return Ok(None);
            }
            match self.stream.read(&mut tmp) {
                Ok(0) => return Ok(None),
                Ok(n) => self.buf.extend_from_slice(&tmp[..n]),
                Err(e) if matches!(e.kind(), io::ErrorKind::WouldBlock | io::ErrorKind::TimedOut) => {}
                Err(e) if e.kind() == io::ErrorKind::Interrupted => {}
                Err(e) => return Err(e),
            }
        }
    }

    /// 閉じる（閉じる知らせを送ってから切る）。
    pub fn close(mut self) {
        let _ = self.send(0x8, &[]);
        let _ = self.stream.shutdown(Shutdown::Both);
    }

    /// 溜まったバイト列から、まとまった枠を 1 つ取り出す（足りなければ None）。
    fn take_frame(&mut self) -> io::Result<Option<Frame>> {
        let b = &self.buf;
        if b.len() < 2 {
            return Ok(None);
        }
        let fin = b[0] & 0x80 != 0;
        let opcode = b[0] & 0x0F;
        let masked = b[1] & 0x80 != 0;
        let mut len = u64::from(b[1] & 0x7F);
        let mut at = 2usize;
        if len == 126 {
            if b.len() < 4 {
                return Ok(None);
            }
            len = u64::from(u16::from_be_bytes([b[2], b[3]]));
            at = 4;
        } else if len == 127 {
            if b.len() < 10 {
                return Ok(None);
            }
            let mut n = [0u8; 8];
            n.copy_from_slice(&b[2..10]);
            len = u64::from_be_bytes(n);
            at = 10;
        }
        if len > MAX_FRAME {
            return Err(invalid("知らせが大きすぎます"));
        }
        let mask = if masked {
            if b.len() < at + 4 {
                return Ok(None);
            }
            let m = [b[at], b[at + 1], b[at + 2], b[at + 3]];
            at += 4;
            Some(m)
        } else {
            None
        };
        let end = at + len as usize;
        if b.len() < end {
            return Ok(None);
        }
        let mut payload = b[at..end].to_vec();
        if let Some(m) = mask {
            for (i, x) in payload.iter_mut().enumerate() {
                *x ^= m[i % 4];
            }
        }
        self.buf.drain(..end);
        Ok(Some(Frame { fin, opcode, payload }))
    }

    /// 枠を 1 つ送る（送る側は目隠しをかける決まり）。
    fn send(&mut self, opcode: u8, payload: &[u8]) -> io::Result<()> {
        let mut f = vec![0x80 | opcode];
        let len = payload.len();
        if len < 126 {
            f.push(0x80 | len as u8);
        } else if len <= usize::from(u16::MAX) {
            f.push(0x80 | 126);
            f.extend_from_slice(&(len as u16).to_be_bytes());
        } else {
            f.push(0x80 | 127);
            f.extend_from_slice(&(len as u64).to_be_bytes());
        }
        let r = fresh_bytes();
        let mask = [r[0], r[5], r[9], r[14]];
        f.extend_from_slice(&mask);
        f.extend(payload.iter().enumerate().map(|(i, x)| x ^ mask[i % 4]));
        self.stream.write_all(&f)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_unused_sampler_of_a_turbo_graph_is_not_counted() {
        use crate::workflow::{GenParams, ModelKind, TURBO_SAMPLER_ID, Workflow};
        let g = Workflow::default_txt2img().apply(&GenParams { kind: ModelKind::QwenImage21Turbo, steps: 8, ..Default::default() });
        let mut p = PromptProgress::for_graph(&g);
        p.apply(&WsMessage::Progress { prompt_id: None, node: Some(TURBO_SAMPLER_ID.into()), value: 4.0, max: 8.0 });
        assert!((p.fraction() - 0.5).abs() < 1e-9);
        p.apply(&WsMessage::Progress { prompt_id: None, node: Some(TURBO_SAMPLER_ID.into()), value: 8.0, max: 8.0 });
        assert!((p.fraction() - 1.0).abs() < 1e-9);
    }
    use serde_json::json;
    use std::net::TcpListener;

    #[test]
    fn reads_comfyui_messages() {
        assert_eq!(
            parse_message(r#"{"type":"progress","data":{"value":5,"max":28,"prompt_id":"p1","node":"3"}}"#),
            Some(WsMessage::Progress {
                prompt_id: Some("p1".into()),
                node: Some("3".into()),
                value: 5.0,
                max: 28.0
            })
        );
        assert_eq!(
            parse_message(r#"{"type":"executing","data":{"node":null,"display_node":null,"prompt_id":"p1"}}"#),
            Some(WsMessage::Executing {
                prompt_id: Some("p1".into()),
                node: None
            })
        );
        assert_eq!(
            parse_message(r#"{"type":"execution_cached","data":{"nodes":["4", 5],"prompt_id":"p1","timestamp":1}}"#),
            Some(WsMessage::Cached {
                prompt_id: Some("p1".into()),
                nodes: vec!["4".into(), "5".into()]
            })
        );
        // 使わない知らせ・壊れた文
        assert_eq!(parse_message(r#"{"type":"status","data":{"status":{"exec_info":{"queue_remaining":1}}}}"#), None);
        assert_eq!(parse_message("not json"), None);
    }

    /// 1 回目 28 ステップ・拡大後 12 ステップ（Kiln の Hires と同じ形）
    fn hires_graph() -> Value {
        json!({
            "3": { "class_type": "KSampler", "inputs": { "steps": 28, "denoise": 1.0 } },
            "12": { "class_type": "KSampler", "inputs": { "steps": 12, "denoise": 0.45 } },
            "20": { "class_type": "BasicScheduler", "inputs": { "steps": 30 } },
            "8": { "class_type": "VAEDecode", "inputs": {} }
        })
    }

    fn progress(node: &str, value: f64, max: f64) -> WsMessage {
        WsMessage::Progress {
            prompt_id: Some("p1".into()),
            node: Some(node.into()),
            value,
            max,
        }
    }

    fn executing(node: Option<&str>) -> WsMessage {
        WsMessage::Executing {
            prompt_id: Some("p1".into()),
            node: node.map(str::to_string),
        }
    }

    #[test]
    fn weighs_samplers_by_their_steps() {
        let mut p = PromptProgress::for_graph(&hires_graph());
        assert_eq!(p.fraction(), 0.0, "始まる前（モデルを読んでいる間）は 0");
        p.apply(&executing(Some("3")));
        p.apply(&progress("3", 14.0, 28.0));
        assert!((p.fraction() - 14.0 / 40.0).abs() < 1e-9, "スケジューラーは数えない");
        assert_eq!(p.step(), Some((14, 28)));
        p.apply(&progress("3", 27.0, 28.0));
        // 次のノードに移ったら、前のサンプラーは終わり
        p.apply(&executing(Some("12")));
        assert!((p.fraction() - 28.0 / 40.0).abs() < 1e-9);
        p.apply(&progress("12", 6.0, 12.0));
        assert!((p.fraction() - 34.0 / 40.0).abs() < 1e-9);
        assert_eq!(p.step(), Some((6, 12)));
        p.apply(&executing(None));
        assert_eq!(p.fraction(), 1.0);
    }

    #[test]
    fn learns_nodes_it_did_not_know_and_never_goes_back() {
        // SamplerCustomAdvanced は steps を持たない（スケジューラーのほうにある）
        let graph = json!({
            "13": { "class_type": "SamplerCustomAdvanced", "inputs": {} },
            "17": { "class_type": "BasicScheduler", "inputs": { "steps": 20 } }
        });
        let mut p = PromptProgress::for_graph(&graph);
        p.apply(&progress("13", 10.0, 20.0));
        assert!((p.fraction() - 0.5).abs() < 1e-9);
        // 知らないノード（拡大のタイル）が出てきて割合が下がっても、見せる値は戻らない
        p.apply(&progress("13", 20.0, 20.0));
        p.apply(&executing(Some("30")));
        p.apply(&progress("30", 1.0, 20.0));
        assert!(p.fraction() >= 0.5);
        // キャッシュから出したサンプラーは終わったものとして数える
        let mut q = PromptProgress::for_graph(&hires_graph());
        q.apply(&WsMessage::Cached {
            prompt_id: Some("p1".into()),
            nodes: vec!["3".into(), "8".into()],
        });
        assert!((q.fraction() - 28.0 / 40.0).abs() < 1e-9);
    }

    #[test]
    fn counts_only_the_steps_ksampler_advanced_runs() {
        let graph = json!({
            "1": { "class_type": "KSamplerAdvanced", "inputs": { "steps": 30, "start_at_step": 20, "end_at_step": 10000 } },
            "2": { "class_type": "KSamplerAdvanced", "inputs": { "steps": 30, "start_at_step": 0, "end_at_step": 20 } }
        });
        let mut p = PromptProgress::for_graph(&graph);
        p.apply(&progress("2", 20.0, 20.0));
        assert!((p.fraction() - 20.0 / 30.0).abs() < 1e-9);
    }

    /// テスト用の WebSocket の相手（ComfyUI の代わり）。枠を目隠しなしで送る
    fn server_frame(opcode: u8, fin: bool, payload: &[u8]) -> Vec<u8> {
        let mut f = vec![if fin { 0x80 } else { 0 } | opcode];
        if payload.len() < 126 {
            f.push(payload.len() as u8);
        } else {
            f.push(126);
            f.extend_from_slice(&(payload.len() as u16).to_be_bytes());
        }
        f.extend_from_slice(payload);
        f
    }

    /// 相手から届いた（目隠しのかかった）枠を 1 つ読む
    fn read_client_frame(s: &mut TcpStream) -> (u8, Vec<u8>) {
        let mut h = [0u8; 2];
        s.read_exact(&mut h).unwrap();
        assert!(h[1] & 0x80 != 0, "送る側は目隠しをかける");
        let len = (h[1] & 0x7F) as usize;
        let mut mask = [0u8; 4];
        s.read_exact(&mut mask).unwrap();
        let mut p = vec![0u8; len];
        s.read_exact(&mut p).unwrap();
        for (i, x) in p.iter_mut().enumerate() {
            *x ^= mask[i % 4];
        }
        (h[0] & 0x0F, p)
    }

    #[test]
    fn talks_websocket_with_a_fake_comfyui() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let long = format!(
            r#"{{"type":"progress","data":{{"value":3,"max":28,"prompt_id":"{}","node":"3"}}}}"#,
            "p".repeat(200)
        );
        let long2 = long.clone();
        let server = std::thread::spawn(move || {
            let (mut s, _) = listener.accept().unwrap();
            // 見出しを読む
            let mut req = Vec::new();
            let mut b = [0u8; 1];
            while !req.ends_with(b"\r\n\r\n") {
                s.read_exact(&mut b).unwrap();
                req.push(b[0]);
            }
            let req = String::from_utf8(req).unwrap();
            assert!(req.starts_with("GET /ws?clientId=kiln-run-7 HTTP/1.1\r\n"), "{req}");
            assert!(req.contains("Upgrade: websocket\r\n") && req.contains("Sec-WebSocket-Version: 13\r\n"));
            // 返事と最初の知らせを一緒に送る
            let mut out = b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: x\r\n\r\n".to_vec();
            out.extend(server_frame(0x1, true, br#"{"type":"status","data":{}}"#));
            s.write_all(&out).unwrap();
            // バイナリ（プレビュー画像）は飛ばされる
            s.write_all(&server_frame(0x2, true, &[1, 2, 3, 4])).unwrap();
            // 126 バイトを超える知らせを、途中で区切って送る
            let f = server_frame(0x1, true, long2.as_bytes());
            s.write_all(&f[..7]).unwrap();
            s.flush().unwrap();
            std::thread::sleep(Duration::from_millis(120));
            s.write_all(&f[7..]).unwrap();
            // ping には pong が返る
            s.write_all(&server_frame(0x9, true, b"hi")).unwrap();
            assert_eq!(read_client_frame(&mut s), (0xA, b"hi".to_vec()));
            // 2 つに分けた知らせ
            s.write_all(&server_frame(0x1, false, br#"{"type":"exec"#)).unwrap();
            s.write_all(&server_frame(0x0, true, br#"uting","data":{"node":null,"prompt_id":"p1"}}"#)).unwrap();
            // 閉じる
            s.write_all(&server_frame(0x8, true, &[])).unwrap();
            assert_eq!(read_client_frame(&mut s).0, 0x8);
        });
        let stop = AtomicBool::new(false);
        let mut ws = WsClient::connect(
            &format!("http://127.0.0.1:{port}/"),
            "kiln-run-7",
            Duration::from_secs(5),
            Duration::from_millis(50),
        )
        .unwrap();
        let mut got = Vec::new();
        while let Some(t) = ws.next_text(&stop).unwrap() {
            got.push(t);
        }
        server.join().unwrap();
        assert_eq!(got.len(), 3, "{got:?}");
        assert_eq!(got[0], r#"{"type":"status","data":{}}"#);
        assert_eq!(got[1], long);
        assert_eq!(
            parse_message(&got[2]),
            Some(WsMessage::Executing {
                prompt_id: Some("p1".into()),
                node: None
            })
        );
    }

    #[test]
    fn stops_waiting_when_asked_and_refuses_what_it_cannot_use() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        let server = std::thread::spawn(move || {
            let (mut s, _) = listener.accept().unwrap();
            let mut b = [0u8; 1024];
            let _ = s.read(&mut b).unwrap();
            s.write_all(b"HTTP/1.1 101 Switching Protocols\r\n\r\n").unwrap();
            // 何も送らずに待つ
            std::thread::sleep(Duration::from_millis(600));
        });
        let mut ws = WsClient::connect(&format!("http://127.0.0.1:{port}"), "kiln", Duration::from_secs(5), Duration::from_millis(30)).unwrap();
        let stop = AtomicBool::new(true);
        let t = std::time::Instant::now();
        assert_eq!(ws.next_text(&stop).unwrap(), None);
        assert!(t.elapsed() < Duration::from_millis(500));
        ws.close();
        server.join().unwrap();

        // https・おかしな clientId はつながない
        assert!(WsClient::connect("https://example.invalid", "kiln", Duration::from_secs(1), Duration::from_millis(30)).is_err());
        assert!(WsClient::connect("http://127.0.0.1:9", "a b", Duration::from_secs(1), Duration::from_millis(30)).is_err());
    }
}
