//! Kiln のアプリ本体。画面（React）から呼ばれるコマンドを定義する。
//! 処理の中身は `kiln-core` にあり、ここでは受け渡しと実行の管理だけを行う。

mod webview_data;
mod archive;
mod browser;
mod civitai_import;
mod civitai_saved;
mod civitai_sync;
mod comfy_setup;
mod comfyproc;
mod disk;
mod doctor;
mod gpu;
mod gpu_proc;
mod materials;
mod postproc;
mod queue;
mod refs;
mod runner;
mod tool_install;
mod workdir;
mod xyrun;

use std::{
    path::PathBuf,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, Ordering},
    },
};

use kiln_core::{
    check::{self, PreflightInput, Warning as CheckWarning},
    comfy::{ComfyClient, SystemStats},
    crack::{CrackModel, TrainSummary},
    export::ExportOptions,
    llm::{self, Draft, LlmConfig},
    metadata::{self, Summary},
    models::{LocalModel, Sidecar},
    prompt::{self, BaseModel, Composed, Orientation},
    settings::Settings,
    store::XyRecord,
    store::{Counts, ImageRecord, Recipe, RecipeInput, Store, Wildcard},
    template,
    trend::{self, Trends},
    workflow::GenParams,
    xy::{self, AxisKind, XyPlan},
};
use tauri::{AppHandle, Manager, State};

use gpu::{GpuMonitor, GpuReading};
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
}

/// ComfyUI に接続できるか確認し、GPU の情報を返す。
#[tauri::command]
async fn comfy_status(base_url: String) -> Result<SystemStats, String> {
    ComfyClient::new(base_url, "kiln")
        .system_stats()
        .await
        .map_err(|e| e.to_string())
}

/// ComfyUI に置かれているチェックポイントの一覧。
#[tauri::command]
async fn list_checkpoints(base_url: String) -> Result<Vec<String>, String> {
    ComfyClient::new(base_url, "kiln")
        .list_checkpoints()
        .await
        .map_err(|e| e.to_string())
}

/// 本文に品質タグとネガティブプロンプトを補う。
#[tauri::command]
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
#[tauri::command]
fn recommended_size(base_model: BaseModel, orientation: Orientation) -> (u32, u32) {
    base_model.resolution(orientation)
}

/// 目標枚数モードで焼成を始める。
#[tauri::command]
fn start_run(app: AppHandle, req: RunRequest) -> Result<i64, String> {
    runner::start(app, req)
}

/// 焼成を中止する。実行中の1枚も中断する。
#[tauri::command]
async fn cancel_run(state: State<'_, AppState>, base_url: String) -> Result<(), String> {
    state.cancel.store(true, Ordering::SeqCst);
    let _ = ComfyClient::new(base_url, "kiln").interrupt().await;
    Ok(())
}

#[tauri::command]
fn is_running(state: State<'_, AppState>) -> bool {
    state.running.load(Ordering::SeqCst)
}

/// 窯出しの絞り込み（タグ・日付）。
#[tauri::command]
fn query_images(
    state: State<'_, AppState>,
    query: kiln_core::store::ImageQuery,
    limit: u32,
    offset: u32,
) -> Result<Vec<ImageRecord>, String> {
    state
        .store
        .lock()
        .unwrap()
        .query_images(&query, limit.min(500), offset)
        .map_err(|e| e.to_string())
}

