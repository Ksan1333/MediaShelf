//! MediaShelf の生成エンジン（もとの Kiln の本体）。MediaShelf からパイプで呼ばれるコマンドを定義する。
//! 処理の中身は `kiln-core` にあり、ここでは受け渡しと実行の管理だけを行う。

mod archive;
mod civitai_import;
mod civitai_saved;
mod civitai_sync;
mod comfy_demand;
mod comfy_setup;
mod comfyproc;
mod disk;
mod doctor;
mod gpu;
mod gpu_proc;
pub mod host;
mod lifecycle;
mod materials;
mod model_parts;
pub mod pipe;
mod postproc;
mod progress;
mod queue;
mod refs;
mod rerun;
mod rokuro;
mod rokuro_cmd;
mod rokuro_setup;
mod runner;
mod single;
mod tool_install;
mod upqueue;
mod vram;
mod workdir;

use std::{
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
};

use kiln_core::{
    check::{self, PreflightInput, Warning as CheckWarning},
    comfy::ComfyClient,
    crack::{CrackModel, TrainSummary},
    export::ExportOptions,
    llm::{self, Draft, LlmConfig},
    metadata::{self, Summary},
    models::Sidecar,
    prompt::{self, BaseModel, Composed, Orientation},
    settings::Settings,
    store::{ImageRecord, Recipe, Store},
    trend::{self, Trends},
};
use crate::host::{AppHandle, State, command};

use gpu::GpuMonitor;
use runner::RunRequest;

impl AppState {
    pub fn work_dir(&self) -> PathBuf {
        self.work_dir.read().unwrap().clone()
    }

    /// 焼いた画像の置き場（作業フォルダの images）
    pub fn images_dir(&self) -> PathBuf {
        self.work_dir().join("images")
    }
}

pub struct AppState {
    pub store: Mutex<Store>,
    pub gpu: Mutex<GpuMonitor>,
    pub cancel: Arc<AtomicBool>,
    pub running: AtomicBool,
    /// 作業フォルダ（画像・書き出し・バックアップの置き場の親）。設定で変えられる
    pub work_dir: std::sync::RwLock<PathBuf>,
    pub data_dir: PathBuf,
    pub downloads: materials::Downloads,
    pub comfy: comfyproc::ComfyProcess,
    /// 焼成キューを止めているか
    pub queue_paused: AtomicBool,
    /// 焼成キューの見張り役を起こす（予約を足した・焼成が終わった・ComfyUI が受け付けを始めたとき）
    pub queue_wake: tokio::sync::Notify,
    /// 起動したときのお知らせ（設定を直したなど）。つないだ直後に一度だけ渡す
    pub notices: Mutex<Vec<String>>,
}

/// 本文に品質タグとネガティブプロンプトを補う。
#[command]
fn compose_prompt(
    body: String,
    base_model: BaseModel,
    extra_negative: Option<Vec<String>>,
) -> Composed {
    let extra: Vec<String> = extra_negative.unwrap_or_default();
    let refs: Vec<&str> = extra.iter().map(String::as_str).collect();
    prompt::compose(&body, base_model, &refs)
}

/// ベースモデルと構図に合う推奨解像度。
#[command]
fn recommended_size(base_model: BaseModel, orientation: Orientation) -> (u32, u32) {
    base_model.resolution(orientation)
}

/// 目標枚数モードで焼成を始める（モデルのファイルの見出しを読むので、画面のスレッドの外で）。
#[command]
async fn start_run(app: AppHandle, req: serde_json::Value) -> Result<i64, String> {
    off_main(move || {
        let parsed: RunRequest = serde_json::from_value(req.clone()).map_err(|e| format!("生成の依頼として読めません: {e}"))?;
        let (label, target) = (parsed.params.positive.chars().take(80).collect::<String>(), parsed.target);
        let run_id = runner::start(app.clone(), parsed)?;
        // 途中で止まったときに再開できるように、予約と同じ表に残す（終われば見張り役が消す）
        let state = app.state::<AppState>();
        {
            let store = state.store.lock().unwrap();
            if let Ok(id) = store.enqueue(&label, target, &req.to_string(), None, runner::now_secs()) {
                let _ = store.mark_queue_running(id, run_id);
            }
        }
        state.queue_wake.notify_one();
        Ok(run_id)
    })
    .await
}

/// 焼成を中止する。実行中の1枚も中断する。
#[command]
async fn cancel_run(state: State<'_, AppState>, base_url: String) -> Result<(), String> {
    state.cancel.store(true, Ordering::SeqCst);
    let _ = ComfyClient::new(base_url, "kiln").interrupt().await;
    Ok(())
}

/// 画像に埋め込まれた生成設定（再生成に使う）。ステップ数・CFG・サンプラーは DB にないため画像から読む。
#[command]
fn image_summary(state: State<'_, AppState>, id: i64) -> Result<Summary, String> {
    let img = state
        .store
        .lock()
        .unwrap()
        .image(id)
        .map_err(|e| e.to_string())?
        .ok_or("画像が見つかりません")?;
    let bytes = std::fs::read(&img.path).map_err(|e| format!("画像を読めません: {e}"))?;
    let summary = metadata::extract(&bytes)
        .ok()
        .and_then(|m| m.comfy_prompt)
        .and_then(|p| metadata::summarize_comfy(&p));
    // 画像から読めなくても、DB にある分で補う
    let mut s = summary.unwrap_or_default();
    s.positive = s.positive.or(Some(img.positive));
    s.negative = s.negative.or(Some(img.negative));
    s.seed = s.seed.or(img.seed);
    s.checkpoint = s.checkpoint.or(img.checkpoint);
    s.width = s.width.or(Some(img.width as u64));
    s.height = s.height.or(Some(img.height as u64));
    Ok(s)
}

