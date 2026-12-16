//! 窯出しのアップスケールの順番待ち。押された画像（1 枚でも、まとめてでも）を 1 枚ずつアップスケールする。
//!
//! - 焼成・試し焼きの間は、次の 1 枚を始めない（同じ ComfyUI を使うため。焼成の「焼き上がったらアップスケール」は焼成の中でする）。
//!   アップスケールしている間に焼成を始めるのは止めない（ComfyUI が順に処理する。残りは焼成のあとにする）
//! - ComfyUI に接続できないとき・窯が熱いときは待つ（失敗にしない）
//! - 画像のファイルがないものは飛ばす。ComfyUI での失敗（モデルがないなど）は、残りもやめる（同じ理由で続けて失敗するため）
//! - 進み具合は `upscale-queue`、1 枚済むごとに `upscale-done`（新しい記録）を知らせる
//! - アプリを閉じると、待っていた分は消える（記録には残さない）

use std::{
    path::Path,
    sync::{Mutex, atomic::Ordering},
    time::Duration,
};

use kiln_core::{comfy::ComfyClient, settings::Settings, store::ImageRecord, thermal::ThermalConfig};
use serde::Serialize;
use crate::host::{AppHandle, State, command};
use tokio::sync::Notify;

use crate::{AppState, postproc};

/// 画面に渡す、順番待ちのようす。
#[derive(Debug, Clone, Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpscaleStatus {
    /// いまアップスケールしている画像の id と、そのファイル（画面の小さな絵に使う）
    pub current: Option<i64>,
    pub current_path: Option<String>,
    /// 待っている画像の id（順番どおり）
    pub pending: Vec<i64>,
    /// このまとまり（待ちが空のときに足してから、また空になるまで）の枚数: 済んだ・失敗した（飛ばした）・やめた・全部
    pub done: u32,
    pub failed: u32,
    pub dropped: u32,
    pub total: u32,
    /// 次の 1 枚を始めずに待っている理由: "run"（焼成・試し焼きの間）・"heat"（窯が熱い）・"comfy"（ComfyUI に接続できない）
    pub waiting: Option<String>,
    /// 最後に失敗した理由
    pub error: Option<String>,
}

impl UpscaleStatus {
    fn idle(&self) -> bool {
        self.current.is_none() && self.pending.is_empty()
    }

    /// 待っている分をやめる（数は「やめた」に移す）
    fn drop_pending(&mut self) {
        self.dropped += self.pending.len() as u32;
        self.pending.clear();
        self.waiting = None;
    }
}

/// 1 枚済んだ知らせ（`upscale-done`）
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct UpscaleDone {
    pub id: i64,
    pub image: ImageRecord,
}

pub struct UpscaleQueue {
    status: Mutex<UpscaleStatus>,
    wake: Notify,
}

impl UpscaleQueue {
    pub fn new() -> Self {
        Self {
            status: Mutex::new(UpscaleStatus::default()),
            wake: Notify::new(),
        }
    }

    pub fn busy(&self) -> bool {
        !self.status.lock().unwrap().idle()
    }
}

fn emit(app: &AppHandle, s: &UpscaleStatus) {
    let _ = app.emit("upscale-queue", s);
}

/// アップスケールする画像を足す（もう待っている・いましている画像は飛ばす）。待ちが空だったら、数え直す。
#[command]
pub fn enqueue_upscale(app: AppHandle, q: State<'_, UpscaleQueue>, ids: Vec<i64>) -> UpscaleStatus {
    // 焼成中なら、始めるのは焼成のあと。押したときの知らせの言葉を合わせるため、見張りを待たずにここで入れておく
    let running = app.state::<AppState>().running.load(Ordering::SeqCst);
    let s = {
        let mut s = q.status.lock().unwrap();
        if s.idle() {
            *s = UpscaleStatus::default();
        }
        for id in ids {
            if s.current == Some(id) || s.pending.contains(&id) {
                continue;
            }
            s.pending.push(id);
            s.total += 1;
        }
        if running && s.current.is_none() && !s.pending.is_empty() {
            s.waiting = Some("run".into());
        }
        s.clone()
    };
    q.wake.notify_one();
    emit(&app, &s);
    s
}

#[command]
pub fn upscale_status(q: State<'_, UpscaleQueue>) -> UpscaleStatus {
    q.status.lock().unwrap().clone()
}

