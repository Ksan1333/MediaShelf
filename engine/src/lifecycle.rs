//! エンジンの終わり方。仕事がなくなって決めた時間がたつか、MediaShelf がいなくなったら、ComfyUI を止めて終わる。

use std::{
    sync::{
        Mutex,
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
    },
    time::{Duration, Instant},
};

use serde::Serialize;

use crate::{AppState, host::{AppHandle, async_runtime, command}, upqueue::UpscaleQueue};

pub struct Life {
    idle_secs: AtomicU64,
    /// 答えを返していない依頼の数（様子を見るだけのものは数えない）
    inflight: AtomicUsize,
    last: Mutex<Instant>,
    stopping: AtomicBool,
}

impl Life {
    pub fn new(idle_secs: u64) -> Self {
        Self { idle_secs: AtomicU64::new(idle_secs), inflight: AtomicUsize::new(0), last: Mutex::new(Instant::now()), stopping: AtomicBool::new(false) }
    }

    pub fn begin(&self) {
        self.inflight.fetch_add(1, Ordering::SeqCst);
        *self.last.lock().unwrap() = Instant::now();
    }

    pub fn end(&self) {
        self.inflight.fetch_sub(1, Ordering::SeqCst);
        *self.last.lock().unwrap() = Instant::now();
    }

    /// 今の仕事の有無から、終わってよいか（0 秒なら自動では終わらない）。
    fn should_stop(&self, busy: bool) -> bool {
        let mut last = self.last.lock().unwrap();
        if busy || self.inflight.load(Ordering::SeqCst) > 0 {
            *last = Instant::now();
            return false;
        }
        let idle = self.idle_secs.load(Ordering::SeqCst);
        idle > 0 && last.elapsed() >= Duration::from_secs(idle)
    }
}

/// 様子を見るだけの依頼（画面が定期的に聞くもの）。仕事とは数えない。
pub fn is_passive(cmd: &str) -> bool {
    matches!(
        cmd,
        "engine_status" | "gpu_status" | "comfy_status" | "comfy_process" | "is_running" | "list_queue" | "upscale_status" | "rokuro_current"
            | "comfy_setup_status" | "ollama_setup_status" | "rokuro_setup_status"
    )
}

/// 仕事があるか（生成・予約・アップスケール・ダウンロード・作例の保存・モデルの移動）。時刻を決めた予約だけなら、ないとみなす。
fn busy(app: &AppHandle) -> bool {
    let s = app.state::<AppState>();
    if s.running.load(Ordering::SeqCst) || s.downloads.any() || app.state::<UpscaleQueue>().busy() || app.state::<crate::refs::RefJobs>().any() || app.state::<crate::archive::Moves>().any() || crate::tool_install::any_running() {
        return true;
    }
    let paused = s.queue_paused.load(Ordering::SeqCst);
    let hint = s.store.lock().unwrap().queue_wait_hint(crate::runner::now_secs(), paused);
    matches!(hint, Ok(Some(0)))
}

pub fn spawn(app: AppHandle) {
    async_runtime::spawn(async move {
        loop {
            tokio::time::sleep(Duration::from_secs(5)).await;
            if app.state::<Life>().should_stop(busy(&app)) {
                stop(&app, "idle").await;
            }
        }
    });
}

/// 仕事を止めて終わる。途中の仕事は「中断」として残す。
pub async fn stop(app: &AppHandle, reason: &str) {
    if app.state::<Life>().stopping.swap(true, Ordering::SeqCst) {
        return;
    }
    let _ = app.emit("engine-stopping", serde_json::json!({ "reason": reason }));
    let state = app.state::<AppState>();
    let was_running = state.running.load(Ordering::SeqCst);
    // 予約の次を始めさせない（DB の「一時停止」は変えない）
    state.queue_paused.store(true, Ordering::SeqCst);
    // 止めたことで「取り消し」と書かれる前に、途中の仕事を「中断」にする
    let _ = state.store.lock().unwrap().close_stale_queue();
    if was_running {
        state.cancel.store(true, Ordering::SeqCst);
        let url = state.store.lock().unwrap().settings().map(|s| s.comfy_url).unwrap_or_default();
        let _ = tokio::time::timeout(Duration::from_secs(3), kiln_core::comfy::ComfyClient::new(url, "kiln").interrupt()).await;
        let until = Instant::now() + Duration::from_secs(10);
        while state.running.load(Ordering::SeqCst) && Instant::now() < until {
            tokio::time::sleep(Duration::from_millis(200)).await;
        }
    }
    if state.comfy.is_ours_alive() {
        let _ = state.comfy.stop();
    }
    crate::ollama_proc::stop();
    // 最後の知らせが届くのを少し待つ
    tokio::time::sleep(Duration::from_millis(200)).await;
    std::process::exit(0);
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct EngineStatus {
    busy: bool,
    running: bool,
    vram_owner: &'static str,
    comfy_ours: bool,
    idle_secs: u64,
}

#[command]
pub fn engine_status(app: AppHandle) -> EngineStatus {
    let s = app.state::<AppState>();
    EngineStatus {
        busy: busy(&app),
        running: s.running.load(Ordering::SeqCst),
        vram_owner: crate::vram::now(),
        comfy_ours: s.comfy.is_ours_alive(),
        idle_secs: app.state::<Life>().idle_secs.load(Ordering::SeqCst),
    }
}

/// 自動で終わるまでの秒数を変える（0 なら自動では終わらない）。
#[command]
pub fn engine_set_idle(app: AppHandle, secs: u64) {
    app.state::<Life>().idle_secs.store(secs, Ordering::SeqCst);
}

/// 終わる（MediaShelf を閉じるとき）。
#[command]
pub fn engine_stop(app: AppHandle) {
    async_runtime::spawn(async move { stop(&app, "request").await });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn stops_only_after_being_idle() {
        let l = Life::new(1);
        assert!(!l.should_stop(false), "始めたばかり");
        *l.last.lock().unwrap() = Instant::now() - Duration::from_secs(5);
        l.begin();
        *l.last.lock().unwrap() = Instant::now() - Duration::from_secs(5);
        assert!(!l.should_stop(false), "答えを返していない依頼がある");
        l.end();
        *l.last.lock().unwrap() = Instant::now() - Duration::from_secs(5);
        assert!(!l.should_stop(true), "仕事がある");
        *l.last.lock().unwrap() = Instant::now() - Duration::from_secs(5);
        assert!(l.should_stop(false));
        l.idle_secs.store(0, Ordering::SeqCst);
        assert!(!l.should_stop(false), "0 なら自動では終わらない");
    }
}
