//! 焼成キューの見張り役。順番が来た（予約の時刻になった）焼成を、窯が空いていれば始める。
//!
//! - ComfyUI に接続できないあいだは始めない（失敗として流してしまわない）
//! - 利用者が焼成を中止したら、続けて次を始めないようキューを一時停止する

use std::{sync::atomic::Ordering, time::Duration};

use kiln_core::comfy::ComfyClient;
use tauri::{AppHandle, Emitter, Manager};

use crate::{
    AppState,
    rokuro::{self, RokuroRequest},
    runner::{self, RunRequest, now_secs},
};

const TICK: Duration = Duration::from_secs(3);

pub fn spawn(app: AppHandle) {
    tauri::async_runtime::spawn(async move {
        loop {
            tokio::time::sleep(TICK).await;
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
                if s == "error" {
                    // エラーのあとは、同じ理由で次も止まりやすいので、勝手に次を始めない。
                    // 「火を止める」での中止はその 1 件だけをやめたもので、残りの予約は続けて焼く（2026-11-18 まではここでも止めていた）
                    state.queue_paused.store(true, Ordering::SeqCst);
                }
                changed = true;
            }
            None => {
                let _ = state.store.lock().unwrap().finish_queue(
                    id,
                    "error",
                    Some("焼成の記録が見つかりません"),
                );
                changed = true;
            }
        }
    }

    if state.queue_paused.load(Ordering::SeqCst) || state.running.load(Ordering::SeqCst) {
        return changed;
    }
    let Some((id, raw, kind)) = state
        .store
        .lock()
        .unwrap()
        .next_due(now_secs())
        .ok()
        .flatten()
    else {
        return changed;
    };
    let comfy_url = state
        .store
        .lock()
        .unwrap()
        .settings()
        .unwrap_or_default()
        .comfy_url;
    if ComfyClient::new(&comfy_url, "kiln")
        .system_stats()
        .await
        .is_err()
    {
        return changed;
    }
    if kind == "rokuro" {
        let label = state.store.lock().unwrap().queue(0).ok().and_then(|q| q.into_iter().find(|i| i.id == id)).map(|i| i.label);
        match serde_json::from_str::<RokuroRequest>(&raw) {
            Ok(req) => {
                let label = label.unwrap_or_else(|| rokuro::default_label(&req));
                match rokuro::start(app.clone(), req, &label) {
                    Ok(job_id) => {
                        let _ = state.store.lock().unwrap().mark_queue_running(id, job_id);
                    }
                    Err(e) if e.contains("すでに焼成中") => return changed,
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
        Err(e) if e.contains("すでに焼成中") => return changed,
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