/// 待っている分をやめる（いまの 1 枚は最後まで続ける）。
#[command]
pub fn cancel_upscale(app: AppHandle, q: State<'_, UpscaleQueue>) -> UpscaleStatus {
    let s = {
        let mut s = q.status.lock().unwrap();
        s.drop_pending();
        s.clone()
    };
    emit(&app, &s);
    s
}

/// 順番待ちを見張り、1 枚ずつアップスケールする。
pub fn spawn(app: AppHandle) {
    crate::host::async_runtime::spawn(async move {
        loop {
            {
                let q = app.state::<UpscaleQueue>();
                let woken = q.wake.notified();
                // 待ちがあれば 1 秒ごとに見直す（焼成が終わった・冷めた・接続できたかを見る）。なければ足されるまで眠る
                if q.status.lock().unwrap().pending.is_empty() {
                    woken.await;
                } else {
                    let _ = tokio::time::timeout(Duration::from_secs(1), woken).await;
                }
            }
            work(&app).await;
        }
    });
}

/// 窯が熱いか（焼成が冷めるのを待つ温度と同じ）
fn hot(state: &AppState, settings: &Settings) -> bool {
    let pause_c = settings.thermal.clone().unwrap_or_else(ThermalConfig::default).pause_c;
    state.gpu.lock().unwrap().read().is_some_and(|r| r.temp_c >= pause_c)
}

enum Failure {
    /// この 1 枚だけ飛ばす（ファイルがないなど）
    Skip(String),
    /// 残りもやめる（ComfyUI での失敗）
    Stop(String),
}

/// 待っている画像を、始められるあいだ順にアップスケールする。
async fn work(app: &AppHandle) {
    let state = app.state::<AppState>();
    let q = app.state::<UpscaleQueue>();
    loop {
        let Some(id) = q.status.lock().unwrap().pending.first().copied() else {
            return;
        };
        let settings = state.store.lock().unwrap().settings().unwrap_or_default();
        let client = ComfyClient::new(&settings.comfy_url, "kiln");
        let waiting = if state.running.load(Ordering::SeqCst) {
            Some("run")
        } else if hot(&state, &settings) {
            Some("heat")
        } else if crate::comfy_demand::demand(app, true).await != crate::comfy_demand::Demand::Ready {
            // 動いていなければ起動を始める（必要なときに起動する設定のとき）。受け付けを始めるまで待つ
            Some("comfy")
        } else {
            None
        };
        if let Some(w) = waiting {
            let changed = {
                let mut s = q.status.lock().unwrap();
                (s.waiting.as_deref() != Some(w)).then(|| {
                    s.waiting = Some(w.into());
                    s.clone()
                })
            };
            if let Some(s) = changed {
                emit(app, &s);
            }
            return;
        }

        let img = state.store.lock().unwrap().image(id).ok().flatten();
        let started = {
            let mut s = q.status.lock().unwrap();
            // 調べている間にやめられたら、もう一度見直す
            (s.pending.first() == Some(&id)).then(|| {
                s.pending.remove(0);
                s.current = Some(id);
                s.current_path = img.as_ref().map(|i| i.path.clone());
                s.waiting = None;
                s.clone()
            })
        };
        let Some(s) = started else { continue };
        emit(app, &s);

        let result = match img {
            None => Err(Failure::Skip("画像の記録が見つかりません".into())),
            Some(img) if !Path::new(&img.path).is_file() => Err(Failure::Skip(format!("画像のファイルがありません: {}", img.path))),
            Some(img) => match postproc::upscale_saved(app, &client, &settings, id, &img.path).await {
                Ok(_) => state
                    .store
                    .lock()
                    .unwrap()
                    .image(id)
                    .ok()
                    .flatten()
                    .ok_or_else(|| Failure::Skip("画像の記録が見つかりません".into())),
                Err(e) => Err(Failure::Stop(e)),
            },
        };

        let s = {
            let mut s = q.status.lock().unwrap();
            s.current = None;
            s.current_path = None;
            match &result {
                Ok(_) => s.done += 1,
                Err(Failure::Skip(e)) => {
                    s.failed += 1;
                    s.error = Some(e.clone());
                }
                Err(Failure::Stop(e)) => {
                    s.failed += 1;
                    s.error = Some(e.clone());
                    s.drop_pending();
                }
            }
            s.clone()
        };
        if let Ok(image) = result {
            let _ = app.emit("upscale-done", UpscaleDone { id, image });
        }
        emit(app, &s);
    }
}