// ---- 設定 ----

#[command]
fn get_settings(state: State<'_, AppState>) -> Result<Settings, String> {
    state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())
}

// ---- レシピ（保存したプロンプト。2026-11-19 に一度消し、同じ日に戻した） ----

#[command]
fn list_recipes(state: State<'_, AppState>, query: String) -> Result<Vec<Recipe>, String> {
    state
        .store
        .lock()
        .unwrap()
        .list_recipes(&query)
        .map_err(|e| e.to_string())
}

/// ドライブを読み書きする処理を、画面のスレッドの外で動かす。
///
/// Tauri は async でないコマンドを画面のスレッド（メインスレッド）で動かす。ComfyUI の models フォルダが USB の HDD
/// などにあると、回り始めるのを待つ・ComfyUI がモデルを読んでいて待たされる間、ウィンドウ全体が固まる。
async fn off_main<T: Send + 'static>(f: impl FnOnce() -> Result<T, String> + Send + 'static) -> Result<T, String> {
    crate::host::async_runtime::spawn_blocking(f)
        .await
        .map_err(|e| e.to_string())?
}

// ---- 素材（Civitai・手持ち） ----

#[command]
async fn civitai_download(app: AppHandle, req: materials::DownloadRequest) -> Result<String, String> {
    off_main(move || materials::start_download(app, req)).await
}

/// Civitai のモデル・画像・投稿のページから、焼くのに要るものを読み込む。
#[command]
async fn civitai_import(app: AppHandle, url: String) -> Result<civitai_import::ImportResult, String> {
    civitai_import::import(&app, url).await
}

/// 版の id から、そのモデルを読み込む（サイトのダウンロードのリンクを Kiln の配置に回すとき）。
#[command]
async fn civitai_import_version(app: AppHandle, version_id: u64) -> Result<civitai_import::ImportResult, String> {
    civitai_import::import_version(&app, version_id).await
}

/// アカウントで保存したもの（コレクションと中身）。トークンの持ち主のアカウントを読む。
#[command]
async fn civitai_saved_overview(app: AppHandle) -> Result<civitai_saved::SavedOverview, String> {
    civitai_saved::overview(&app).await
}

/// 自分のコレクションと、いまの API キーでできること（保存・ダウンロードしたものを Civitai でも入れる先を、設定で選ぶ）。
#[command]
async fn civitai_sync_targets(app: AppHandle) -> Result<civitai_sync::SyncTargets, String> {
    civitai_sync::targets(&app).await
}

/// 非公開のコレクションを作る（kind は "Image" か "Model"）。
#[command]
async fn civitai_create_collection(
    app: AppHandle,
    name: String,
    kind: String,
) -> Result<kiln_core::civitai::CivitaiCollection, String> {
    civitai_sync::create_collection(&app, &name, &kind).await
}

/// 保存したモデルをまとめて読む（ダウンロードの前に、大きさと手持ちかを見せる）。
#[command]
async fn civitai_saved_models(app: AppHandle, ids: Vec<u64>) -> Result<Vec<civitai_saved::SavedModel>, String> {
    civitai_saved::models(&app, ids).await
}

/// 版の作例（生成情報があるもの）。
#[command]
async fn civitai_examples(app: AppHandle, version_id: u64, nsfw: bool) -> Result<Vec<kiln_core::civitai_page::ImageGen>, String> {
    civitai_import::examples(&app, version_id, nsfw).await
}

#[command]
fn civitai_cancel(app: AppHandle, key: String) {
    materials::cancel_download(&app, &key);
}

/// トークンは OS の資格情報ストアに保存する（画面にもログにも出さない）。
#[command]
fn civitai_set_token(token: String) -> Result<(), String> {
    if token.trim().is_empty() {
        return Err("トークンが空です".into());
    }
    materials::set_token(&token)
}

#[command]
fn civitai_clear_token() -> Result<(), String> {
    materials::clear_token()
}

#[command]
fn civitai_has_token() -> bool {
    materials::token().is_some()
}

// ---- 作例（サイトの画面で保存した画像） ----

#[command]
fn refs_save(app: AppHandle, req: refs::SaveRequest) -> Result<String, String> {
    refs::start_save(app, req)
}

#[command]
fn refs_cancel(app: AppHandle, key: String) {
    refs::cancel(&app, &key);
}

/// 焼成の画面の「別に読み込むもの」: 選んだモデルにテキストエンコーダー・VAE が入っていなければ（拡散モデルだけの Anima など）、
/// ComfyUI に置かれているものの一覧と、勧めるもの、Hugging Face から入れられるもの。
#[command]
async fn model_parts(app: AppHandle, base_url: String, checkpoint: String) -> Result<model_parts::ModelPartsInfo, String> {
    model_parts::info(&app, &base_url, &checkpoint).await
}

/// 焼いた画像と同じ設定の作例（近い順。手持ちのモデルの付随情報を読むので、画面のスレッドの外で）。
#[command]
async fn refs_like_image(app: AppHandle, image_id: i64) -> Result<Vec<refs::SameRef>, String> {
    off_main(move || refs::like_image(&app, image_id, 24)).await
}

