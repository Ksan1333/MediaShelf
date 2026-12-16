//! Kiln のアプリ本体。画面（React）から呼ばれるコマンドを定義する。
//! 処理の中身は `kiln-core` にあり、ここでは受け渡しと実行の管理だけを行う。

mod webview_data;
mod archive;
mod browser;
mod civitai_import;
mod clipboard;
mod civitai_saved;
mod civitai_sync;
mod comfy_demand;
mod comfy_setup;
mod comfyproc;
mod disk;
mod doctor;
mod gpu;
mod gpu_proc;
mod materials;
mod model_parts;
mod postproc;
mod progress;
mod queue;
mod refs;
mod rerun;
mod rokuro;
mod rokuro_cmd;
mod rokuro_setup;
mod runner;
mod thumbs;
mod tool_install;
mod upqueue;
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
    /// 焼成キューの見張り役を起こす（予約を足した・焼成が終わった・ComfyUI が受け付けを始めたとき）
    pub queue_wake: tokio::sync::Notify,
    /// 起動したときのお知らせ（設定を直したなど）。画面が開いたら一度だけ出す
    pub notices: Mutex<Vec<String>>,
}

/// 起動したときのお知らせを返す（返したものは消す）。
#[tauri::command]
fn take_notices(state: State<'_, AppState>) -> Vec<String> {
    std::mem::take(&mut *state.notices.lock().unwrap())
}

