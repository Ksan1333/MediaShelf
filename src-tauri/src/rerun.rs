//! 窯出しでまとめて焼き直す: 焼いた画像に埋め込まれた設定（ComfyUI のグラフ）から焼成の依頼を作り、焼成の予約（キュー）に入れる。
//!
//! - 同じ設定で再生成: 同じシードで 1 枚（同じシードなので、品質ゲートで落ちても焼き直さない）
//! - シードだけ変える: 新しいシードで 1 枚（落ちたら、設定の「上限の倍率」の回数まで焼き直す）
//! - img2img: その画像（アップスケールした画像があればそちら）をもとの画像にして 1 枚
//!   - アップスケールした画像は、その大きさのまま（2048 × 2048 の画素数を超えれば縦横比のまま縮める）強さ 0.35。高解像度化・アップスケールはしない
//!   - 元の画像は、焼いたときの大きさ・設定のまま強さ 0.6
//! - アップスケールした画像の再生成は、焼き上がったらアップスケールもする（窯出しの 1 枚ずつのときと同じ）
//! - プロンプトは画像に入っている、焼いたときの文をそのまま使う（品質タグを足し、ワイルドカードを選んだあとの文）
//! - 自作のワークフローで焼いた画像も、同梱の標準のワークフローで焼く（どのワークフローかは画像から分からないため）

use std::{path::Path, sync::atomic::Ordering};

use kiln_core::{
    metadata,
    workflow::{GenParams, InitImage, LoraSpec},
};
use serde::{Deserialize, Serialize};
use tauri::{AppHandle, Emitter, Manager};

use crate::{
    AppState,
    runner::{self, RunRequest},
};

/// アップスケールした画像を img2img で仕上げ直すときの強さ（窯出しの 1 枚ずつのときと同じ）
const UPSCALED_DENOISE: f32 = 0.35;
/// 元の画像で img2img するときの強さ（焼成の画面の既定と同じ）
const INIT_DENOISE: f32 = 0.6;
/// アップスケールした画像をその大きさで焼くときの画素数の上限（焼成の画面と同じ）
const FULL_SIZE_MAX_PIXELS: f64 = 2048.0 * 2048.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RerunMode {
    Same,
    Seed,
    Img2img,
}

