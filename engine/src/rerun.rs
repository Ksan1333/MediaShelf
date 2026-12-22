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
//! - 言葉で直す: プロンプトの本文を、日本語の注文（例: 「もっと笑顔に」）に合わせてローカル LLM に直してもらってから入れる。
//!   品質タグは LLM に渡さず、直したあとで前に戻す。構図を残すなら同じシード、残さないならシードだけ変える

use std::{path::Path, sync::atomic::Ordering};

use kiln_core::{
    llm::{self, ReviseMode, ReviseRequest},
    metadata,
    prompt::{self, BaseModel},
    workflow::{GenParams, InitImage, LoraSpec},
};
use serde::{Deserialize, Serialize};
use crate::host::AppHandle;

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
        kind: Default::default(), // 生成を始めるときに、モデルのファイルから決める
    };
    let upscaled = img.upscaled.as_ref().filter(|p| Path::new(p).is_file()).cloned();
    let attempts = settings.attempts_factor.max(1);
    let (fixed_seed, max_attempts, upscale) = match mode {
        RerunMode::Same => {
            let seed = summary.seed.or(img.seed).ok_or("シードが分からないため、同じ設定では生成できません")?;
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
    serde_json::from_value::<RunRequest>(req.clone()).map_err(|e| format!("生成の依頼を作れません: {e}"))?;
    Ok(req)
}

/// 選んだ画像を、まとめて焼成の予約に入れる（1 枚ごとに 1 件）。
pub fn enqueue(app: &AppHandle, items: Vec<RerunItem>, mode: RerunMode) -> Result<RerunResult, String> {
    let state = app.state::<AppState>();
    state.comfy.allow_auto();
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

/// 言葉で直した 1 枚の本文（直す前と後）
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WordsChange {
    /// 直す前の本文（品質タグを除いたもの）
    pub before: String,
    /// LLM が直した本文
    pub after: String,
    /// LLM のひとこと（日本語）
    pub note: Option<String>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct WordsResult {
    pub queued: u32,
    /// 入れられなかったもの（「見出し: 理由」）
    pub failed: Vec<String>,
    /// 焼成の予約を一時停止している（再開するまで焼かない）
    pub paused: bool,
    /// 予約に入れたものの、直す前と後の本文（入れた順）
    pub changes: Vec<WordsChange>,
}

/// LLM で直している進み具合（窯出しの「LLM が直しています（2 / 3）」）
#[derive(Debug, Clone, Serialize)]
struct WordsProgress {
    done: usize,
    total: usize,
}

const LLM_BUSY: &str = "生成中は VRAM を空けるため、LLM を使えません。生成が終わってから試してください";

/// プロンプトを品質タグと本文に分け、本文を LLM の直した本文に替える。
fn replace_body(positive: &str, revised: &str) -> String {
    let (quality, _) = llm::split_quality(positive);
    if quality.is_empty() {
        revised.to_string()
    } else {
        format!("{}, {}", quality.join(", "), revised)
    }
}

/// 1 枚の焼成の依頼を作り、本文を LLM に直してもらう。失敗したら（理由, 残りもやめるか）
async fn revise_one(
    app: &AppHandle,
    cfg: &llm::LlmConfig,
    id: i64,
    instruction: &str,
    mode: RerunMode,
) -> Result<(serde_json::Value, WordsChange), (String, bool)> {
    // 途中で焼成が始まったら（別の予約・焼成の画面）、LLM は使えないので残りもやめる
    if app.state::<AppState>().running.load(Ordering::SeqCst) {
        return Err((LLM_BUSY.into(), true));
    }
    let mut req = request_from_image(app, id, mode).map_err(|e| (e, false))?;
    let positive = req["params"]["positive"].as_str().unwrap_or_default().to_string();
    let (_, body) = llm::split_quality(&positive);
    if body.trim().is_empty() {
        return Err(("プロンプトが読めないため、直せません".into(), false));
    }
    // LLM に効くのは書き方（タグか文章か）だけなので、本文の書き方に合うベースモデルを渡す
    let base = if prompt::looks_like_tags(&body) { BaseModel::Sdxl } else { BaseModel::Flux };
    let ask = ReviseRequest {
        mode: ReviseMode::Improve,
        body: body.clone(),
        instruction: instruction.to_string(),
        issues: Vec::new(),
        count: 1,
    };
    let revised = llm::revise(cfg, base, &ask)
        .await
        .map_err(|e| {
            // LLM に届かない・モデルがないなら、残りも同じなのでやめる
            let stop = matches!(e, llm::LlmError::Unreachable(_) | llm::LlmError::NoModel);
            (e.to_string(), stop)
        })?
        .into_iter()
        .next()
        .ok_or(("LLM が直した案を返しませんでした".to_string(), false))?;
    req["params"]["positive"] = serde_json::Value::String(replace_body(&positive, &revised.body));
    serde_json::from_value::<RunRequest>(req.clone()).map_err(|e| (format!("生成の依頼を作れません: {e}"), false))?;
    Ok((
        req,
        WordsChange {
            before: body,
            after: revised.body,
            note: revised.note,
        },
    ))
}

/// 選んだ焼いた画像のプロンプトを、言葉の注文（例: 「もっと笑顔に」）に合わせて 1 枚ずつローカル LLM に直してもらい、
/// 全部を直してから焼成の予約に入れる（先に入れると焼成が始まり、残りで LLM を使えなくなるため）。
pub async fn enqueue_with_words(
    app: &AppHandle,
    items: Vec<RerunItem>,
    instruction: &str,
    keep_seed: bool,
) -> Result<WordsResult, String> {
    let state = app.state::<AppState>();
    let instruction = instruction.trim();
    if instruction.is_empty() {
        return Err("どう直すかを書いてください".into());
    }
    if state.running.load(Ordering::SeqCst) {
        return Err(LLM_BUSY.into());
    }
    let cfg = state.store.lock().unwrap().settings().map_err(|e| e.to_string())?.llm;
    if cfg.model.trim().is_empty() {
        return Err(llm::LlmError::NoModel.to_string());
    }
    let mode = if keep_seed { RerunMode::Same } else { RerunMode::Seed };
    let total = items.len();
    let mut ready = Vec::new();
    let mut failed = Vec::new();
    for (i, item) in items.into_iter().enumerate() {
        let label: String = item.label.trim().chars().take(80).collect();
        match revise_one(app, &cfg, item.id, instruction, mode).await {
            Ok((req, change)) => ready.push((label, req, change)),
            Err((e, stop)) => {
                failed.push(format!("{label}: {e}"));
                if stop {
                    break;
                }
            }
        }
        let _ = app.emit("words-progress", WordsProgress { done: i + 1, total });
    }
    let mut changes = Vec::new();
    for (label, req, change) in ready {
        let result = state
            .store
            .lock()
            .unwrap()
            .enqueue(&label, 1, &req.to_string(), None, runner::now_secs())
            .map_err(|e| e.to_string());
        match result {
            Ok(_) => changes.push(change),
            Err(e) => failed.push(format!("{label}: {e}")),
        }
    }
    if !changes.is_empty() {
        let _ = app.emit("queue-update", ());
    }
    Ok(WordsResult {
        queued: changes.len() as u32,
        failed,
        paused: state.queue_paused.load(Ordering::SeqCst),
        changes,
    })
}

#[cfg(test)]
mod tests {
    use super::{full_size, replace_body};

    #[test]
    fn replaces_only_the_body_and_keeps_quality_tags_in_front() {
        assert_eq!(
            replace_body("masterpiece, best quality, 1girl, rain", "1girl, smile, rain, night"),
            "masterpiece, best quality, 1girl, smile, rain, night"
        );
        assert_eq!(replace_body("A cabin in fog.", "A cabin in fog at night."), "A cabin in fog at night.");
    }

    #[test]
    fn full_size_keeps_small_images_and_shrinks_big_ones() {
        assert_eq!(full_size(1664, 2432), (1664, 2432));
        // 4 倍（3328 × 4864）は 2048 × 2048 の画素数までに縮める（焼成の画面と同じ 1696 × 2472）
        assert_eq!(full_size(3328, 4864), (1696, 2472));
    }
}