/// クリップボードの文字（右クリックの「貼り付け」）。
#[tauri::command]
fn clipboard_text() -> Result<String, String> {
    clipboard::read_text()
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

/// 目標枚数モードで焼成を始める（モデルのファイルの見出しを読むので、画面のスレッドの外で）。
#[tauri::command]
async fn start_run(app: AppHandle, req: RunRequest) -> Result<i64, String> {
    off_main(move || runner::start(app, req)).await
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

/// 分析の LoRA の、★ごとの画像（2026-11-20）。model があればそのモデルのものだけ（分析の絞り込み）、star があればその★だけ（もっと見る）
#[tauri::command]
fn lora_shots(
    state: State<'_, AppState>,
    lora: String,
    model: Option<String>,
    star: Option<i64>,
    offset: u32,
    limit: u32,
) -> Result<kiln_core::store::LoraShots, String> {
    state
        .store
        .lock()
        .unwrap()
        .lora_shots(&lora, model.as_deref(), star, offset, limit.min(500))
        .map_err(|e| e.to_string())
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

/// 画像に自分で付ける印（★の理由）。空にすると消す
#[tauri::command]
fn set_image_marks(state: State<'_, AppState>, id: i64, marks: Vec<String>) -> Result<bool, String> {
    state.store.lock().unwrap().set_marks(id, &marks).map_err(|e| e.to_string())
}

/// GPU の現在値。NVIDIA 以外や取得できない環境では null。
/// 同期のコマンドは画面のスレッドで動くので、塞がないよう裏のスレッドで読む
#[tauri::command]
async fn gpu_status(app: AppHandle) -> Option<GpuReading> {
    tauri::async_runtime::spawn_blocking(move || app.state::<AppState>().gpu.lock().unwrap().read())
        .await
        .ok()
        .flatten()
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
    // LoRA のセットで入れる語も、焼成の画面（set_lora_words）でだけ変える。LoRA のグループも夜なべの欄（set_lora_groups）でだけ。
    // LoRA のジャンルも焼成の画面（set_lora_genre）でだけ
    let saved = store.settings().map_err(|e| e.to_string())?;
    settings.work_dir = saved.work_dir;
    settings.lora_words = saved.lora_words;
    settings.lora_groups = saved.lora_groups;
    settings.lora_genres = saved.lora_genres;
    store.save_settings(&settings).map_err(|e| e.to_string())
}

/// LoRA の名前をキーにする形（小文字・/ 区切り）
fn lora_key(name: &str) -> String {
    name.trim().replace('\\', "/").to_lowercase()
}

/// LoRA ごとの「セットで入れる語」
#[tauri::command]
fn get_lora_words(state: State<'_, AppState>) -> Result<std::collections::BTreeMap<String, String>, String> {
    Ok(state.store.lock().unwrap().settings().map_err(|e| e.to_string())?.lora_words)
}

/// LoRA の「セットで入れる語」を決める（空なら消す）。決めたあとの一覧を返す
#[tauri::command]
fn set_lora_words(state: State<'_, AppState>, name: String, words: String) -> Result<std::collections::BTreeMap<String, String>, String> {
    let key = lora_key(&name);
    if key.is_empty() {
        return Err("LoRA の名前がありません".into());
    }
    let tags: Vec<String> = words.split(',').map(|t| t.trim().to_string()).filter(|t| !t.is_empty()).collect();
    let store = state.store.lock().unwrap();
    let mut s = store.settings().map_err(|e| e.to_string())?;
    if tags.is_empty() {
        s.lora_words.remove(&key);
    } else {
        s.lora_words.insert(key, tags.join(", "));
    }
    store.save_settings(&s).map_err(|e| e.to_string())?;
    Ok(s.lora_words)
}

/// LoRA のジャンルを手で決めたもの（LoRA の名前を小文字・/ 区切りにしたもの → ジャンル）。自動で決めたものは local_models の genre
#[tauri::command]
fn get_lora_genres(state: State<'_, AppState>) -> Result<std::collections::BTreeMap<String, String>, String> {
    Ok(state.store.lock().unwrap().settings().map_err(|e| e.to_string())?.lora_genres)
}

/// LoRA のジャンルを手で決める（空なら手で決めたものを消し、自動に戻す）。決めたあとの一覧を返す
#[tauri::command]
fn set_lora_genre(state: State<'_, AppState>, name: String, genre: String) -> Result<std::collections::BTreeMap<String, String>, String> {
    let key = lora_key(&name);
    if key.is_empty() {
        return Err("LoRA の名前がありません".into());
    }
    let genre: String = genre.split_whitespace().collect::<Vec<_>>().join(" ");
    if genre.chars().count() > 40 {
        return Err("ジャンルの名前は 40 文字までにしてください".into());
    }
    let store = state.store.lock().unwrap();
    let mut s = store.settings().map_err(|e| e.to_string())?;
    if genre.is_empty() {
        s.lora_genres.remove(&key);
    } else {
        s.lora_genres.insert(key, genre);
    }
    store.save_settings(&s).map_err(|e| e.to_string())?;
    Ok(s.lora_genres)
}

/// 保存した LoRA のグループ（「絵柄」「キャラ」「ポーズ」など。夜なべの LoRA の組に読み込む）
#[tauri::command]
fn get_lora_groups(state: State<'_, AppState>) -> Result<Vec<kiln_core::settings::SavedLoraGroup>, String> {
    Ok(state.store.lock().unwrap().settings().map_err(|e| e.to_string())?.lora_groups)
}

/// 保存した LoRA のグループを置き換える（整えてから保存する。clean_lora_groups）。置き換えたあとの一覧を返す。
/// 1 つの LoRA は 1 つの組にだけ（ほかの組に入っているものを足す保存は断る。check_lora_groups。2026-11-20）
#[tauri::command]
fn set_lora_groups(state: State<'_, AppState>, groups: Vec<kiln_core::settings::SavedLoraGroup>) -> Result<Vec<kiln_core::settings::SavedLoraGroup>, String> {
    let store = state.store.lock().unwrap();
    let mut s = store.settings().map_err(|e| e.to_string())?;
    let next = kiln_core::settings::clean_lora_groups(groups);
    kiln_core::settings::check_lora_groups(&s.lora_groups, &next)?;
    s.lora_groups = next;
    store.save_settings(&s).map_err(|e| e.to_string())?;
    Ok(s.lora_groups)
}

// ---- レシピ（保存したプロンプト。2026-11-19 に一度消し、同じ日に戻した） ----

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
    let store = state.store.lock().unwrap();
    let list = store.wildcards().map_err(|e| e.to_string())?;
    // 見本の「組」で並べ替えた順に（2026-11-19）
    let order = store.settings().map(|s| s.wildcard_order).unwrap_or_default();
    Ok(kiln_core::settings::order_wildcards(list, &order, |w| w.name.as_str()))
}

/// 言葉の組の並びを保存する（見本の「組」で並べ替えたとき）。並べたあとの一覧を返す
#[tauri::command]
fn set_wildcard_order(state: State<'_, AppState>, names: Vec<String>) -> Result<Vec<Wildcard>, String> {
    let store = state.store.lock().unwrap();
    let mut s = store.settings().map_err(|e| e.to_string())?;
    let mut clean: Vec<String> = Vec::new();
    for n in names.iter().map(|n| n.trim()).filter(|n| !n.is_empty()) {
        if !clean.iter().any(|c| c.eq_ignore_ascii_case(n)) {
            clean.push(n.to_string());
        }
    }
    s.wildcard_order = clean;
    store.save_settings(&s).map_err(|e| e.to_string())?;
    let list = store.wildcards().map_err(|e| e.to_string())?;
    Ok(kiln_core::settings::order_wildcards(list, &s.wildcard_order, |w| w.name.as_str()))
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

/// ドライブを読み書きする処理を、画面のスレッドの外で動かす。
///
/// Tauri は async でないコマンドを画面のスレッド（メインスレッド）で動かす。ComfyUI の models フォルダが USB の HDD
/// などにあると、回り始めるのを待つ・ComfyUI がモデルを読んでいて待たされる間、ウィンドウ全体が固まる。
async fn off_main<T: Send + 'static>(f: impl FnOnce() -> Result<T, String> + Send + 'static) -> Result<T, String> {
    tauri::async_runtime::spawn_blocking(f)
        .await
        .map_err(|e| e.to_string())?
}

// ---- 素材（Civitai・手持ち） ----

#[tauri::command]
async fn civitai_download(app: AppHandle, req: materials::DownloadRequest) -> Result<String, String> {
    off_main(move || materials::start_download(app, req)).await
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

/// サイトのページの入力欄に、クリップボードの文字を貼り付ける（ページの右クリックの「貼り付け」）
#[tauri::command]
fn site_paste(app: AppHandle, site: String) -> Result<(), String> {
    let text = clipboard::read_text()?;
    if text.is_empty() {
        return Err("クリップボードに文字がありません".into());
    }
    browser::paste(&app, &site, &text)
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

/// img2img のもとの画像の大きさ（焼く大きさを縦横比に合わせるため）。
#[derive(Debug, Clone, serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct InitImageInfo {
    path: String,
    width: u32,
    height: u32,
}

/// 焼成の画面の「別に読み込むもの」: 選んだモデルにテキストエンコーダー・VAE が入っていなければ（拡散モデルだけの Anima など）、
/// ComfyUI に置かれているものの一覧と、勧めるもの、Hugging Face から入れられるもの。
#[tauri::command]
async fn model_parts(app: AppHandle, base_url: String, checkpoint: String) -> Result<model_parts::ModelPartsInfo, String> {
    model_parts::info(&app, &base_url, &checkpoint).await
}

/// img2img のもとの画像を確かめて大きさを返し、画面で見られるように表示を許可する（選んだファイルだけ）。
#[tauri::command]
async fn init_image_info(app: AppHandle, path: String) -> Result<InitImageInfo, String> {
    off_main(move || {
        let p = std::path::PathBuf::from(path.trim());
        if runner::init_image_ext(&p).is_none() {
            return Err("img2img のもとの画像は PNG・JPEG・WebP のファイルにしてください".into());
        }
        if !p.is_file() {
            return Err(format!("ファイルが見つかりません: {}", p.display()));
        }
        let (width, height) = kiln_core::export::image_size(&p).ok_or("画像として読めません（PNG・JPEG・WebP のファイルにしてください）")?;
        let _ = app.asset_protocol_scope().allow_file(&p);
        Ok(InitImageInfo { path: p.display().to_string(), width, height })
    })
    .await
}

/// 窯出しに並べるもの（焼いた画像と作例）。タブ・タグ・日で絞る。
#[tauri::command]
async fn out_items(app: AppHandle, query: kiln_core::store::OutQuery, limit: u32) -> Result<Vec<refs::OutView>, String> {
    off_main(move || refs::out_items(&app, &query, limit)).await
}

/// 窯出しの絞り込みの候補（作例も入れて数える）。
#[tauri::command]
async fn out_facets(app: AppHandle, query: kiln_core::store::OutQuery) -> Result<kiln_core::store::ImageFacets, String> {
    off_main(move || {
        app.state::<AppState>()
            .store
            .lock()
            .unwrap()
            .out_facets(&query, 40)
            .map_err(|e| e.to_string())
    })
    .await
}

/// 保存した作例の数（窯出しのタブに出す）。
#[tauri::command]
fn refs_count(state: State<'_, AppState>) -> Result<u32, String> {
    state.store.lock().unwrap().ref_total().map_err(|e| e.to_string())
}

/// 焼いた画像と同じ設定の作例（近い順。手持ちのモデルの付随情報を読むので、画面のスレッドの外で）。
#[tauri::command]
async fn refs_like_image(app: AppHandle, image_id: i64) -> Result<Vec<refs::SameRef>, String> {
    off_main(move || refs::like_image(&app, image_id, 24)).await
}

#[tauri::command]
fn refs_list(app: AppHandle, query: kiln_core::store::RefQuery) -> Result<Vec<refs::RefView>, String> {
    refs::list(&app, &query)
}

#[tauri::command]
fn refs_saved_ids(app: AppHandle, ids: Vec<String>) -> Result<Vec<String>, String> {
    refs::saved_ids(&app, &ids)
}

/// 作例を消す（画像のファイルも消すので、画面のスレッドの外で）。
#[tauri::command]
async fn refs_delete(app: AppHandle, id: i64) -> Result<(), String> {
    off_main(move || refs::delete(&app, id)).await
}

#[tauri::command]
async fn refs_resolve(app: AppHandle, id: i64) -> Result<civitai_import::ImportResult, String> {
    refs::resolve(&app, id).await
}

#[tauri::command]
fn refs_open_folder(app: AppHandle) -> Result<(), String> {
    refs::open_folder(&app)
}

/// 選んだ作例をまとめて消す（画像のファイルも消すので、画面のスレッドの外で）。
#[tauri::command]
async fn refs_delete_many(app: AppHandle, ids: Vec<i64>) -> Result<usize, String> {
    off_main(move || refs::delete_many(&app, &ids)).await
}

#[tauri::command]
fn refs_set_favorite(app: AppHandle, ids: Vec<i64>, favorite: bool) -> Result<usize, String> {
    refs::set_favorite(&app, &ids, favorite)
}

#[tauri::command]
fn refs_details(app: AppHandle, id: i64) -> Result<refs::RefDetails, String> {
    refs::details(&app, id)
}

#[tauri::command]
fn refs_authors(app: AppHandle) -> Result<Vec<refs::AuthorView>, String> {
    refs::authors(&app)
}

#[tauri::command]
async fn refs_fetch_info(app: AppHandle, id: i64) -> Result<refs::RefDetails, String> {
    refs::fetch_info(&app, id).await
}

// ---- 素材（Hugging Face） ----

#[tauri::command]
async fn hf_repo(id: String) -> Result<kiln_core::huggingface::HfRepo, String> {
    materials::hf_repo(id).await
}

#[tauri::command]
async fn hf_download(app: AppHandle, req: materials::HfDownloadRequest) -> Result<String, String> {
    off_main(move || materials::hf_download(app, req)).await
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
async fn refresh_model_dirs(app: AppHandle) -> Result<(), String> {
    off_main(move || {
        materials::refresh_model_dirs(&app);
        Ok(())
    })
    .await
}

#[tauri::command]
async fn local_models(app: AppHandle) -> Result<Vec<LocalModel>, String> {
    off_main(move || materials::local_models(&app)).await
}

/// 作例の画像（素材の画面で参考に並べる 4 枚）がまだないモデルの付随情報に、Civitai から取って書き足す。
/// 書き足したもの（ファイル → 作例の画像）を返す（前の版でダウンロード・照合したモデルは 1 枚しか覚えていない）。
#[tauri::command]
async fn materials_fill_previews(app: AppHandle, paths: Vec<String>) -> Result<std::collections::HashMap<String, Vec<String>>, String> {
    materials::fill_previews(&app, paths).await
}

/// LoRA の付随情報に Civitai のタグ（カテゴリー）を書き足し、決まったジャンルを返す（ファイル → ジャンル。分からなければ空）
#[tauri::command]
async fn materials_fill_tags(app: AppHandle, paths: Vec<String>) -> Result<std::collections::HashMap<String, String>, String> {
    materials::fill_tags(&app, paths).await
}

/// 退避先（HDD など）にあるモデル（OFF のもの）。
#[tauri::command]
async fn archived_models(app: AppHandle) -> Result<Vec<LocalModel>, String> {
    off_main(move || archive::archived_models(&app)).await
}

/// モデルの ON（ComfyUI の models へ）・OFF（退避先へ）を切り替える。裏で動かし、model-move で知らせる。
#[tauri::command]
async fn model_set_active(app: AppHandle, path: String, active: bool) -> Result<(), String> {
    off_main(move || archive::set_active(app, path, active)).await
}

/// 退避先にしてよい場所かを確かめる（なければ作る）。素材の画面で退避先を決めるとき。
#[tauri::command]
async fn model_archive_check(app: AppHandle, path: String) -> Result<String, String> {
    off_main(move || archive::check_dir(&app, &path).map(|p| p.display().to_string())).await
}

/// モデルを ComfyUI の models と退避先の両方から消す（ごみ箱へ）。
#[tauri::command]
async fn model_delete(app: AppHandle, path: String) -> Result<archive::Deleted, String> {
    off_main(move || archive::delete(&app, &path)).await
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
async fn export_training_data(app: AppHandle) -> Result<String, String> {
    off_main(move || {
        let state = app.state::<AppState>();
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
    })
    .await
}

// ---- 品質: 破綻スコアの学習と焼成前チェック ----

/// 窯出しでの最終判定から破綻スコアを学習し、保存する。
#[tauri::command]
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

/// 焼成前の相性のチェック: これまでに焼いた画像から、棄却されやすい LoRA と、相性の悪い組み合わせ
/// （LoRA どうし・モデルと LoRA）を数え、選んだものに当てはまれば知らせる。
/// `candidates` は夜なべで 1 枚ごとに足す候補の LoRA。画像の一覧を読むので、画面のスレッドの外で行う。
#[tauri::command]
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

/// 窯出しで選んだ焼いた画像を、まとめて焼成の予約（キュー）に入れる（同じ設定で再生成・シードだけ変える・img2img）。
/// アップスケールは `upqueue` の順番待ちに入れる。
#[tauri::command]
async fn enqueue_from_images(
    app: AppHandle,
    items: Vec<rerun::RerunItem>,
    mode: rerun::RerunMode,
) -> Result<rerun::RerunResult, String> {
    off_main(move || rerun::enqueue(&app, items, mode)).await
}

/// 選んだ焼いた画像のプロンプトを、言葉の注文に合わせてローカル LLM に直してもらい、焼成の予約に入れる。焼成中は断る。
#[tauri::command]
async fn rerun_with_words(
    app: AppHandle,
    items: Vec<rerun::RerunItem>,
    instruction: String,
    keep_seed: bool,
) -> Result<rerun::WordsResult, String> {
    rerun::enqueue_with_words(&app, items, &instruction, keep_seed).await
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

/// 夜なべの一覧（新しい順）
#[tauri::command]
fn explore_runs(state: State<'_, AppState>) -> Result<Vec<kiln_core::store::ExploreRun>, String> {
    state.store.lock().unwrap().explore_runs().map_err(|e| e.to_string())
}

/// 夜なべで焼いた画像（run_id を決めればその回だけ）
#[tauri::command]
fn explore_images(state: State<'_, AppState>, run_id: Option<i64>) -> Result<Vec<kiln_core::store::ExploreImage>, String> {
    state.store.lock().unwrap().explore_images(run_id).map_err(|e| e.to_string())
}

/// 夜なべの結果の数え（要素ごとと、良かった組み合わせ）
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct ExploreStats {
    factors: Vec<kiln_core::explore::FactorStat>,
    combos: Vec<ExploreComboStat>,
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct ExploreComboStat {
    stat: kiln_core::explore::FactorStat,
    combo: kiln_core::explore::Combo,
}

#[tauri::command]
fn explore_stats(state: State<'_, AppState>, run_id: Option<i64>) -> Result<ExploreStats, String> {
    let rows = state.store.lock().unwrap().explore_outcomes(run_id).map_err(|e| e.to_string())?;
    let factors = kiln_core::explore::summarize(&rows);
    let combos = kiln_core::explore::summarize_combos(&rows)
        .into_iter()
        .filter(|(s, _)| s.rated > 0)
        .take(12)
        .map(|(stat, combo)| ExploreComboStat { stat, combo })
        .collect();
    Ok(ExploreStats { factors, combos })
}

/// 夜なべの画像を、★を付けると分かることが多い順に（★のない焼き上がりだけ。ひび割れ・★のあるものは入れない）。
/// 見込みは、すべての夜なべの結果から数える（次の夜なべで学ぶのと同じ）
#[tauri::command]
fn explore_rating_order(state: State<'_, AppState>, run_id: Option<i64>) -> Result<Vec<i64>, String> {
    let store = state.store.lock().unwrap();
    let history = store.explore_outcomes(None).map_err(|e| e.to_string())?;
    let candidates: Vec<(i64, kiln_core::explore::Combo)> = store
        .explore_images(run_id)
        .map_err(|e| e.to_string())?
        .into_iter()
        .filter(|i| i.rating == 0 && i.verdict == "fired")
        .map(|i| (i.id, i.combo))
        .collect();
    Ok(kiln_core::explore::rating_order(&history, &candidates))
}

/// 夜なべの組み合わせを本文に入れる（「この組み合わせで焼く」）
#[tauri::command]
fn explore_apply(body: String, combo: kiln_core::explore::Combo) -> String {
    kiln_core::explore::apply(&body, &combo)
}

/// 素材（モデル・LoRA）を使った回数（焼いた画像とろくろの動画から）
#[tauri::command]
fn material_usage(state: State<'_, AppState>) -> Result<Vec<kiln_core::store::MaterialUse>, String> {
    state
        .store
        .lock()
        .unwrap()
        .material_usage()
        .map_err(|e| e.to_string())
}

/// ★が `threshold` 以上の画像に共通する設定とタグと、要素ごとの効き目など（insight）。
/// `model` を決めればそのモデルの画像だけで数える。`tz_offset` は日ごとの区切りに使う、UTC から何分進んでいるか（日本は 540）。
/// 見積もりに少し時間がかかるので、画面のスレッドの外で
#[tauri::command]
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

#[tauri::command]
async fn trend_summary(state: State<'_, AppState>, threshold: u8, model: Option<String>, tz_offset: Option<i32>) -> Result<TrendSummary, String> {
    if state.running.load(Ordering::SeqCst) {
        return Err("焼成中（夜なべも）は VRAM を空けるため、LLM を使えません。焼き終えてから試してください".into());
    }
    let (rows, cfg) = {
        let store = state.store.lock().unwrap();
        (store.trend_rows().map_err(|e| e.to_string())?, store.settings().map_err(|e| e.to_string())?.llm)
    };
    let tz = tz_offset.unwrap_or(0);
    let facts = off_main(move || Ok(kiln_core::insight::facts(&trend::analyze_with(&rows, threshold, model.as_deref(), tz), tz))).await?;
    let s = llm::summarize_insight(&cfg, &facts).await.map_err(|e| e.to_string())?;
    Ok(TrendSummary { points: s.points, next: s.next, facts })
}

/// 試し焼き（X/Y 比較）を始める（モデルのファイルの見出しを読むので、画面のスレッドの外で）。
#[tauri::command]
async fn start_xy(app: AppHandle, req: xyrun::XyRequest) -> Result<i64, String> {
    off_main(move || xyrun::start(app, req)).await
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
async fn comfy_start(app: AppHandle) -> Result<String, String> {
    off_main(move || {
        let state = app.state::<AppState>();
        let settings = state
            .store
            .lock()
            .unwrap()
            .settings()
            .map_err(|e| e.to_string())?;
        // 利用者が起動したので、落ちた・止めたあとに止めていた自動の起動も、また許す
        state.comfy.allow_auto();
        let plan = kiln_core::launch::plan(&settings.launch, &settings.comfy_dir)?;
        state
            .comfy
            .start(&app, &plan, &state.data_dir.join("comfyui.log"))?;
        Ok(plan.program)
    })
    .await
}

/// Kiln から起動した ComfyUI を止める。焼成中は止めない。
#[tauri::command]
async fn comfy_stop(app: AppHandle) -> Result<(), String> {
    off_main(move || {
        let state = app.state::<AppState>();
        if state.running.load(Ordering::SeqCst) {
            return Err("焼成中は ComfyUI を止められません。先に焼成を中止してください".into());
        }
        state.comfy.stop()
    })
    .await
}

/// Kiln から起動した ComfyUI の状態と出力の末尾。
#[tauri::command]
fn comfy_process(state: State<'_, AppState>) -> comfyproc::ProcStatus {
    state.comfy.status()
}

/// 起動するコマンドの見込み（設定画面の確認用）。
#[tauri::command]
async fn comfy_launch_plan(app: AppHandle) -> Result<String, String> {
    off_main(move || {
        let settings = app
            .state::<AppState>()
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
    })
    .await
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
async fn backup_location(app: AppHandle) -> Result<String, String> {
    off_main(move || Ok(backup_root(&app.state::<AppState>())?.display().to_string())).await
}

#[tauri::command]
async fn backup_list(app: AppHandle) -> Result<Vec<kiln_core::backup::BackupEntry>, String> {
    off_main(move || Ok(kiln_core::backup::list(&backup_root(&app.state::<AppState>())?))).await
}

/// バックアップを作る。画像を含めると時間がかかるので、裏で行う。
#[tauri::command]
async fn backup_create(
    app: AppHandle,
    include_images: bool,
    include_videos: Option<bool>,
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
    state.queue_wake.notify_one();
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

#[cfg_attr(mobile, tauri::mobile_entry_point)]
pub fn run() {
    tauri::Builder::default()
        .plugin(tauri_plugin_opener::init())
        .plugin(tauri_plugin_dialog::init())
        // 窯出しの一覧の縮小版
        .register_asynchronous_uri_scheme_protocol(thumbs::SCHEME, thumbs::handle)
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
            let _ = store.close_stale_rokuro_jobs(runner::now_secs());
            let mut settings = store.settings().unwrap_or_default();
            let mut notices = Vec::new();
            // データの場所を移したあとも、ComfyUI の場所が前の場所（控え）を指したままなら、今の場所に付け替える
            if let Some(dir) = rebase_comfy_dir(&settings.comfy_dir, &data_dir) {
                if store.save_settings(&kiln_core::settings::Settings { comfy_dir: dir.clone(), ..settings.clone() }).is_ok() {
                    notices.push(format!(
                        "ComfyUI の場所を、今のデータの場所（{dir}）に直しました。前は {} を使っていました（前の場所のファイルはそのまま残っています）",
                        settings.comfy_dir
                    ));
                    settings.comfy_dir = dir;
                }
            }
            // 作業フォルダ（設定が空か、使えなければアプリのデータフォルダ）
            let work_dir = workdir::resolve(&settings.work_dir, &data_dir);
            std::fs::create_dir_all(work_dir.join("images"))?;
            workdir::allow_assets(app.handle(), &work_dir);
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
                queue_wake: tokio::sync::Notify::new(),
                notices: Mutex::new(notices),
            });
            // 記録にある画像の置き場（作業フォルダを変えて画像を移さなかったときの前の場所）の表示の許可は、
            // 画面を作るのを待たせないよう裏で行う。開いてすぐの画面（焼成）は前の場所の画像を出さないので間に合う
            let handle = app.handle().clone();
            std::thread::spawn(move || {
                let roots = handle.state::<AppState>().store.lock().unwrap().image_roots().unwrap_or_default();
                workdir::allow_recorded(&handle, &roots);
            });
            queue::spawn(app.handle().clone());
            app.manage(upqueue::UpscaleQueue::new());
            upqueue::spawn(app.handle().clone());
            // ComfyUI は Kiln を開いただけでは起動しない（動かしておくだけで 1〜3 GB 使うため）。
            // 設定の「必要なときに自動で起動する」が ON なら、接続が要るときに起動する（comfy_demand）
            // 画面は表示用データ（WebView2）の場所を %USERPROFILE%\.ksanhub\Kiln\webview にして作る
            let webview_dir = webview_data::create_windows(app, "Kiln")?;
            app.manage(browser::Browser::new(webview_dir));
            app.manage(refs::RefJobs::new());
            app.manage(archive::Moves::new());
            Ok(())
        })
        .invoke_handler(tauri::generate_handler![
            clipboard_text,
            explore_runs,
            explore_images,
            explore_stats,
            explore_rating_order,
            explore_apply,
            rokuro_cmd::rokuro_start,
            rokuro_cmd::rokuro_enqueue,
            rokuro_cmd::rokuro_current,
            rokuro_cmd::rokuro_suggest,
            rokuro_cmd::rokuro_translate,
            rokuro_cmd::rokuro_plan,
            rokuro_cmd::rokuro_setup_status,
            rokuro_cmd::rokuro_setup_install,
            rokuro_cmd::rokuro_install_gguf,
            rokuro_cmd::list_clips,
            rokuro_cmd::clip_counts,
            rokuro_cmd::clip_counts_by_image,
            rokuro_cmd::get_clip,
            rokuro_cmd::set_clip_verdict,
            rokuro_cmd::set_clip_adopted,
            rokuro_cmd::set_clip_rating,
            rokuro_cmd::delete_clips,
            rokuro_cmd::clean_slumped_clips,
            rokuro_cmd::rokuro_continue,
            rokuro_cmd::rokuro_rethrow,
            rokuro_cmd::clip_file_exists,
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
            lora_shots,
            image_facets,
            image_counts,
            out_items,
            out_facets,
            refs_count,
            refs_like_image,
            init_image_info,
            model_parts,
            set_image_verdict,
            set_image_rating,
            set_image_marks,
            gpu_status,
            get_settings,
            save_settings,
            get_lora_words,
            set_lora_words,
            get_lora_genres,
            set_lora_genre,
            get_lora_groups,
            set_lora_groups,
            set_wildcard_order,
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
            site_paste,
            refs_save,
            refs_list,
            refs_saved_ids,
            refs_delete,
            refs_resolve,
            refs_open_folder,
            refs_delete_many,
            refs_set_favorite,
            take_notices,
            refs_details,
            refs_authors,
            refs_fetch_info,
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
            materials_fill_previews,
            materials_fill_tags,
            refresh_model_dirs,
            identify_model,
            list_loras,
            export_training_data,
            train_crack_model,
            crack_model_status,
            preflight,
            upqueue::enqueue_upscale,
            upqueue::upscale_status,
            upqueue::cancel_upscale,
            enqueue_from_images,
            rerun_with_words,
            upscale_models,
            export_images,
            export_dir,
            trends,
            trend_summary,
            lora_compat,
            material_usage,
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
            comfy_demand::comfy_demand,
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