// ---- 素材（Hugging Face） ----

#[command]
async fn hf_repo(id: String) -> Result<kiln_core::huggingface::HfRepo, String> {
    materials::hf_repo(id).await
}

#[command]
async fn hf_download(app: AppHandle, req: materials::HfDownloadRequest) -> Result<String, String> {
    off_main(move || materials::hf_download(app, req)).await
}

#[command]
fn hf_set_token(token: String) -> Result<(), String> {
    if token.trim().is_empty() {
        return Err("トークンが空です".into());
    }
    materials::set_token_of(materials::HF_TOKEN, &token)
}

#[command]
fn hf_clear_token() -> Result<(), String> {
    materials::clear_token_of(materials::HF_TOKEN)
}

#[command]
fn hf_has_token() -> bool {
    materials::token_of(materials::HF_TOKEN).is_some()
}

/// LoRA の付随情報に Civitai のタグ（カテゴリー）を書き足し、決まったジャンルを返す（ファイル → ジャンル。分からなければ空）
#[command]
async fn materials_fill_tags(app: AppHandle, paths: Vec<String>) -> Result<std::collections::HashMap<String, String>, String> {
    materials::fill_tags(&app, paths).await
}

#[command]
async fn identify_model(app: AppHandle, path: String) -> Result<Option<Sidecar>, String> {
    materials::identify(&app, path).await
}

// ---- 品質: 破綻スコアの学習と焼成前チェック ----

/// 窯出しでの最終判定から破綻スコアを学習し、保存する。
#[command]
async fn train_crack_model(app: AppHandle) -> Result<TrainSummary, String> {
    off_main(move || {
        let state = app.state::<AppState>();
        let samples = state.store.lock().unwrap().training_samples().map_err(|e| e.to_string())?;
        // 学習している間は DB を持たない（ほかの画面の読み書きを待たせない）
        let (model, summary) = CrackModel::train(&samples).map_err(|e| e.to_string())?;
        state.store.lock().unwrap().save_crack_model(&model).map_err(|e| e.to_string())?;
        Ok(summary)
    })
    .await
}

/// 焼成前の設定チェック。
#[command]
fn preflight(input: PreflightInput) -> Vec<CheckWarning> {
    check::preflight(&input)
}

/// 焼成前の相性のチェック: これまでに焼いた画像から、棄却されやすい LoRA と、相性の悪い組み合わせ
/// （LoRA どうし・モデルと LoRA）を数え、選んだものに当てはまれば知らせる。
/// `candidates` は夜なべで 1 枚ごとに足す候補の LoRA。画像の一覧を読むので、画面のスレッドの外で行う。
#[command]
async fn lora_compat(
    app: AppHandle,
    checkpoint: Option<String>,
    loras: Vec<String>,
    candidates: Vec<String>,
) -> Result<Vec<CheckWarning>, String> {
    if loras.is_empty() && candidates.is_empty() {
        return Ok(Vec::new());
    }
    off_main(move || {
        let rows = app
            .state::<AppState>()
            .store
            .lock()
            .unwrap()
            .compat_rows()
            .map_err(|e| e.to_string())?;
        let c = kiln_core::compat::analyze(&rows);
        Ok(kiln_core::compat::warnings(&c, checkpoint.as_deref(), &loras, &candidates))
    })
    .await
}

// ---- ローカル LLM ----

fn cfg_settings(state: &AppState) -> Settings {
    state.store.lock().unwrap().settings().unwrap_or_default()
}

/// 依頼文から本文の下書きを作る。焼成中は VRAM を取り合うので断る。
#[command]
async fn llm_draft(
    state: State<'_, AppState>,
    request: String,
    base_model: BaseModel,
) -> Result<Draft, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err(
            "生成中は VRAM を空けるため、LLM を使えません。生成が終わってから試してください".into(),
        );
    }
    let cfg = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?
        .llm;
    let _turn = vram::llm(&cfg_settings(&state)).await;
    llm::draft(&cfg, base_model, &request)
        .await
        .map_err(|e| e.to_string())
}

/// 今の本文の改善案またはバリエーションを LLM に出してもらう。焼成中は断る。
#[command]
async fn llm_revise(
    state: State<'_, AppState>,
    req: llm::ReviseRequest,
    base_model: BaseModel,
) -> Result<Vec<Draft>, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err(
            "生成中は VRAM を空けるため、LLM を使えません。生成が終わってから試してください".into(),
        );
    }
    let cfg = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?
        .llm;
    let _turn = vram::llm(&cfg_settings(&state)).await;
    llm::revise(&cfg, base_model, &req)
        .await
        .map_err(|e| e.to_string())
}

/// 画像を、画像を読める LLM に見てもらい、結果を記録する。焼成中は断る。
#[command]
async fn vision_review(state: State<'_, AppState>, id: i64) -> Result<ImageRecord, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err(
            "生成中は VRAM を空けるため、LLM を使えません。生成が終わってから試してください".into(),
        );
    }
    let (img, settings) = {
        let store = state.store.lock().unwrap();
        (
            store
                .image(id)
                .map_err(|e| e.to_string())?
                .ok_or("画像が見つかりません")?,
            store.settings().map_err(|e| e.to_string())?,
        )
    };
    if settings.vision_model.trim().is_empty() {
        return Err(
            "画像を読める LLM が設定されていません。設定画面の「ローカル LLM」で選んでください"
                .into(),
        );
    }
    let png = std::fs::read(&img.path).map_err(|e| format!("画像を読めません: {e}"))?;
    let _turn = vram::llm(&settings).await;
    let review = llm::review(&settings.llm, &settings.vision_model, &img.positive, &png)
        .await
        .map_err(|e| e.to_string())?;
    let store = state.store.lock().unwrap();
    store.set_review(id, &review).map_err(|e| e.to_string())?;
    store
        .image(id)
        .map_err(|e| e.to_string())?
        .ok_or_else(|| "画像が見つかりません".into())
}

