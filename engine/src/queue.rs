//! 焼成キューの見張り役。順番が来た（予約の時刻になった）焼成を、窯が空いていれば始める。
//!
//! - ComfyUI に接続できないあいだは始めない（失敗として流してしまわない）。必要なら ComfyUI を起動する（[`crate::comfy_demand`]）
//! - 利用者が焼成を中止したら、続けて次を始めないようキューを一時停止する
//! - 待ちも焼成中のものもないあいだは眠り、予約を足した（`queue-update` の知らせ）・焼成が終わった・止めるのをやめたときに起こされる
//!   （前は何もなくても 3 秒ごとに DB を見ていた）。時刻を決めた待ちだけなら、その時刻まで眠る

use std::{sync::atomic::Ordering, time::Duration};

use crate::host::AppHandle;

use crate::{
    AppState,
    comfy_demand::{self, Demand},
    rokuro::{self, RokuroRequest},
    runner::{self, RunRequest, now_secs},
};

/// 焼成中のもの・順番が来た待ちがあるときに見直す間
const TICK: Duration = Duration::from_secs(3);
/// 何もないときも、念のためこの間ごとに見る
const IDLE: Duration = Duration::from_secs(600);

/// 見張り役を起こす（焼成・試し焼き・ろくろが終わったときなど）。
pub fn wake(app: &AppHandle) {
    if let Some(state) = app.try_state::<AppState>() {
        state.queue_wake.notify_one();
    }
}

pub fn spawn(app: AppHandle) {
    // 予約を足したところは `queue-update` を知らせるので、それで起きる（見張り役が自分で出した知らせでも 1 回見直すだけ）
    let on_update = app.clone();
    app.listen_any("queue-update", move |_| wake(&on_update));
    crate::host::async_runtime::spawn(async move {
        loop {
            let wait = {
                let state = app.state::<AppState>();
                let paused = state.queue_paused.load(Ordering::SeqCst);
                let hint = state.store.lock().unwrap().queue_wait_hint(now_secs(), paused).ok().flatten();
                match hint {
                    Some(0) => TICK,
                    Some(secs) => Duration::from_secs(secs as u64).clamp(TICK, IDLE),
                    None => IDLE,
                }
            };
            {
                let state = app.state::<AppState>();
                let _ = tokio::time::timeout(wait, state.queue_wake.notified()).await;
            }
            if tick(&app).await {
                let _ = app.emit("queue-update", ());
            }
        }
    });
}

/// 1回分の見回り。キューに変化があれば true。
async fn tick(app: &AppHandle) -> bool {
    let state = app.state::<AppState>();
    let mut changed = false;
    // 焼き終えた・止めた予約は一覧に残さない（前の版で残っていたものも消す）
    if state.store.lock().unwrap().clear_done_queue().unwrap_or(0) > 0 {
        changed = true;
    }

    // 焼成中の項目が終わっていれば、結果を書き込む
    let running = state
        .store
        .lock()
        .unwrap()
        .queue_running()
        .unwrap_or_default();
    for (id, run_id, kind) in running {
        let status = {
            let store = state.store.lock().unwrap();
            if kind == "rokuro" {
                store.rokuro_job_status(run_id)
            } else {
                store.run_status(run_id)
            }
            .ok()
            .flatten()
        };
        match status.as_deref() {
            Some("running") => {}
            // 焼き終えた・止めた予約は、一覧から消す（焼いたものは窯出しに残る）。失敗したものは理由を見られるように残す
            Some("done" | "cancelled") => {
                let _ = state.store.lock().unwrap().delete_queue_item(id);
                changed = true;
            }
            Some(s) => {
                let _ = state.store.lock().unwrap().finish_queue(id, s, None);
                // ほかのアプリの依頼のつまずきでは、自分の予約を止めない
                if s == "error" && kind != "app" {
                    // エラーのあとは、同じ理由で次も止まりやすいので、勝手に次を始めない。
                    // 「火を止める」での中止はその 1 件だけをやめたもので、残りの予約は続けて焼く（2026-11-18 まではここでも止めていた）
                    state.queue_paused.store(true, Ordering::SeqCst);
                    let _ = state.store.lock().unwrap().set_queue_paused(true);
                }
                changed = true;
            }
            None => {
                let _ = state.store.lock().unwrap().finish_queue(
                    id,
                    "error",
                    Some("生成の記録が見つかりません"),
                );
                changed = true;
            }
        }
    }

    if state.queue_paused.load(Ordering::SeqCst) || state.running.load(Ordering::SeqCst) {
        return changed;
    }
    let due = || state.store.lock().unwrap().next_due(now_secs()).ok().flatten();
    if due().is_none() {
        return changed;
    }
    let comfy_url = state
        .store
        .lock()
        .unwrap()
        .settings()
        .unwrap_or_default()
        .comfy_url;
    // 順番が来たので、ComfyUI が動いていなければ起動する（受け付けを始めるまでは、次の見回りで見直す）
    if comfy_demand::demand(app, true).await != Demand::Ready {
        return changed;
    }
    // 返事を待つ間に、取り消した・並べ替えた・一時停止した・別の生成が始まったかもしれないので、読み直す
    if state.queue_paused.load(Ordering::SeqCst) || state.running.load(Ordering::SeqCst) {
        return changed;
    }
    let Some((id, raw, kind)) = due() else {
        return changed;
    };
    if kind == "rokuro" {
        let label = state.store.lock().unwrap().queue(0).ok().and_then(|q| q.into_iter().find(|i| i.id == id)).map(|i| i.label);
        match serde_json::from_str::<RokuroRequest>(&raw) {
            Ok(req) => {
                let label = label.unwrap_or_else(|| rokuro::default_label(&req));
                match rokuro::start(app.clone(), req, &label) {
                    Ok(job_id) => {
                        let _ = state.store.lock().unwrap().mark_queue_running(id, job_id);
                    }
                    Err(e) if e.contains("すでに生成中") => return changed,
                    Err(e) => {
                        let _ = state.store.lock().unwrap().finish_queue(id, "error", Some(&e));
                    }
                }
            }
            Err(e) => {
                let _ = state.store.lock().unwrap().finish_queue(id, "error", Some(&format!("依頼を読めません: {e}")));
            }
        }
        return true;
    }
    let req: RunRequest = match serde_json::from_str::<RunRequest>(&raw) {
        Ok(mut r) => {
            // 予約したあとに接続先を変えていても、今の設定を使う
            r.base_url = comfy_url;
            r
        }
        Err(e) => {
            let _ = state.store.lock().unwrap().finish_queue(
                id,
                "error",
                Some(&format!("依頼を読めません: {e}")),
            );
            return true;
        }
    };
    match runner::start(app.clone(), req) {
        Ok(run_id) => {
            let _ = state.store.lock().unwrap().mark_queue_running(id, run_id);
        }
        // ちょうど手動の焼成が始まった場合など。次の見回りでやり直す
        Err(e) if e.contains("すでに生成中") => return changed,
        Err(e) => {
            let _ = state
                .store
                .lock()
                .unwrap()
                .finish_queue(id, "error", Some(&e));
        }
    }
    true
}