#[derive(Debug, Deserialize)]
pub struct RerunItem {
    pub id: i64,
    /// 焼成の予約の一覧に出す見出し
    pub label: String,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct RerunResult {
    pub queued: u32,
    /// 入れられなかったもの（「見出し: 理由」）
    pub failed: Vec<String>,
    /// 焼成の予約を一時停止している（再開するまで焼かない）
    pub paused: bool,
}

/// アップスケールした画像を、その大きさのまま焼くときの大きさ（8 の倍数。大きすぎれば縦横比のまま縮める）
fn full_size(w: u32, h: u32) -> (u32, u32) {
    let s = (FULL_SIZE_MAX_PIXELS / (w as f64 * h as f64).max(1.0)).sqrt().min(1.0);
    let r8 = |v: u32| (((v as f64 * s) / 8.0).round() as u32 * 8).max(64);
    (r8(w), r8(h))
}

/// 焼いた画像 1 枚から、焼成の依頼（キューに入れる JSON。画面から送る形と同じ）を作る。
pub fn request_from_image(app: &AppHandle, id: i64, mode: RerunMode) -> Result<serde_json::Value, String> {
    let state = app.state::<AppState>();
    let (img, settings) = {
        let store = state.store.lock().unwrap();
        (
            store.image(id).map_err(|e| e.to_string())?.ok_or("画像の記録が見つかりません")?,
            store.settings().map_err(|e| e.to_string())?,
        )
    };
    let bytes = std::fs::read(&img.path).map_err(|e| format!("画像を読めません: {e}"))?;
    let prompt = metadata::extract(&bytes).ok().and_then(|m| m.comfy_prompt);
    let summary = prompt.as_ref().and_then(metadata::summarize_comfy).unwrap_or_default();
    let width = summary.width.map(|v| v as u32).unwrap_or(img.width);
    let height = summary.height.map(|v| v as u32).unwrap_or(img.height);
    let extras = prompt
        .as_ref()
        .map(|p| metadata::rerun_extras(p, Some(width as u64)))
        .unwrap_or_default();
    let d = GenParams::default();
    // 画像から読めなければ、記録にある LoRA の名前（強さは分からないので 1）
    let loras = if prompt.is_none() {
        img.loras.iter().map(|n| LoraSpec { name: n.clone(), strength: 1.0 }).collect()
    } else {
        summary.loras.clone()
    };
    let mut params = GenParams {
        positive: summary.positive.clone().unwrap_or_else(|| img.positive.clone()),
        negative: summary.negative.clone().unwrap_or_else(|| img.negative.clone()),
        seed: 0,
        steps: summary.steps.map(|v| v as u32).or(img.steps).unwrap_or(d.steps),
        cfg: summary.cfg.map(|v| v as f32).or(img.cfg).unwrap_or(d.cfg),
        sampler_name: summary.sampler.clone().or_else(|| img.sampler.clone()).unwrap_or(d.sampler_name.clone()),
        scheduler: extras.scheduler.clone().or_else(|| img.scheduler.clone()).unwrap_or(d.scheduler.clone()),
        width,
        height,
        checkpoint: summary.checkpoint.clone().or_else(|| img.checkpoint.clone()),
        filename_prefix: d.filename_prefix.clone(),
        loras,
        clip_skip: extras.clip_skip,
        hires: extras.hires.clone(),
        // 焼いたときに img2img だったら、同じもとの画像から（ファイルが残っていれば）
        init_image: img
            .init_image
            .as_ref()
            .filter(|p| Path::new(p).is_file())
            .map(|p| InitImage { path: p.clone(), denoise: img.init_denoise.unwrap_or(INIT_DENOISE), uploaded: None }),
        parts: extras.parts.clone(),
    };
    let upscaled = img.upscaled.as_ref().filter(|p| Path::new(p).is_file()).cloned();
    let attempts = settings.attempts_factor.max(1);
    let (fixed_seed, max_attempts, upscale) = match mode {
        RerunMode::Same => {
            let seed = summary.seed.or(img.seed).ok_or("シードが分からないため、同じ設定では焼けません")?;
            (Some(seed), 1, upscaled.is_some())
        }
        RerunMode::Seed => (None, attempts, upscaled.is_some()),
        RerunMode::Img2img => {
            match &upscaled {
                Some(up) => {
                    let (w, h) = kiln_core::export::image_size(Path::new(up)).ok_or("アップスケールした画像を読めません")?;
                    let (fw, fh) = full_size(w, h);
                    params.width = fw;
                    params.height = fh;
                    params.hires = None;
                    params.init_image = Some(InitImage { path: up.clone(), denoise: UPSCALED_DENOISE, uploaded: None });
                }
                None => {
                    params.init_image = Some(InitImage { path: img.path.clone(), denoise: INIT_DENOISE, uploaded: None });
                }
            }
            (None, attempts, false)
        }
    };
    let req = serde_json::json!({
        "baseUrl": settings.comfy_url,
        "params": params,
        "target": 1,
        "maxAttempts": max_attempts,
        "gate": "standard",
        "keyTags": [],
        "thermal": null,
        "variables": {},
        "fixedSeed": fixed_seed,
        "workflowId": null,
        "upscale": upscale,
    });
    // キューの見張り役が読む形になっているかを、入れる前に確かめる
    serde_json::from_value::<RunRequest>(req.clone()).map_err(|e| format!("焼成の依頼を作れません: {e}"))?;
    Ok(req)
}

/// 選んだ画像を、まとめて焼成の予約に入れる（1 枚ごとに 1 件）。
pub fn enqueue(app: &AppHandle, items: Vec<RerunItem>, mode: RerunMode) -> Result<RerunResult, String> {
    let state = app.state::<AppState>();
    let mut queued = 0;
    let mut failed = Vec::new();
    for item in items {
        let label: String = item.label.trim().chars().take(80).collect();
        let result = request_from_image(app, item.id, mode).and_then(|req| {
            state
                .store
                .lock()
                .unwrap()
                .enqueue(&label, 1, &req.to_string(), None, runner::now_secs())
                .map_err(|e| e.to_string())
        });
        match result {
            Ok(_) => queued += 1,
            Err(e) => failed.push(format!("{label}: {e}")),
        }
    }
    if queued > 0 {
        let _ = app.emit("queue-update", ());
    }
    Ok(RerunResult {
        queued,
        failed,
        paused: state.queue_paused.load(Ordering::SeqCst),
    })
}

#[cfg(test)]
mod tests {
    use super::full_size;

    #[test]
    fn full_size_keeps_small_images_and_shrinks_big_ones() {
        assert_eq!(full_size(1664, 2432), (1664, 2432));
        // 4 倍（3328 × 4864）は 2048 × 2048 の画素数までに縮める（焼成の画面と同じ 1696 × 2472）
        assert_eq!(full_size(3328, 4864), (1696, 2472));
    }
}