/// 指定した接続先で使える LLM モデルの一覧（設定画面用）。
#[command]
async fn llm_models(config: LlmConfig) -> Result<Vec<String>, String> {
    llm::list_models(&config).await.map_err(|e| e.to_string())
}

/// 窯出しで選んだ焼いた画像を、まとめて焼成の予約（キュー）に入れる（同じ設定で再生成・シードだけ変える・img2img）。
/// アップスケールは `upqueue` の順番待ちに入れる。
#[command]
async fn enqueue_from_images(
    app: AppHandle,
    items: Vec<rerun::RerunItem>,
    mode: rerun::RerunMode,
) -> Result<rerun::RerunResult, String> {
    off_main(move || rerun::enqueue(&app, items, mode)).await
}

/// 選んだ焼いた画像のプロンプトを、言葉の注文に合わせてローカル LLM に直してもらい、焼成の予約に入れる。焼成中は断る。
#[command]
async fn rerun_with_words(
    app: AppHandle,
    items: Vec<rerun::RerunItem>,
    instruction: String,
    keep_seed: bool,
) -> Result<rerun::WordsResult, String> {
    rerun::enqueue_with_words(&app, items, &instruction, keep_seed).await
}

/// ComfyUI に置かれているアップスケールモデルの一覧。
#[command]
async fn upscale_models(base_url: String) -> Result<Vec<String>, String> {
    ComfyClient::new(base_url, "kiln")
        .list_upscale_models()
        .await
        .map_err(|e| e.to_string())
}

/// 画像を書き出す。`options` を省略すると設定画面の値を使う。
#[command]
async fn export_images(
    app: AppHandle,
    ids: Vec<i64>,
    options: Option<ExportOptions>,
) -> Result<postproc::ExportResult, String> {
    postproc::export_images(&app, ids, options).await
}

/// 書き出し先のフォルダ（設定が空なら既定の場所）。
#[command]
fn export_dir(app: AppHandle, state: State<'_, AppState>) -> Result<String, String> {
    let configured = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?
        .export_dir;
    Ok(postproc::export_dir(&app, &configured)
        .display()
        .to_string())
}

/// モデルに合わせた設定の提案（ベースモデルの定番、モデル名、自分の★の高い記録から）。
#[command]
fn auto_settings(
    state: State<'_, AppState>,
    input: kiln_core::autoset::AutoInput,
) -> Result<kiln_core::autoset::Recommendation, String> {
    let rows = state
        .store
        .lock()
        .unwrap()
        .trend_rows()
        .map_err(|e| e.to_string())?;
    Ok(kiln_core::autoset::recommend(&input, &rows))
}

/// ★が `threshold` 以上の画像に共通する設定とタグと、要素ごとの効き目など（insight）。
/// `model` を決めればそのモデルの画像だけで数える。`tz_offset` は日ごとの区切りに使う、UTC から何分進んでいるか（日本は 540）。
/// 見積もりに少し時間がかかるので、画面のスレッドの外で
#[command]
async fn trends(state: State<'_, AppState>, threshold: u8, model: Option<String>, tz_offset: Option<i32>) -> Result<Trends, String> {
    let (rows, unseen) = {
        let store = state.store.lock().unwrap();
        (store.trend_rows().map_err(|e| e.to_string())?, store.unseen_count().unwrap_or(0))
    };
    off_main(move || {
        let mut t = trend::analyze_with(&rows, threshold, model.as_deref(), tz_offset.unwrap_or(0));
        t.unseen = unseen;
        Ok(t)
    })
    .await
}

/// 分析の要点と次に試すことを、LLM に書いてもらう（渡した集計の文も返す）。焼成中は VRAM を取り合うので断る
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct TrendSummary {
    points: Vec<String>,
    next: Vec<String>,
    facts: String,
}

#[command]
async fn trend_summary(state: State<'_, AppState>, threshold: u8, model: Option<String>, tz_offset: Option<i32>) -> Result<TrendSummary, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err("生成中（組み合わせ探索も）は VRAM を空けるため、LLM を使えません。生成が終わってから試してください".into());
    }
    let (rows, cfg) = {
        let store = state.store.lock().unwrap();
        (store.trend_rows().map_err(|e| e.to_string())?, store.settings().map_err(|e| e.to_string())?.llm)
    };
    let tz = tz_offset.unwrap_or(0);
    let facts = off_main(move || Ok(kiln_core::insight::facts(&trend::analyze_with(&rows, threshold, model.as_deref(), tz), tz))).await?;
    let _turn = vram::llm(&cfg_settings(&state)).await;
    let s = llm::summarize_insight(&cfg, &facts).await.map_err(|e| e.to_string())?;
    Ok(TrendSummary { points: s.points, next: s.next, facts })
}

/// 読み込んだ自作ワークフロー。`notes` は差し込めない設定の知らせ、`error` は焼けない理由。
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct WorkflowInfo {
    id: i64,
    name: String,
    created_at: i64,
    notes: Vec<String>,
    error: Option<String>,
}

