//! ComfyUI を必要になったときに起動する（遅延起動）。
//!
//! Kiln を開いただけでは ComfyUI（Python。動かしておくだけで 1〜3 GB 使う）を起動しない。
//! 設定の「必要なときに ComfyUI を自動で起動する」（`launch.auto_start`。前の版の「Kiln の起動時に ComfyUI も起動する」と同じ値を使う）が
//! ON なら、ComfyUI への接続が要るとき（焼成の画面を使い始めた・予約の順番が来た・アップスケール・ろくろ）に起動する。
//!
//! - すでに接続できる（Kiln の外で起動したものも）なら何もしない
//! - Kiln から起動した ComfyUI が落ちた・利用者が止めたあとは、勝手には起動し直さない（同じ理由で何度も落ちないように）。
//!   利用者が頼んだとき（「生成」「予約に入れる」「予約を再開」・アップスケール・動画・「ComfyUI を起動する」）は、また起動する

use std::time::{Duration, Instant};

use kiln_core::comfy::ComfyClient;
use serde::Serialize;
use crate::host::{AppHandle, command};

use crate::AppState;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Demand {
    /// 接続できる
    Ready,
    /// Kiln が起動した ComfyUI が、受け付けを始めるのを待っている
    Starting,
    /// 動いていないが、必要になったら起動する（`start = false` で聞いたとき）
    OnDemand,
    /// 自動では起動しない（設定が OFF・起動のしかたが分からない・落ちた／止めたあと）
    Off,
}

/// 今の ComfyUI のようすを返し、`start` なら必要に応じて起動を始める（受け付けを始めるまでは待たない）。
pub async fn demand(app: &AppHandle, start: bool) -> Demand {
    let state = app.state::<AppState>();
    let settings = state.store.lock().unwrap().settings().unwrap_or_default();
    if ComfyClient::new(&settings.comfy_url, "kiln").system_stats().await.is_ok() {
        return Demand::Ready;
    }
    if state.comfy.is_ours_alive() {
        return Demand::Starting;
    }
    if !settings.launch.auto_start || state.comfy.auto_blocked() {
        return Demand::Off;
    }
    let Ok(plan) = kiln_core::launch::plan(&settings.launch, &settings.comfy_dir) else {
        return Demand::Off;
    };
    if !start {
        return Demand::OnDemand;
    }
    match state.comfy.start(app, &plan, &state.data_dir.join("comfyui.log")) {
        Ok(()) => Demand::Starting,
        // ほかの呼び出しが先に起動した
        Err(_) if state.comfy.is_ours_alive() => Demand::Starting,
        Err(_) => Demand::Off,
    }
}

/// ComfyUI に接続できるまで待つ（動いていなければ起動する）。`timeout` を過ぎるか、起動しない・落ちた・取り消したら Err。
pub async fn ensure_ready(app: &AppHandle, timeout: Duration, cancelled: impl Fn() -> bool) -> Result<(), String> {
    let deadline = Instant::now() + timeout;
    loop {
        match demand(app, true).await {
            Demand::Ready => return Ok(()),
            Demand::Off => {
                return Err(
                    "ComfyUI に接続できません。ComfyUI を起動するか、設定の「接続」で「必要なときに ComfyUI を自動で起動する」を ON にしてください"
                        .into(),
                )
            }
            Demand::Starting | Demand::OnDemand => {}
        }
        if cancelled() {
            return Err("取り消しました".into());
        }
        if Instant::now() >= deadline {
            return Err("ComfyUI の起動を待ちましたが、つながりませんでした（設定の「接続」で出力を見られます）".into());
        }
        tokio::time::sleep(Duration::from_secs(2)).await;
    }
}

/// ComfyUI のようす。`start` なら必要に応じて起動を始める（焼成の画面を使い始めたときなど）。
/// `asked` は、利用者がボタンを押して頼んだとき。前に落ちた・止めたあとでも起動する。
#[command]
pub async fn comfy_demand(app: AppHandle, start: bool, asked: Option<bool>) -> Demand {
    if start && asked == Some(true) {
        app.state::<AppState>().comfy.allow_auto();
    }
    demand(&app, start).await
}