/// 絞り込みの候補（多いタグと、画像のある日）。
#[tauri::command]
fn image_facets(
    state: State<'_, AppState>,
    query: kiln_core::store::ImageQuery,
) -> Result<kiln_core::store::ImageFacets, String> {
    state
        .store
        .lock()
        .unwrap()
        .image_facets(&query, 40)
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn image_counts(state: State<'_, AppState>) -> Result<Counts, String> {
    state
        .store
        .lock()
        .unwrap()
        .counts()
        .map_err(|e| e.to_string())
}

/// 判定を手動で直す（誤判定の訂正）。
#[tauri::command]
fn set_image_verdict(state: State<'_, AppState>, id: i64, verdict: String) -> Result<bool, String> {
    if !["fired", "cracked", "bisque"].contains(&verdict.as_str()) {
        return Err("判定の値が正しくありません".into());
    }
    state
        .store
        .lock()
        .unwrap()
        .set_verdict(id, &verdict)
        .map_err(|e| e.to_string())
}

/// 画像に埋め込まれた生成設定（再生成に使う）。ステップ数・CFG・サンプラーは DB にないため画像から読む。
#[tauri::command]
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

/// ComfyUI に入っている WD14 Tagger のモデル一覧（ノードがなければ空）。
#[tauri::command]
async fn tagger_models(base_url: String) -> Result<Vec<String>, String> {
    ComfyClient::new(base_url, "kiln")
        .tagger_models()
        .await
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn set_image_rating(state: State<'_, AppState>, id: i64, rating: u8) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .set_rating(id, rating)
        .map_err(|e| e.to_string())
}

/// GPU の現在値。NVIDIA 以外や取得できない環境では null。
#[tauri::command]
fn gpu_status(state: State<'_, AppState>) -> Option<GpuReading> {
    state.gpu.lock().unwrap().read()
}

// ---- 設定 ----

#[tauri::command]
fn get_settings(state: State<'_, AppState>) -> Result<Settings, String> {
    state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn save_settings(state: State<'_, AppState>, mut settings: Settings) -> Result<(), String> {
    settings.validate()?;
    let store = state.store.lock().unwrap();
    // 作業フォルダは画像を移す処理（set_work_dir）でだけ変える。画面の古い値で上書きしない
    settings.work_dir = store.settings().map_err(|e| e.to_string())?.work_dir;
    store.save_settings(&settings).map_err(|e| e.to_string())
}

// ---- レシピ帳 ----

#[tauri::command]
fn list_recipes(state: State<'_, AppState>, query: String) -> Result<Vec<Recipe>, String> {
    state
        .store
        .lock()
        .unwrap()
        .list_recipes(&query)
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn save_recipe(
    state: State<'_, AppState>,
    id: Option<i64>,
    recipe: RecipeInput,
) -> Result<i64, String> {
    if recipe.name.trim().is_empty() || recipe.body.trim().is_empty() {
        return Err("名前と本文を入れてください".into());
    }
    state
        .store
        .lock()
        .unwrap()
        .save_recipe(id, &recipe, runner::now_secs())
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn delete_recipe(state: State<'_, AppState>, id: i64) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .delete_recipe(id)
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn use_recipe(state: State<'_, AppState>, id: i64) -> Result<(), String> {
    state
        .store
        .lock()
        .unwrap()
        .mark_recipe_used(id, runner::now_secs())
        .map_err(|e| e.to_string())
}

// ---- テンプレート変数・ワイルドカード ----

#[derive(serde::Serialize)]
struct Placeholders {
    variables: Vec<String>,
    wildcards: Vec<String>,
    /// 候補が登録されていないワイルドカード
    missing: Vec<String>,
}

#[tauri::command]
fn find_placeholders(state: State<'_, AppState>, text: String) -> Result<Placeholders, String> {
    let known: Vec<String> = state
        .store
        .lock()
        .unwrap()
        .wildcards()
        .map_err(|e| e.to_string())?
        .into_iter()
        .map(|w| w.name)
        .collect();
    let wildcards = template::wildcards(&text);
    let missing = wildcards
        .iter()
        .filter(|w| !known.contains(w))
        .cloned()
        .collect();
    Ok(Placeholders {
        variables: template::variables(&text),
        wildcards,
        missing,
    })
}

#[tauri::command]
fn list_wildcards(state: State<'_, AppState>) -> Result<Vec<Wildcard>, String> {
    state
        .store
        .lock()
        .unwrap()
        .wildcards()
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn save_wildcard(
    state: State<'_, AppState>,
    name: String,
    items: Vec<String>,
) -> Result<(), String> {
    let name = name.trim().trim_matches('_').to_string();
    if name.is_empty() || name.contains([' ', ',']) {
        return Err("ワイルドカード名には空白やカンマを使えません".into());
    }
    state
        .store
        .lock()
        .unwrap()
        .save_wildcard(&name, &items)
        .map_err(|e| e.to_string())
}

// ---- 素材（Civitai・手持ち） ----

#[tauri::command]
fn civitai_download(app: AppHandle, req: materials::DownloadRequest) -> Result<String, String> {
    materials::start_download(app, req)
}

/// Civitai のモデル・画像・投稿のページから、焼くのに要るものを読み込む。
#[tauri::command]
async fn civitai_import(app: AppHandle, url: String) -> Result<civitai_import::ImportResult, String> {
    civitai_import::import(&app, url).await
}

/// 版の id から、そのモデルを読み込む（サイトのダウンロードのリンクを Kiln の配置に回すとき）。
#[tauri::command]
async fn civitai_import_version(app: AppHandle, version_id: u64) -> Result<civitai_import::ImportResult, String> {
    civitai_import::import_version(&app, version_id).await
}

/// アカウントで保存したもの（コレクションと中身）。トークンの持ち主のアカウントを読む。
#[tauri::command]
async fn civitai_saved_overview(app: AppHandle) -> Result<civitai_saved::SavedOverview, String> {
    civitai_saved::overview(&app).await
}

/// 自分のコレクションと、いまの API キーでできること（保存・ダウンロードしたものを Civitai でも入れる先を、設定で選ぶ）。
#[tauri::command]
async fn civitai_sync_targets(app: AppHandle) -> Result<civitai_sync::SyncTargets, String> {
    civitai_sync::targets(&app).await
}

/// 非公開のコレクションを作る（kind は "Image" か "Model"）。
#[tauri::command]
async fn civitai_create_collection(
    app: AppHandle,
    name: String,
    kind: String,
) -> Result<kiln_core::civitai::CivitaiCollection, String> {
    civitai_sync::create_collection(&app, &name, &kind).await
}

/// 保存したモデルをまとめて読む（ダウンロードの前に、大きさと手持ちかを見せる）。
#[tauri::command]
async fn civitai_saved_models(app: AppHandle, ids: Vec<u64>) -> Result<Vec<civitai_saved::SavedModel>, String> {
    civitai_saved::models(&app, ids).await
}

/// 投稿の画像をすべて（生成情報ごと）。
#[tauri::command]
async fn civitai_post_images(app: AppHandle, post_id: u64) -> Result<Vec<kiln_core::civitai_page::ImageGen>, String> {
    civitai_import::post_images(&app, post_id).await
}

/// 版の作例（生成情報があるもの）。
#[tauri::command]
async fn civitai_examples(app: AppHandle, version_id: u64, nsfw: bool) -> Result<Vec<kiln_core::civitai_page::ImageGen>, String> {
    civitai_import::examples(&app, version_id, nsfw).await
}

#[tauri::command]
fn civitai_cancel(app: AppHandle, key: String) {
    materials::cancel_download(&app, &key);
}

/// トークンは OS の資格情報ストアに保存する（画面にもログにも出さない）。
#[tauri::command]
fn civitai_set_token(token: String) -> Result<(), String> {
    if token.trim().is_empty() {
        return Err("トークンが空です".into());
    }
    materials::set_token(&token)
}

#[tauri::command]
fn civitai_clear_token() -> Result<(), String> {
    materials::clear_token()
}

#[tauri::command]
fn civitai_has_token() -> bool {
    materials::token().is_some()
}

// ---- サイトの画面（Kiln のウィンドウの中で開いたサイト） ----

/// サイトを見せる（なければ作る）。子の WebView を作るので非同期にする（同期のコマンドでは止まる）。
#[tauri::command]
async fn site_show(app: AppHandle, site: String, url: Option<String>, bounds: browser::Bounds) -> Result<(), String> {
    browser::show(&app, &site, url, bounds).await
}

#[tauri::command]
fn site_bounds(app: AppHandle, site: String, bounds: browser::Bounds) -> Result<(), String> {
    browser::bounds(&app, &site, bounds)
}

#[tauri::command]
fn site_hide(app: AppHandle) {
    browser::hide_all(&app);
}

#[tauri::command]
fn site_go(app: AppHandle, site: String, action: String) -> Result<(), String> {
    browser::go(&app, &site, &action)
}

#[tauri::command]
fn site_navigate(app: AppHandle, site: String, url: String) -> Result<(), String> {
    browser::navigate(&app, &site, &url)
}

#[tauri::command]
async fn site_poll(app: AppHandle, site: String) -> Result<serde_json::Value, String> {
    browser::poll(&app, &site).await
}

#[tauri::command]
fn site_push(app: AppHandle, site: String, state: serde_json::Value) -> Result<(), String> {
    browser::push(&app, &site, &state)
}

// ---- 作例（サイトの画面で保存した画像） ----

#[tauri::command]
fn refs_save(app: AppHandle, req: refs::SaveRequest) -> Result<String, String> {
    refs::start_save(app, req)
}

#[tauri::command]
fn refs_cancel(app: AppHandle, key: String) {
    refs::cancel(&app, &key);
}

#[tauri::command]
fn refs_list(app: AppHandle, query: kiln_core::store::RefQuery) -> Result<Vec<refs::RefView>, String> {
    refs::list(&app, &query)
}

#[tauri::command]
fn refs_saved_ids(app: AppHandle, ids: Vec<String>) -> Result<Vec<String>, String> {
    refs::saved_ids(&app, &ids)
}

#[tauri::command]
fn refs_delete(app: AppHandle, id: i64) -> Result<(), String> {
    refs::delete(&app, id)
}

#[tauri::command]
async fn refs_resolve(app: AppHandle, id: i64) -> Result<civitai_import::ImportResult, String> {
    refs::resolve(&app, id).await
}

#[tauri::command]
fn refs_open_folder(app: AppHandle) -> Result<(), String> {
    refs::open_folder(&app)
}

// ---- 素材（Hugging Face） ----

#[tauri::command]
async fn hf_repo(id: String) -> Result<kiln_core::huggingface::HfRepo, String> {
    materials::hf_repo(id).await
}

#[tauri::command]
fn hf_download(app: AppHandle, req: materials::HfDownloadRequest) -> Result<String, String> {
    materials::hf_download(app, req)
}

#[tauri::command]
fn hf_set_token(token: String) -> Result<(), String> {
    if token.trim().is_empty() {
        return Err("トークンが空です".into());
    }
    materials::set_token_of(materials::HF_TOKEN, &token)
}

#[tauri::command]
fn hf_clear_token() -> Result<(), String> {
    materials::clear_token_of(materials::HF_TOKEN)
}

#[tauri::command]
fn hf_has_token() -> bool {
    materials::token_of(materials::HF_TOKEN).is_some()
}

/// ComfyUI がモデルの一覧を読み直すようにする（一覧を読む前に呼ぶ）。
#[tauri::command]
fn refresh_model_dirs(app: AppHandle) {
    materials::refresh_model_dirs(&app);
}

#[tauri::command]
fn local_models(app: AppHandle) -> Result<Vec<LocalModel>, String> {
    materials::local_models(&app)
}

/// 退避先（HDD など）にあるモデル（OFF のもの）。
#[tauri::command]
fn archived_models(app: AppHandle) -> Result<Vec<LocalModel>, String> {
    archive::archived_models(&app)
}

/// モデルの ON（ComfyUI の models へ）・OFF（退避先へ）を切り替える。裏で動かし、model-move で知らせる。
#[tauri::command]
fn model_set_active(app: AppHandle, path: String, active: bool) -> Result<(), String> {
    archive::set_active(app, path, active)
}

/// 退避先にしてよい場所かを確かめる（なければ作る）。素材の画面で退避先を決めるとき。
#[tauri::command]
fn model_archive_check(app: AppHandle, path: String) -> Result<String, String> {
    archive::check_dir(&app, &path).map(|p| p.display().to_string())
}

/// モデルを ComfyUI の models と退避先の両方から消す（ごみ箱へ）。
#[tauri::command]
fn model_delete(app: AppHandle, path: String) -> Result<archive::Deleted, String> {
    archive::delete(&app, &path)
}

#[tauri::command]
async fn identify_model(app: AppHandle, path: String) -> Result<Option<Sidecar>, String> {
    materials::identify(&app, path).await
}

/// ComfyUI に置かれている LoRA の一覧。
#[tauri::command]
async fn list_loras(base_url: String) -> Result<Vec<String>, String> {
    ComfyClient::new(base_url, "kiln")
        .list_loras()
        .await
        .map_err(|e| e.to_string())
}

/// 判定の記録を CSV で書き出す（破綻判定を学習させるためのデータ）。書き出したファイルのパスを返す。
#[tauri::command]
fn export_training_data(state: State<'_, AppState>) -> Result<String, String> {
    let dir = state.work_dir().join("exports");
    std::fs::create_dir_all(&dir).map_err(|e| e.to_string())?;
    let path = dir.join(format!("kiln-training-{}.csv", runner::now_secs()));
    let n = state
        .store
        .lock()
        .unwrap()
        .export_training_csv(&path)
        .map_err(|e| e.to_string())?;
    Ok(format!("{}（{n}件）", path.display()))
}

// ---- 品質: 破綻スコアの学習と焼成前チェック ----

/// 窯出しでの最終判定から破綻スコアを学習し、保存する。
#[tauri::command]
fn train_crack_model(state: State<'_, AppState>) -> Result<TrainSummary, String> {
    let store = state.store.lock().unwrap();
    let samples = store.training_samples().map_err(|e| e.to_string())?;
    let (model, summary) = CrackModel::train(&samples).map_err(|e| e.to_string())?;
    store.save_crack_model(&model).map_err(|e| e.to_string())?;
    Ok(summary)
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct CrackStatus {
    trained_on: usize,
    holdout_accuracy: f32,
    holdout_size: usize,
    /// 今学習に使えるサンプル数（焼き上がり, ひび割れ）
    available_fired: usize,
    available_cracked: usize,
    min_per_class: usize,
}

#[tauri::command]
fn crack_model_status(state: State<'_, AppState>) -> Result<Option<CrackStatus>, String> {
    let store = state.store.lock().unwrap();
    let samples = store.training_samples().map_err(|e| e.to_string())?;
    let cracked = samples.iter().filter(|(_, c)| *c).count();
    let model = store.crack_model().map_err(|e| e.to_string())?;
    Ok(Some(CrackStatus {
        trained_on: model.as_ref().map(|m| m.trained_on).unwrap_or(0),
        holdout_accuracy: model.as_ref().map(|m| m.holdout_accuracy).unwrap_or(0.0),
        holdout_size: model.as_ref().map(|m| m.holdout_size).unwrap_or(0),
        available_fired: samples.len() - cracked,
        available_cracked: cracked,
        min_per_class: kiln_core::crack::MIN_PER_CLASS,
    }))
}

/// 焼成前の設定チェック。
#[tauri::command]
fn preflight(input: PreflightInput) -> Vec<CheckWarning> {
    check::preflight(&input)
}

// ---- ローカル LLM ----

/// 依頼文から本文の下書きを作る。焼成中は VRAM を取り合うので断る。
#[tauri::command]
async fn llm_draft(
    state: State<'_, AppState>,
    request: String,
    base_model: BaseModel,
) -> Result<Draft, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err(
            "焼成中は VRAM を空けるため、LLM を使えません。焼成が終わってから試してください".into(),
        );
    }
    let cfg = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?
        .llm;
    llm::draft(&cfg, base_model, &request)
        .await
        .map_err(|e| e.to_string())
}

/// 今の本文の改善案またはバリエーションを LLM に出してもらう。焼成中は断る。
#[tauri::command]
async fn llm_revise(
    state: State<'_, AppState>,
    req: llm::ReviseRequest,
    base_model: BaseModel,
) -> Result<Vec<Draft>, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err(
            "焼成中は VRAM を空けるため、LLM を使えません。焼成が終わってから試してください".into(),
        );
    }
    let cfg = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?
        .llm;
    llm::revise(&cfg, base_model, &req)
        .await
        .map_err(|e| e.to_string())
}

/// 画像を、画像を読める LLM に見てもらい、結果を記録する。焼成中は断る。
#[tauri::command]
async fn vision_review(state: State<'_, AppState>, id: i64) -> Result<ImageRecord, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err(
            "焼成中は VRAM を空けるため、LLM を使えません。焼成が終わってから試してください".into(),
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
#[tauri::command]
async fn llm_models(config: LlmConfig) -> Result<Vec<String>, String> {
    llm::list_models(&config).await.map_err(|e| e.to_string())
}

/// 画像をアップスケールする（ComfyUI のアップスケールモデルを使う）。
#[tauri::command]
async fn upscale_image(app: AppHandle, base_url: String, id: i64) -> Result<ImageRecord, String> {
    postproc::upscale(&app, &base_url, id).await
}

/// KSampler で選べるサンプラーとスケジューラー。
#[tauri::command]
async fn sampler_options(base_url: String) -> Result<(Vec<String>, Vec<String>), String> {
    ComfyClient::new(base_url, "kiln")
        .sampler_options()
        .await
        .map_err(|e| e.to_string())
}

/// ComfyUI に置かれているアップスケールモデルの一覧。
#[tauri::command]
async fn upscale_models(base_url: String) -> Result<Vec<String>, String> {
    ComfyClient::new(base_url, "kiln")
        .list_upscale_models()
        .await
        .map_err(|e| e.to_string())
}

/// 画像を書き出す。`options` を省略すると設定画面の値を使う。
#[tauri::command]
async fn export_images(
    app: AppHandle,
    ids: Vec<i64>,
    options: Option<ExportOptions>,
) -> Result<postproc::ExportResult, String> {
    postproc::export_images(&app, ids, options).await
}

/// 書き出し先のフォルダ（設定が空なら既定の場所）。
#[tauri::command]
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
#[tauri::command]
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

/// ★が `threshold` 以上の画像に共通する設定とタグ。
#[tauri::command]
fn trends(state: State<'_, AppState>, threshold: u8) -> Result<Trends, String> {
    let rows = state
        .store
        .lock()
        .unwrap()
        .trend_rows()
        .map_err(|e| e.to_string())?;
    Ok(trend::analyze(&rows, threshold))
}

/// 試し焼き（X/Y 比較）を始める。
#[tauri::command]
fn start_xy(app: AppHandle, req: xyrun::XyRequest) -> Result<i64, String> {
    xyrun::start(app, req)
}

/// 軸の値の入力欄を値の一覧にする（範囲の書き方も展開する）。
#[tauri::command]
fn xy_values(axis: AxisKind, text: String) -> Result<Vec<String>, String> {
    xy::parse_values(&axis, &text).map_err(|e| e.to_string())
}

/// 試し焼きの1マスの設定（焼成画面へ送るため）。
#[tauri::command]
fn xy_cell_params(plan: XyPlan, xi: usize, yi: usize) -> Result<GenParams, String> {
    plan.cells()
        .map_err(|e| e.to_string())?
        .into_iter()
        .find(|c| c.xi == xi && c.yi == yi)
        .map(|c| c.params)
        .ok_or_else(|| "そのマスはありません".into())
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
#[tauri::command]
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

#[tauri::command]
fn list_workflows(state: State<'_, AppState>) -> Result<Vec<WorkflowInfo>, String> {
    let rows = state
        .store
        .lock()
        .unwrap()
        .workflows()
        .map_err(|e| e.to_string())?;
    Ok(rows
        .into_iter()
        .map(|(id, name, json, at)| workflow_info(id, name, &json, at))
        .collect())
}

#[tauri::command]
fn delete_workflow(state: State<'_, AppState>, id: i64) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .delete_workflow(id)
        .map_err(|e| e.to_string())
}

/// 試し焼きの記録（新しい順）。
#[tauri::command]
fn list_xy(state: State<'_, AppState>) -> Result<Vec<XyRecord>, String> {
    state
        .store
        .lock()
        .unwrap()
        .list_xy(30)
        .map_err(|e| e.to_string())
}

/// 試し焼きの記録と画像を消す。
#[tauri::command]
fn delete_xy(state: State<'_, AppState>, id: i64) -> Result<bool, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err("焼成中は消せません".into());
    }
    let deleted = state
        .store
        .lock()
        .unwrap()
        .delete_xy(id)
        .map_err(|e| e.to_string())?;
    // 画像はアプリのデータフォルダの中の、この試し焼き専用のフォルダだけを消す
    let dir = state.images_dir().join(format!("xy-{id}"));
    if dir.is_dir() {
        std::fs::remove_dir_all(&dir).map_err(|e| format!("画像を消せません: {e}"))?;
    }
    Ok(deleted)
}

/// 設定どおりに ComfyUI を起動する。
#[tauri::command]
fn comfy_start(app: AppHandle, state: State<'_, AppState>) -> Result<String, String> {
    let settings = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?;
    let plan = kiln_core::launch::plan(&settings.launch, &settings.comfy_dir)?;
    state
        .comfy
        .start(&app, &plan, &state.data_dir.join("comfyui.log"))?;
    Ok(plan.program)
}

/// Kiln から起動した ComfyUI を止める。焼成中は止めない。
#[tauri::command]
fn comfy_stop(state: State<'_, AppState>) -> Result<(), String> {
    if state.running.load(Ordering::SeqCst) {
        return Err("焼成中は ComfyUI を止められません。先に焼成を中止してください".into());
    }
    state.comfy.stop()
}

/// Kiln から起動した ComfyUI の状態と出力の末尾。
#[tauri::command]
fn comfy_process(state: State<'_, AppState>) -> comfyproc::ProcStatus {
    state.comfy.status()
}

/// 起動するコマンドの見込み（設定画面の確認用）。
#[tauri::command]
fn comfy_launch_plan(state: State<'_, AppState>) -> Result<String, String> {
    let settings = state
        .store
        .lock()
        .unwrap()
        .settings()
        .map_err(|e| e.to_string())?;
    let p = kiln_core::launch::plan(&settings.launch, &settings.comfy_dir)?;
    Ok(format!(
        "{} {}（作業フォルダ: {}）",
        p.program,
        p.args.join(" "),
        p.workdir.display()
    )
    .replace(" （", "（"))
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

#[tauri::command]
fn backup_location(state: State<'_, AppState>) -> Result<String, String> {
    Ok(backup_root(&state)?.display().to_string())
}

#[tauri::command]
fn backup_list(state: State<'_, AppState>) -> Result<Vec<kiln_core::backup::BackupEntry>, String> {
    Ok(kiln_core::backup::list(&backup_root(&state)?))
}

/// バックアップを作る。画像を含めると時間がかかるので、裏で行う。
#[tauri::command]
async fn backup_create(
    app: AppHandle,
    include_images: bool,
    stamp: String,
) -> Result<kiln_core::backup::BackupEntry, String> {
    check_stamp(&stamp)?;
    tauri::async_runtime::spawn_blocking(move || {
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
        .map_err(|e| e.to_string())
    })
    .await
    .map_err(|e| e.to_string())?
}

/// バックアップから復元する。焼成中は断る。先に今のデータを自動でバックアップする。
#[tauri::command]
async fn backup_restore(
    app: AppHandle,
    dir: String,
    stamp: String,
) -> Result<kiln_core::backup::RestoreResult, String> {
    check_stamp(&stamp)?;
    tauri::async_runtime::spawn_blocking(move || {
        let state = app.state::<AppState>();
        if state.running.swap(true, Ordering::SeqCst) {
            return Err("焼成中は復元できません".into());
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
            .map_err(|e| e.to_string())
        })();
        state.running.store(false, Ordering::SeqCst);
        result
    })
    .await
    .map_err(|e| e.to_string())?
}

// ---- 焼成キュー ----

/// 焼成をキューに入れる。`scheduled_at`（UNIX 秒）を指定すると、その時刻まで始めない。
#[tauri::command]
fn enqueue_run(
    state: State<'_, AppState>,
    req: serde_json::Value,
    label: String,
    scheduled_at: Option<i64>,
) -> Result<i64, String> {
    // 中身が焼成の依頼として読めるかを、入れる前に確かめる
    let parsed: RunRequest = serde_json::from_value(req.clone())
        .map_err(|e| format!("焼成の依頼として読めません: {e}"))?;
    if parsed.target == 0 {
        return Err("焼き上がりの枚数は1以上にしてください".into());
    }
    let label: String = label.trim().chars().take(80).collect();
    state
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
        .map_err(|e| e.to_string())
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct QueueView {
    paused: bool,
    items: Vec<kiln_core::store::QueueItem>,
}

#[tauri::command]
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

#[tauri::command]
fn cancel_queued(state: State<'_, AppState>, id: i64) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .cancel_queued(id)
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn move_queued(state: State<'_, AppState>, id: i64, up: bool) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .move_queued(id, up)
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn clear_finished_queue(state: State<'_, AppState>) -> Result<usize, String> {
    state
        .store
        .lock()
        .unwrap()
        .clear_finished_queue()
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn set_queue_paused(state: State<'_, AppState>, paused: bool) {
    state.queue_paused.store(paused, Ordering::SeqCst);
}

// ---- ディスク管理 ----

#[tauri::command]
async fn disk_usage(app: AppHandle) -> Result<disk::Usage, String> {
    tauri::async_runtime::spawn_blocking(move || disk::usage(&app))
        .await
        .map_err(|e| e.to_string())?
}

/// 棄却した画像（★なし、`days` 日より前）をごみ箱へ移す。`apply` が false なら数えるだけ。
#[tauri::command]
async fn clean_rejected(app: AppHandle, days: u32, apply: bool) -> Result<disk::Cleanup, String> {
    tauri::async_runtime::spawn_blocking(move || disk::clean_rejected(&app, days, apply))
        .await
        .map_err(|e| e.to_string())?
}

// ---- キャラクターシート ----

#[tauri::command]
fn list_characters(state: State<'_, AppState>) -> Result<Vec<kiln_core::store::Character>, String> {
    state
        .store
        .lock()
        .unwrap()
        .characters()
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn save_character(
    state: State<'_, AppState>,
    id: Option<i64>,
    character: kiln_core::store::CharacterInput,
) -> Result<i64, String> {
    if character.name.trim().is_empty() {
        return Err("名前を入れてください".into());
    }
    state
        .store
        .lock()
        .unwrap()
        .save_character(id, &character, runner::now_secs())
        .map_err(|e| e.to_string())
}

#[tauri::command]
fn delete_character(state: State<'_, AppState>, id: i64) -> Result<bool, String> {
    state
        .store
        .lock()
        .unwrap()
        .delete_character(id)
        .map_err(|e| e.to_string())
}

/// 本文に、まだないタグだけを先頭に足す（キャラクターシートを使うとき）。
#[tauri::command]
fn prepend_tags(body: String, tags: String) -> String {
    prompt::prepend_tags(&body, &tags)
}

/// 動作の確認（自己診断）。
#[tauri::command]
async fn run_doctor(app: AppHandle) -> Vec<doctor::Check> {
    doctor::run(&app).await
}

/// 作業フォルダ（今の場所と、アプリのデータフォルダの既定の場所）。
#[tauri::command]
fn work_dir_info(state: State<'_, AppState>) -> (String, String) {
    (
        state.work_dir().display().to_string(),
        state.data_dir.display().to_string(),
    )
}

/// 作業フォルダを変える。`move_images` なら、これまでの画像も移して記録の場所を付け替える。
#[tauri::command]
async fn set_work_dir(
    app: AppHandle,
    path: String,
    move_images: bool,
) -> Result<workdir::Changed, String> {
    tauri::async_runtime::spawn_blocking(move || workdir::change(&app, &path, move_images))
        .await
        .map_err(|e| e.to_string())?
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

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_dialog::init())
        .setup(|app| {
            let legacy_dir = app.path().app_data_dir()?;
            let (data_dir, moved) = resolve_data_dir(app.path().home_dir().ok(), legacy_dir.clone());
            std::fs::create_dir_all(&data_dir)?;
            let store = Store::open(&data_dir.join("kiln.db"))?;
            if moved {
                // 記録にある画像の場所（絶対パス）を、移した先に付け替える
                let _ = store.rebase_image_paths(
                    &legacy_dir.join("images").display().to_string(),
                    &data_dir.join("images").display().to_string(),
                );
            }
            let _ = store.close_stale_xy();
            let _ = store.close_stale_queue();
            let settings = store.settings().unwrap_or_default();
            // 作業フォルダ（設定が空か、使えなければアプリのデータフォルダ）
            let work_dir = workdir::resolve(&settings.work_dir, &data_dir);
            std::fs::create_dir_all(work_dir.join("images"))?;
            workdir::allow_assets(app.handle(), &work_dir);
            workdir::allow_recorded(app.handle(), &store.image_roots().unwrap_or_default());
            app.manage(AppState {
                store: Mutex::new(store),
                gpu: Mutex::new(GpuMonitor::new()),
                cancel: Arc::new(AtomicBool::new(false)),
                running: AtomicBool::new(false),
                work_dir: std::sync::RwLock::new(work_dir),
                data_dir,
                downloads: materials::Downloads::new(),
                comfy: comfyproc::ComfyProcess::new(),
                queue_paused: AtomicBool::new(false),
            });
            queue::spawn(app.handle().clone());
            // 設定されていれば ComfyUI も起動する（すでに動いていれば何もしない）
            if settings.launch.auto_start {
                let handle = app.handle().clone();
                tauri::async_runtime::spawn(async move {
                    if ComfyClient::new(&settings.comfy_url, "kiln").system_stats().await.is_ok() {
                        return;
                    }
                    let state = handle.state::<AppState>();
                    let result = kiln_core::launch::plan(&settings.launch, &settings.comfy_dir)
                        .and_then(|plan| state.comfy.start(&handle, &plan, &state.data_dir.join("comfyui.log")));
                    if let Err(message) = result {
                        let _ = tauri::Emitter::emit(&handle, "comfy-process", serde_json::json!({ "state": "crashed", "code": null, "reason": message, "pid": null, "command": null, "log": [] }));
                    }
                });
            }
            // 画面は表示用データ（WebView2）の場所を %USERPROFILE%\.ksanhub\Kiln\webview にして作る
            let webview_dir = webview_data::create_windows(app, "Kiln")?;
            app.manage(browser::Browser { data_dir: webview_dir });
            app.manage(refs::RefJobs::new());
            app.manage(archive::Moves::new());
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            tool_install::ollama_setup_status,
            tool_install::ollama_setup_latest,
            tool_install::ollama_setup_install,
            tool_install::ollama_setup_cancel,
            comfy_setup::comfy_setup_status,
            comfy_setup::comfy_setup_latest,
            comfy_setup::comfy_setup_install,
            comfy_setup::comfy_setup_cancel,
            comfy_status,
            list_checkpoints,
            compose_prompt,
            recommended_size,
            start_run,
            cancel_run,
            is_running,
            query_images,
            image_facets,
            image_counts,
            set_image_verdict,
            set_image_rating,
            gpu_status,
            get_settings,
            save_settings,
            list_recipes,
            save_recipe,
            delete_recipe,
            use_recipe,
            find_placeholders,
            list_wildcards,
            save_wildcard,
            llm_draft,
            llm_revise,
            vision_review,
            llm_models,
            image_summary,
            tagger_models,
            civitai_import,
            civitai_import_version,
            civitai_post_images,
            civitai_saved_overview,
            civitai_saved_models,
            civitai_sync_targets,
            civitai_create_collection,
            archived_models,
            model_set_active,
            model_delete,
            model_archive_check,
            refs_cancel,
            site_show,
            site_bounds,
            site_hide,
            site_go,
            site_navigate,
            site_poll,
            site_push,
            refs_save,
            refs_list,
            refs_saved_ids,
            refs_delete,
            refs_resolve,
            refs_open_folder,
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
            local_models,
            refresh_model_dirs,
            identify_model,
            list_loras,
            export_training_data,
            train_crack_model,
            crack_model_status,
            preflight,
            upscale_image,
            upscale_models,
            export_images,
            export_dir,
            trends,
            auto_settings,
            start_xy,
            list_xy,
            delete_xy,
            sampler_options,
            xy_values,
            xy_cell_params,
            import_workflow,
            list_workflows,
            delete_workflow,
            comfy_start,
            comfy_stop,
            comfy_process,
            comfy_launch_plan,
            backup_location,
            backup_list,
            backup_create,
            backup_restore,
            enqueue_run,
            list_queue,
            cancel_queued,
            move_queued,
            clear_finished_queue,
            set_queue_paused,
            disk_usage,
            clean_rejected,
            list_characters,
            save_character,
            delete_character,
            prepend_tags,
            run_doctor,
            work_dir_info,
            set_work_dir
        ])
        .build(tauri::generate_context!())
        .expect("Kiln の起動に失敗しました")
        .run(|app, event| {
            // 終了するとき、Kiln が起動した ComfyUI を止める（設定で止めないこともできる）
            if let tauri::RunEvent::Exit = event {
                let state = app.state::<AppState>();
                let stop = state.store.lock().map(|s| s.settings().unwrap_or_default().launch.stop_on_exit).unwrap_or(true);
                if stop && state.comfy.is_ours_alive() {
                    let _ = state.comfy.stop();
                }
            }
        });
}
