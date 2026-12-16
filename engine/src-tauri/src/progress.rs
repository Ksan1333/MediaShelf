//! 焼成・試し焼きの間、ComfyUI の WebSocket を聞いて、今の 1 枚の進み具合（ステップ）を画面に知らせる。
//!
//! ComfyUI は、生成を送ったときの `client_id` と同じ id でつないだ WebSocket にだけ進み具合を送るので、
//! 焼成ごとに別の id を使う（ほかの焼成や ComfyUI の画面と混ざらない）。
//! つながらない（ComfyUI が古い・https など）ときは、枚数だけの進み具合のまま焼成を続ける。

use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use kiln_core::comfy_ws::{PromptProgress, WsClient, WsMessage, parse_message};
use serde::Serialize;
use serde_json::Value;
use tauri::{AppHandle, Emitter};

/// 画面に送る、今の 1 枚の進み具合。
#[derive(Debug, Clone, Serialize, PartialEq)]
#[serde(rename_all = "camelCase")]
pub struct StepProgress {
    /// 焼成（run）・試し焼き（xy）の id
    pub id: i64,
    /// 何枚目の試行か（焼成は焼き上がり・ひび割れ・素焼きの合計、試し焼きは焼き終えたマスの数。0 から）
    pub attempt: u32,
    /// 0〜1
    pub fraction: f64,
    /// 今のサンプラーのステップ（例: 18 / 28）
    pub step: Option<u32>,
    pub steps: Option<u32>,
}

/// 焼成ごとの ComfyUI の client_id（WebSocket もこの id でつなぐ）
pub fn client_id(kind: &str, id: i64) -> String {
    let nanos = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.subsec_nanos())
        .unwrap_or(0);
    format!("kiln-{kind}-{id}-{nanos:x}")
}

/// 今待っている 1 枚
struct Current {
    attempt: u32,
    prompt_id: Option<String>,
    progress: PromptProgress,
}

#[derive(Default)]
struct State {
    current: Option<Current>,
    /// prompt_id がまだ分からないうちに届いた知らせ（投入の返事より先に、実行が始まることがある）
    early: Vec<WsMessage>,
    /// 最後に送ったもの（同じ値を何度も送らない・送りすぎない）
    last: Option<(Instant, StepProgress)>,
}

struct Inner {
    app: AppHandle,
    event: &'static str,
    id: i64,
    stop: AtomicBool,
    /// WebSocket がつながっているか（つながっていなければ、進み具合を送らない。画面は枚数だけで進める）
    connected: AtomicBool,
    state: Mutex<State>,
}

/// 早く届いた知らせを覚えておく数
const EARLY_MAX: usize = 256;
/// 送る間隔の下限（ステップの速いモデルで、画面に送りすぎない）
const MIN_GAP: Duration = Duration::from_millis(100);

impl Inner {
    /// 今の 1 枚の進み具合を、変わっていれば送る。
    fn emit(&self, st: &mut State, force: bool) {
        if !self.connected.load(Ordering::SeqCst) {
            return;
        }
        let Some(cur) = st.current.as_mut() else {
            return;
        };
        let (step, steps) = cur.progress.step().unzip();
        let p = StepProgress {
            id: self.id,
            attempt: cur.attempt,
            fraction: cur.progress.fraction(),
            step,
            steps,
        };
        if let Some((at, prev)) = &st.last {
            if *prev == p || (!force && p.fraction < 1.0 && at.elapsed() < MIN_GAP) {
                return;
            }
        }
        st.last = Some((Instant::now(), p.clone()));
        let _ = self.app.emit(self.event, p);
    }

    fn on_message(&self, msg: WsMessage) {
        let Some(pid) = msg.prompt_id().map(str::to_owned) else {
            return;
        };
        let mut guard = self.state.lock().unwrap();
        let st = &mut *guard;
        let Some(cur) = st.current.as_mut() else {
            return;
        };
        match cur.prompt_id.as_deref() {
            Some(want) if want == pid => {
                cur.progress.apply(&msg);
                self.emit(st, false);
            }
            Some(_) => {}
            None => {
                if st.early.len() >= EARLY_MAX {
                    st.early.remove(0);
                }
                st.early.push(msg);
            }
        }
    }
}

/// 焼成の間だけ動く、進み具合の聞き役。落とす（drop）と止まる。
pub struct Watch {
    inner: Arc<Inner>,
}

impl Watch {
    /// `event` は画面に送るイベントの名前（`run-progress` / `xy-progress`）。
    pub fn start(app: AppHandle, base_url: &str, client_id: &str, event: &'static str, id: i64) -> Self {
        let inner = Arc::new(Inner {
            app,
            event,
            id,
            stop: AtomicBool::new(false),
            connected: AtomicBool::new(false),
            state: Mutex::new(State::default()),
        });
        let (base, cid, listener) = (base_url.to_string(), client_id.to_string(), inner.clone());
        let _ = std::thread::Builder::new()
            .name("kiln-progress".into())
            .spawn(move || listen(&base, &cid, &listener));
        Self { inner }
    }

    /// 1 枚を ComfyUI に送る前に呼ぶ（ワークフローから、ステップのあるノードを数える）。
    pub fn begin(&self, attempt: u32, graph: &Value) {
        let mut st = self.inner.state.lock().unwrap();
        st.current = Some(Current {
            attempt,
            prompt_id: None,
            progress: PromptProgress::for_graph(graph),
        });
        // ここより前に届いた知らせは、前の 1 枚のもの
        st.early.clear();
        self.inner.emit(&mut st, true);
    }

    /// ComfyUI が受け付けたら呼ぶ。先に届いていた知らせも当てはめる。
    pub fn queued(&self, prompt_id: &str) {
        let mut st = self.inner.state.lock().unwrap();
        let early = std::mem::take(&mut st.early);
        let Some(cur) = st.current.as_mut() else {
            return;
        };
        cur.prompt_id = Some(prompt_id.to_string());
        for m in early.iter().filter(|m| m.prompt_id() == Some(prompt_id)) {
            cur.progress.apply(m);
        }
        self.inner.emit(&mut st, true);
    }
}

impl Drop for Watch {
    fn drop(&mut self) {
        self.inner.stop.store(true, Ordering::SeqCst);
    }
}

/// つないで聞き続ける。切れたら（ComfyUI の起動中・再起動など）少し待ってつなぎ直す。
fn listen(base: &str, client_id: &str, inner: &Inner) {
    while !inner.stop.load(Ordering::SeqCst) {
        if let Ok(mut ws) = WsClient::connect(base, client_id, Duration::from_secs(3), Duration::from_millis(250)) {
            inner.connected.store(true, Ordering::SeqCst);
            // つながったら、今の 1 枚の進み具合（まだ 0 のことが多い）を送り直す
            inner.emit(&mut inner.state.lock().unwrap(), true);
            while let Ok(Some(text)) = ws.next_text(&inner.stop) {
                if let Some(msg) = parse_message(&text) {
                    inner.on_message(msg);
                }
            }
            inner.connected.store(false, Ordering::SeqCst);
            ws.close();
        }
        for _ in 0..20 {
            if inner.stop.load(Ordering::SeqCst) {
                return;
            }
            std::thread::sleep(Duration::from_millis(100));
        }
    }
}