fn workflow_info(id: i64, name: String, json: &str, created_at: i64) -> WorkflowInfo {
    let checked = kiln_core::workflow::Workflow::from_api_json(json).and_then(|w| w.check());
    let (notes, error) = match checked {
        Ok(n) => (n, None),
        Err(e) => (Vec::new(), Some(e.to_string())),
    };
    WorkflowInfo {
        id,
        name,
        created_at,
        notes,
        error,
    }
}

/// 自作ワークフロー（ComfyUI の「Export (API)」の JSON）を確かめて保存する。焼けないものは保存しない。
#[command]
fn import_workflow(
    state: State<'_, AppState>,
    name: String,
    json: String,
) -> Result<WorkflowInfo, String> {
    let name = name.trim();
    if name.is_empty() {
        return Err("名前を入れてください".into());
    }
    let wf = kiln_core::workflow::Workflow::from_api_json(&json).map_err(|e| e.to_string())?;
    wf.check().map_err(|e| e.to_string())?;
    let now = runner::now_secs();
    let id = state
        .store
        .lock()
        .unwrap()
        .save_workflow(name, &json, now)
        .map_err(|e| e.to_string())?;
    Ok(workflow_info(id, name.to_string(), &json, now))
}

// ---- バックアップ ----

fn backup_root(state: &AppState) -> Result<PathBuf, String> {
    let dir = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?
        .backup_dir;
    Ok(if dir.trim().is_empty() {
        default_backup_root(state)
    } else {
        PathBuf::from(dir.trim())
    })
}

/// 置き場を指定していないときの置き場: KsanHub のバックアップの保存先の `kiln\app-backups`。
/// 前の既定の置き場（作業フォルダの backups）にあったバックアップは、そこへ移す。
pub(crate) fn default_backup_root(state: &AppState) -> PathBuf {
    let legacy = kiln_core::backup::default_root(&state.work_dir());
    let Some(home) = std::env::var_os("USERPROFILE").map(PathBuf::from) else {
        return legacy;
    };
    kiln_core::backup::move_legacy_root(&legacy, &kiln_core::backup::ksanhub_app_root(&ksan_home(&home)))
}

/// 画面から渡す日時（フォルダ名に使う）。数字とハイフンだけを受け付ける。
fn check_stamp(stamp: &str) -> Result<(), String> {
    if stamp.is_empty()
        || stamp.len() > 32
        || !stamp.chars().all(|c| c.is_ascii_digit() || c == '-')
    {
        return Err("日時の形式が正しくありません".into());
    }
    Ok(())
}

#[command]
async fn backup_list(app: AppHandle) -> Result<Vec<kiln_core::backup::BackupEntry>, String> {
    off_main(move || Ok(kiln_core::backup::list(&backup_root(&app.state::<AppState>())?))).await
}

/// バックアップを作る。画像を含めると時間がかかるので、裏で行う。
#[command]
async fn backup_create(
    app: AppHandle,
    include_images: bool,
    include_videos: Option<bool>,
    stamp: String,
) -> Result<kiln_core::backup::BackupEntry, String> {
    check_stamp(&stamp)?;
    crate::host::async_runtime::spawn_blocking(move || {
        let state = app.state::<AppState>();
        let root = backup_root(&state)?;
        let store = state.store.lock().unwrap();
        kiln_core::backup::create(
            &store,
            &state.images_dir(),
            &root,
            include_images,
            runner::now_secs(),
            &stamp,
        )
        .and_then(|mut entry| {
            entry.manifest = kiln_core::backup::add_videos(
                std::path::Path::new(&entry.dir),
                &rokuro::videos_dir(&app),
                include_videos.unwrap_or(false),
            )?;
            Ok(entry)
        })
        .map_err(|e| e.to_string())
    })
    .await
    .map_err(|e| e.to_string())?
}

/// バックアップから復元する。焼成中は断る。先に今のデータを自動でバックアップする。
#[command]
async fn backup_restore(
    app: AppHandle,
    dir: String,
    stamp: String,
) -> Result<kiln_core::backup::RestoreResult, String> {
    check_stamp(&stamp)?;
    crate::host::async_runtime::spawn_blocking(move || {
        let state = app.state::<AppState>();
        if state.running.swap(true, Ordering::SeqCst) {
            return Err("生成中は復元できません".into());
        }
        let result = (|| {
            let root = backup_root(&state)?;
            let mut store = state.store.lock().unwrap();
            kiln_core::backup::restore(
                &mut store,
                &state.images_dir(),
                &root,
                std::path::Path::new(&dir),
                runner::now_secs(),
                &stamp,
            )
            .and_then(|r| {
                kiln_core::backup::restore_videos(&store, std::path::Path::new(&dir), &rokuro::videos_dir(&app), &stamp)?;
                Ok(r)
            })
            .map_err(|e| e.to_string())
        })();
        state.running.store(false, Ordering::SeqCst);
        state.queue_wake.notify_one();
        result
    })
    .await
    .map_err(|e| e.to_string())?
}

// ---- 焼成キュー ----

/// 焼成をキューに入れる。`scheduled_at`（UNIX 秒）を指定すると、その時刻まで始めない。
#[command]
fn enqueue_run(
    state: State<'_, AppState>,
    req: serde_json::Value,
    label: String,
    scheduled_at: Option<i64>,
) -> Result<i64, String> {
    // 中身が焼成の依頼として読めるかを、入れる前に確かめる
    let parsed: RunRequest = serde_json::from_value(req.clone())
        .map_err(|e| format!("生成の依頼として読めません: {e}"))?;
    if parsed.target == 0 {
        return Err("採用の枚数は1以上にしてください".into());
    }
    let label: String = label.trim().chars().take(80).collect();
    let id = state
        .store
        .lock()
        .unwrap()
        .enqueue(
            &label,
            parsed.target,
            &req.to_string(),
            scheduled_at,
            runner::now_secs(),
        )
        .map_err(|e| e.to_string())?;
    state.queue_wake.notify_one();
    Ok(id)
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct QueueView {
    paused: bool,
    items: Vec<kiln_core::store::QueueItem>,
}

#[command]
fn list_queue(state: State<'_, AppState>) -> Result<QueueView, String> {
    let items = state
        .store
        .lock()
        .unwrap()
        .queue(10)
        .map_err(|e| e.to_string())?;
    Ok(QueueView {
        paused: state.queue_paused.load(Ordering::SeqCst),
        items,
    })
}

#[command]
fn cancel_queued(state: State<'_, AppState>, id: i64) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .cancel_queued(id)
        .map_err(|e| e.to_string())
}

#[command]
fn move_queued(state: State<'_, AppState>, id: i64, up: bool) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .move_queued(id, up)
        .map_err(|e| e.to_string())
}

#[command]
fn clear_finished_queue(state: State<'_, AppState>) -> Result<usize, String> {
    state
        .store
        .lock()
        .unwrap()
        .clear_finished_queue()
        .map_err(|e| e.to_string())
}

#[command]
fn set_queue_paused(state: State<'_, AppState>, paused: bool) {
    state.queue_paused.store(paused, Ordering::SeqCst);
    let _ = state.store.lock().unwrap().set_queue_paused(paused);
    state.queue_wake.notify_one();
}

/// 中断した予約を、残りの枚数で待ちに戻す。
#[command]
fn resume_queued(app: AppHandle, id: i64) -> Result<bool, String> {
    let ok = app.state::<AppState>().store.lock().unwrap().resume_queued(id).map_err(|e| e.to_string())?;
    let _ = app.emit("queue-update", ());
    Ok(ok)
}

// ---- 動作の確認 ----

/// 動作の確認（自己診断）。
#[command]
async fn run_doctor(app: AppHandle) -> Vec<doctor::Check> {
    doctor::run(&app).await
}

/// 作業フォルダを変える。`move_images` なら、これまでの画像も移して記録の場所を付け替える。
#[command]
async fn set_work_dir(
    app: AppHandle,
    path: String,
    move_images: bool,
) -> Result<workdir::Changed, String> {
    crate::host::async_runtime::spawn_blocking(move || workdir::change(&app, &path, move_images))
        .await
        .map_err(|e| e.to_string())?
}

/// KsanHub のデータの場所（KSANHUB_HOME）を移したあとも、ComfyUI の場所が前の場所の Kiln の ComfyUI
/// （`<前の場所>\.ksanhub\Kiln\ComfyUI`。Kiln が入れた ComfyUI の置き場）を指したままなら、今のデータの場所の同じフォルダ
/// （`<データの場所>\ComfyUI`）を返す。今の場所に ComfyUI がそろっている（移したときにいっしょに写した）ときだけ。
/// 前の場所は控えとして残るので、付け替えないと、遅いドライブに残った控えの ComfyUI を使い続ける。
/// 自分で別の場所に入れた ComfyUI（`…\Kiln\ComfyUI` でないもの）は変えない。
fn rebase_comfy_dir(comfy_dir: &str, data_dir: &std::path::Path) -> Option<String> {
    use std::path::Path;
    let old = Path::new(comfy_dir.trim());
    let name = |p: Option<&Path>| p.and_then(Path::file_name).map(|n| n.to_string_lossy().to_lowercase());
    let kiln_managed = name(Some(old)).as_deref() == Some("comfyui")
        && name(old.parent()).as_deref() == Some("kiln")
        && name(old.parent().and_then(Path::parent)).as_deref() == Some(".ksanhub");
    if !kiln_managed {
        return None;
    }
    let new = data_dir.join("ComfyUI");
    let trim = |p: &Path| p.to_string_lossy().trim_end_matches(['\\', '/']).to_lowercase();
    if trim(old) == trim(&new) {
        return None;
    }
    // `%USERPROFILE%\.ksanhub`（今の場所へのジャンクション）を通した書き方なら、同じ場所
    if let (Ok(a), Ok(b)) = (old.canonicalize(), new.canonicalize()) {
        if a == b {
            return None;
        }
    }
    let installed = new.join("ComfyUI").join("main.py").is_file() || new.join("main.py").is_file();
    installed.then(|| new.display().to_string())
}

/// 自作アプリのデータをまとめる場所。KsanHub の「場所を変更」で移していれば環境変数 KSANHUB_HOME、なければ `<ホーム>\.ksanhub`。
/// （移した場合も `<ホーム>\.ksanhub` は新しい場所へのジャンクションになっている。テストでは環境変数を見ない）
pub(crate) fn ksan_home(home: &std::path::Path) -> PathBuf {
    #[cfg(not(test))]
    if let Some(v) = std::env::var_os("KSANHUB_HOME").filter(|v| !v.is_empty()) {
        return PathBuf::from(v);
    }
    home.join(".ksanhub")
}

/// データの置き場: `%USERPROFILE%\.ksanhub\Kiln`（自作アプリのデータをまとめる場所。[`ksan_home`]）。
/// 前の場所（`%APPDATA%\com.ksan1333.kiln`）にあれば、フォルダーごと移す（同じドライブなので名前を変えるだけ）。
/// 使用中などで移せなければ、今回は前の場所を使い、次に開いたときにまた試す。
/// 戻り値: (使う場所, 前の場所から移したか)
fn resolve_data_dir(home: Option<PathBuf>, legacy: PathBuf) -> (PathBuf, bool) {
    let Some(home) = home else {
        return (legacy, false);
    };
    let dir = ksan_home(&home).join("Kiln");
    if dir.exists() || !legacy.exists() {
        return (dir, false);
    }
    let moved = dir
        .parent()
        .map(|p| std::fs::create_dir_all(p).is_ok())
        .unwrap_or(false)
        && std::fs::rename(&legacy, &dir).is_ok();
    if moved {
        (dir, true)
    } else {
        (legacy, false)
    }
}

#[cfg(test)]
mod comfy_dir_tests {
    use super::rebase_comfy_dir;

    #[test]
    fn follows_the_data_folder_when_it_moved() {
        let root = std::env::temp_dir().join(format!("kiln-comfydir-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&root);
        let old = root.join("E").join("@KSAN").join(".ksanhub").join("Kiln").join("ComfyUI");
        let data = root.join("C").join(".ksanhub-local").join(".ksanhub").join("Kiln");
        std::fs::create_dir_all(old.join("ComfyUI")).unwrap();
        let old_s = old.display().to_string();
        // 今の場所に ComfyUI がなければ、変えない
        assert_eq!(rebase_comfy_dir(&old_s, &data), None);
        std::fs::create_dir_all(data.join("ComfyUI").join("ComfyUI")).unwrap();
        std::fs::write(data.join("ComfyUI").join("ComfyUI").join("main.py"), b"").unwrap();
        let new_s = data.join("ComfyUI").display().to_string();
        assert_eq!(rebase_comfy_dir(&old_s, &data).as_deref(), Some(new_s.as_str()));
        // 大文字・小文字や末尾の区切りが違っても、前の場所の Kiln の ComfyUI なら同じ
        assert_eq!(rebase_comfy_dir(&format!("{}\\", old_s.to_uppercase()), &data).as_deref(), Some(new_s.as_str()));
        // もう今の場所なら、変えない
        assert_eq!(rebase_comfy_dir(&new_s, &data), None);
        // 自分で入れた ComfyUI・空の設定は、変えない
        let own = root.join("D").join("Tools").join("ComfyUI").display().to_string();
        assert_eq!(rebase_comfy_dir(&own, &data), None);
        let other_home = root.join("D").join("apps").join("Kiln").join("ComfyUI").display().to_string();
        assert_eq!(rebase_comfy_dir(&other_home, &data), None);
        assert_eq!(rebase_comfy_dir("", &data), None);
        let _ = std::fs::remove_dir_all(&root);
    }
}

#[cfg(test)]
mod data_dir_tests {
    use super::resolve_data_dir;

    fn tmp(name: &str) -> std::path::PathBuf {
        let d = std::env::temp_dir().join(format!("kiln-datadir-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn moves_the_old_folder_once() {
        let root = tmp("move");
        let legacy = root.join("roaming").join("com.ksan1333.kiln");
        std::fs::create_dir_all(legacy.join("images")).unwrap();
        std::fs::write(legacy.join("kiln.db"), b"db").unwrap();
        let home = root.join("home");
        let (dir, moved) = resolve_data_dir(Some(home.clone()), legacy.clone());
        assert!(moved);
        assert_eq!(dir, home.join(".ksanhub").join("Kiln"));
        assert!(dir.join("kiln.db").exists() && dir.join("images").is_dir());
        assert!(!legacy.exists());
        // 2 回目は何もしない
        assert_eq!(resolve_data_dir(Some(home.clone()), legacy), (dir, false));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[test]
    fn new_install_uses_the_new_place() {
        let root = tmp("new");
        let (dir, moved) = resolve_data_dir(Some(root.join("home")), root.join("none"));
        assert!(!moved);
        assert_eq!(dir, root.join("home").join(".ksanhub").join("Kiln"));
        let _ = std::fs::remove_dir_all(&root);
    }

    #[cfg(windows)]
    #[test]
    fn keeps_the_old_folder_while_in_use() {
        use std::os::windows::fs::OpenOptionsExt;
        let root = tmp("lock");
        let legacy = root.join("old");
        std::fs::create_dir_all(&legacy).unwrap();
        let f = std::fs::OpenOptions::new()
            .write(true)
            .create(true)
            .share_mode(0)
            .open(legacy.join("kiln.db"))
            .unwrap();
        let (dir, moved) = resolve_data_dir(Some(root.join("home")), legacy.clone());
        assert!(!moved);
        assert_eq!(dir, legacy);
        drop(f);
        let _ = std::fs::remove_dir_all(&root);
    }
}

engine_macros::handlers![
    rokuro_cmd::rokuro_start,
    rokuro_cmd::rokuro_enqueue,
    rokuro_cmd::rokuro_suggest,
    rokuro_cmd::rokuro_translate,
    rokuro_cmd::rokuro_plan,
    rokuro_cmd::rokuro_setup_status,
    rokuro_cmd::rokuro_setup_install,
    rokuro_cmd::rokuro_install_gguf,
    rokuro_cmd::rokuro_continue,
    rokuro_cmd::rokuro_rethrow,
    tool_install::ollama_setup_install,
    tool_install::ollama_setup_cancel,
    comfy_setup::comfy_setup_status,
    comfy_setup::comfy_setup_install,
    comfy_setup::comfy_setup_cancel,
    compose_prompt,
    recommended_size,
    start_run,
    cancel_run,
    refs_like_image,
    model_parts,
    get_settings,
    list_recipes,
    llm_draft,
    llm_revise,
    vision_review,
    llm_models,
    image_summary,
    civitai_import,
    civitai_import_version,
    civitai_saved_overview,
    civitai_saved_models,
    civitai_sync_targets,
    civitai_create_collection,
    refs_cancel,
    refs_save,
    civitai_examples,
    civitai_download,
    civitai_cancel,
    civitai_set_token,
    civitai_clear_token,
    civitai_has_token,
    hf_repo,
    hf_download,
    hf_set_token,
    hf_clear_token,
    hf_has_token,
    materials_fill_tags,
    identify_model,
    train_crack_model,
    preflight,
    upqueue::enqueue_upscale,
    upqueue::cancel_upscale,
    enqueue_from_images,
    rerun_with_words,
    upscale_models,
    export_images,
    export_dir,
    trends,
    trend_summary,
    lora_compat,
    auto_settings,
    import_workflow,
    comfy_demand::comfy_demand,
    backup_list,
    backup_create,
    backup_restore,
    enqueue_run,
    list_queue,
    cancel_queued,
    move_queued,
    clear_finished_queue,
    set_queue_paused,
    resume_queued,
    lifecycle::engine_status,
    lifecycle::engine_set_idle,
    lifecycle::engine_stop,
    run_doctor,
    set_work_dir
];

/// エンジンを始める（データを開いて、裏の見張りを動かす）。
pub fn setup(app: &AppHandle, idle_secs: u64) -> Result<(), String> {
    let e = |e: &dyn std::fmt::Display| e.to_string();
    let data_dir = open_data_dir()?;
    single::take(&data_dir)?;
    let store = Store::open(&data_dir.join("kiln.db")).map_err(|x| e(&x))?;
    let _ = store.close_stale_queue();
    let _ = store.close_stale_rokuro_jobs(runner::now_secs());
    let mut settings = store.settings().map_err(|x| e(&x))?;
    let mut notices = Vec::new();
    // データの場所を移したあとも、ComfyUI の場所が前の場所（控え）を指したままなら、今の場所に付け替える
    if let Some(dir) = rebase_comfy_dir(&settings.comfy_dir, &data_dir) {
        if store.save_settings(&Settings { comfy_dir: dir.clone(), ..settings.clone() }).is_ok() {
            notices.push(format!(
                "ComfyUI の場所を、今のデータの場所（{dir}）に直しました。前は {} を使っていました（前の場所のファイルはそのまま残っています）",
                settings.comfy_dir
            ));
            settings.comfy_dir = dir;
        }
    }
    let paused = store.queue_paused().unwrap_or(false);
    // 作業フォルダー（設定が空か、使えなければデータのフォルダー）
    let work_dir = workdir::resolve(&settings.work_dir, &data_dir);
    std::fs::create_dir_all(work_dir.join("images")).map_err(|x| e(&x))?;
    app.manage(AppState {
        store: Mutex::new(store),
        gpu: Mutex::new(GpuMonitor::new()),
        cancel: Arc::new(AtomicBool::new(false)),
        running: AtomicBool::new(false),
        work_dir: std::sync::RwLock::new(work_dir),
        data_dir,
        downloads: materials::Downloads::new(),
        comfy: comfyproc::ComfyProcess::new(),
        queue_paused: AtomicBool::new(paused),
        queue_wake: tokio::sync::Notify::new(),
        notices: Mutex::new(notices),
    });
    app.manage(lifecycle::Life::new(idle_secs));
    app.manage(upqueue::UpscaleQueue::new());
    app.manage(refs::RefJobs::new());
    app.manage(archive::Moves::new());
    queue::spawn(app.clone());
    upqueue::spawn(app.clone());
    lifecycle::spawn(app.clone());
    Ok(())
}

pub use lifecycle::stop;

/// データの場所。前の場所（Kiln の古い版）にあれば移す。
fn open_data_dir() -> Result<PathBuf, String> {
    let home = std::env::home_dir();
    let legacy = std::env::var_os("APPDATA").map(PathBuf::from).unwrap_or_default().join("com.ksan1333.kiln");
    let (dir, moved) = resolve_data_dir(home, legacy.clone());
    std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
    if moved {
        // 記録にある画像の場所（絶対パス）を、移した先に付け替える
        if let Ok(store) = Store::open(&dir.join("kiln.db")) {
            let _ = store.rebase_image_paths(&legacy.join("images").display().to_string(), &dir.join("images").display().to_string());
        }
    }
    Ok(dir)
}

/// kiln.db の表の形だけを新しくする（ComfyUI も GPU も使わない）。新しくしたあとの版を返す。
pub fn migrate() -> Result<i64, String> {
    let dir = open_data_dir()?;
    single::take(&dir)?;
    Store::open(&dir.join("kiln.db")).map_err(|e| e.to_string())?;
    Ok(kiln_core::store::SCHEMA_VERSION)
}
