//! ComfyUI サーバーとの通信。
//!
//! 使うエンドポイント: `POST /prompt`、`GET /history/{id}`、`GET /queue`、`POST /queue`（取り消し）、`GET /view`、
//! `GET /system_stats`、`POST /interrupt`。
//! 待ち受けは 127.0.0.1 を前提とし、認証は扱わない。
//!
//! 生成を待つ間、ComfyUI はモデルの読み込みなどの重い処理で、問い合わせにすぐ答えないことがある。
//! 答えないだけ（時間切れ）なら待ち続け、つながらない（落ちた）ときだけ止める（[`WaitPolicy`]）。

use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum ComfyError {
    #[error("ComfyUI に接続できません（{0}）。起動しているか、接続先を確認してください")]
    Unreachable(String),
    /// つながったが、時間内に返事がなかった（モデルの読み込みなど、重い処理の最中のことが多い）
    #[error("ComfyUI の返事がありませんでした（{0}）。モデルの読み込みなど、重い処理の最中かもしれません")]
    Slow(String),
    /// 返事のない状態が長く続いた
    #[error("ComfyUI が {0} 分以上返事をしません。重い処理で固まっているか、止まっている可能性があります")]
    NotResponding(u64),
    /// 順番待ちにも履歴にもなくなった
    #[error("ComfyUI から生成が消えました（ComfyUI を起動し直した・ほかから取り消したなどの可能性があります）")]
    Lost,
    #[error("ComfyUI が投入を受け付けませんでした: {0}")]
    Rejected(String),
    /// 投入したワークフローのモデル・LoRA などが ComfyUI の一覧にない（素材の画面で OFF にした・消した・名前を変えた）。
    /// `input` は ComfyUI の入力の名前（lora_name・ckpt_name など）、`name` は指定したファイル（models からの場所）
    #[error("ComfyUI に{}「{}」がありません。モデルの画面で OFF にしたか、ファイルが消えています。ON に戻すか、使うのをやめてください", model_kind_label(input), short_file(name))]
    MissingModel { input: String, name: String },
    #[error("ComfyUI の応答を読めませんでした: {0}")]
    BadResponse(String),
    #[error("生成が失敗しました: {0}")]
    ExecutionFailed(String),
    #[error("{0} 秒待っても生成が終わりませんでした")]
    Timeout(u64),
    #[error("生成結果に画像がありません")]
    NoImage,
}

/// ComfyUI の入力の名前から、ファイルの種類（画面に出す名前）。モデルのファイルを選ぶ入力でなければ None
pub fn model_input_kind(input: &str) -> Option<&'static str> {
    Some(match input {
        "lora_name" => "LoRA",
        "ckpt_name" | "unet_name" => "モデル",
        "vae_name" => "VAE",
        "clip_name" | "clip_name1" | "clip_name2" | "clip_name3" => "テキストエンコーダー",
        "control_net_name" => "ControlNet",
        "model_name" => "アップスケールのモデル",
        _ => return None,
    })
}

fn model_kind_label(input: &str) -> &'static str {
    model_input_kind(input).unwrap_or("ファイル")
}

/// models からの場所のうち、ファイル名だけ
fn short_file(name: &str) -> &str {
    name.rsplit(['\\', '/']).next().unwrap_or(name)
}

/// `/prompt` が拒んだときの返事（`error` と、ノードごとの `node_errors`）から、分かりやすいエラーにする。
/// モデル・LoRA が一覧にないときは MissingModel（夜なべは、その LoRA を外して続けられる）、
/// ほかは ComfyUI の文に、どのノードの何がだめだったか（最初の 2 つまで）を添える
pub fn rejection(body: &Value) -> ComfyError {
    let mut notes: Vec<String> = Vec::new();
    if let Some(nodes) = body.get("node_errors").and_then(Value::as_object) {
        for node in nodes.values() {
            let class = node.get("class_type").and_then(Value::as_str).unwrap_or_default();
            for err in node.get("errors").and_then(Value::as_array).into_iter().flatten() {
                let extra = err.get("extra_info");
                let input = extra.and_then(|x| x.get("input_name")).and_then(Value::as_str).unwrap_or_default();
                let received = extra.and_then(|x| x.get("received_value")).and_then(Value::as_str);
                if err.get("type").and_then(Value::as_str) == Some("value_not_in_list") && model_input_kind(input).is_some() {
                    if let Some(name) = received {
                        return ComfyError::MissingModel { input: input.to_string(), name: name.to_string() };
                    }
                }
                let message = err.get("message").and_then(Value::as_str).unwrap_or_default();
                let details = err.get("details").and_then(Value::as_str).unwrap_or_default();
                let text = [message, details].iter().filter(|s| !s.is_empty()).copied().collect::<Vec<_>>().join(": ");
                if !text.is_empty() {
                    notes.push(if class.is_empty() { text } else { format!("{class}: {text}") });
                }
            }
        }
    }
    let message = body
        .get("error")
        .and_then(|e| e.get("message"))
        .and_then(Value::as_str)
        .map(str::to_string)
        .unwrap_or_else(|| body.to_string());
    if notes.is_empty() {
        ComfyError::Rejected(message)
    } else {
        notes.truncate(2);
        ComfyError::Rejected(format!("{message}（{}）", notes.join("／")))
    }
}

/// `/view` で取得するための画像の場所。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ImageRef {
    pub filename: String,
    #[serde(default)]
    pub subfolder: String,
    #[serde(rename = "type", default = "default_image_type")]
    pub kind: String,
}

fn default_image_type() -> String {
    "output".into()
}

#[derive(Debug, Clone, PartialEq)]
pub enum JobState {
    Running,
    Success(Vec<ImageRef>),
    Failed(String),
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct GpuInfo {
    pub name: String,
    pub vram_total: u64,
    pub vram_free: u64,
    /// ComfyUI（PyTorch）がすでに確保している量。DynamicVRAM（comfy-aimdo）で読み込んだモデルは PyTorch の外にあり、ここに入らない
    #[serde(default)]
    pub torch_vram_total: u64,
    /// PyTorch が確保していて、いま使っていない量（`vram_free` に含まれている）
    #[serde(default)]
    pub torch_vram_free: u64,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct SystemStats {
    pub comfyui_version: Option<String>,
    pub devices: Vec<GpuInfo>,
}

/// `/history/{id}` の応答から、ジョブの状態を読み取る。
/// まだ履歴に載っていなければ `Running`。
pub fn parse_history(prompt_id: &str, body: &Value) -> JobState {
    let Some(entry) = body.get(prompt_id) else {
        return JobState::Running;
    };
    let status = entry.get("status");
    let status_str = status
        .and_then(|s| s.get("status_str"))
        .and_then(Value::as_str);
    if status_str == Some("error") {
        let msg = status
            .and_then(|s| s.get("messages"))
            .and_then(Value::as_array)
            .and_then(|msgs| {
                msgs.iter().find_map(|m| {
                    let arr = m.as_array()?;
                    if arr.first()?.as_str()? == "execution_error" {
                        arr.get(1)?
                            .get("exception_message")?
                            .as_str()
                            .map(str::to_string)
                    } else {
                        None
                    }
                })
            })
            .unwrap_or_else(|| "原因不明のエラー".into());
        return JobState::Failed(msg);
    }
    let mut images = Vec::new();
    if let Some(outputs) = entry.get("outputs").and_then(Value::as_object) {
        // ノードIDの順に並べて、結果の順序を安定させる
        let mut ids: Vec<&String> = outputs.keys().collect();
        ids.sort_by_key(|id| id.parse::<u64>().unwrap_or(u64::MAX));
        for id in ids {
            if let Some(list) = outputs[id].get("images").and_then(Value::as_array) {
                images.extend(
                    list.iter()
                        .filter_map(|v| serde_json::from_value::<ImageRef>(v.clone()).ok())
                        .filter(|img| img.kind == "output"),
                );
            }
        }
    }
    JobState::Success(images)
}

/// 出力 1 つ（どのノードが出したか）。
#[derive(Debug, Clone, PartialEq)]
pub struct NodeOutput {
    pub node: String,
    pub file: ImageRef,
}

/// 履歴の出力を、ノードごとに全部読む（一時の置き場の PreviewImage・動画の SaveVideo も）。
/// 動画は `images` の中に入って返る（`animated: [true]`）。終わっていなければ空。
pub fn parse_outputs(prompt_id: &str, body: &Value) -> Vec<NodeOutput> {
    let Some(outputs) = body.get(prompt_id).and_then(|e| e.get("outputs")).and_then(Value::as_object) else {
        return Vec::new();
    };
    let mut out = Vec::new();
    for (node, v) in outputs {
        for key in ["images", "videos", "gifs"] {
            if let Some(list) = v.get(key).and_then(Value::as_array) {
                out.extend(
                    list.iter()
                        .filter_map(|x| serde_json::from_value::<ImageRef>(x.clone()).ok())
                        .map(|file| NodeOutput { node: node.clone(), file }),
                );
            }
        }
    }
    out
}

/// `/system_stats` の応答を読み取る。
pub fn parse_system_stats(body: &Value) -> Result<SystemStats, ComfyError> {
    let devices = body
        .get("devices")
        .and_then(Value::as_array)
        .ok_or_else(|| ComfyError::BadResponse("devices がありません".into()))?
        .iter()
        .map(|d| GpuInfo {
            name: d
                .get("name")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string(),
            vram_total: d.get("vram_total").and_then(Value::as_u64).unwrap_or(0),
            vram_free: d.get("vram_free").and_then(Value::as_u64).unwrap_or(0),
            torch_vram_total: d.get("torch_vram_total").and_then(Value::as_u64).unwrap_or(0),
            torch_vram_free: d.get("torch_vram_free").and_then(Value::as_u64).unwrap_or(0),
        })
        .collect();
    let comfyui_version = body
        .get("system")
        .and_then(|s| s.get("comfyui_version"))
        .and_then(Value::as_str)
        .map(str::to_string);
    Ok(SystemStats {
        comfyui_version,
        devices,
    })
}

/// ComfyUI の生成の失敗のうち、原因が分かるものの説明。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FailureHint {
    pub text: &'static str,
    /// 設定を変えないかぎり、何度焼いても同じになる（目標枚数まで繰り返さずに止める）
    pub fatal: bool,
}

/// ComfyUI の失敗の文（`exception_message`）から、分かる原因を日本語で返す。分からなければ None。
pub fn explain_failure(message: &str) -> Option<FailureHint> {
    let m = message.to_ascii_lowercase();
    if m.contains("clip input is invalid") {
        return Some(FailureHint {
            text: "モデルにテキストエンコーダー（CLIP）が入っていません。拡散モデルだけ（UNET 型）のモデル（Anima など）は、生成の画面の「別に読み込むもの」でテキストエンコーダーと VAE を選んでください",
            fatal: true,
        });
    }
    if m.contains("vae is invalid") {
        return Some(FailureHint {
            text: "モデルに VAE が入っていません。生成の画面の「別に読み込むもの」で VAE を選んでください",
            fatal: true,
        });
    }
    if m.contains("mat1 and mat2 shapes cannot be multiplied") || m.contains("size mismatch for") {
        return Some(FailureHint {
            text: "モデルと、テキストエンコーダー・VAE・LoRA などの組み合わせが合っていない可能性があります（ベースモデルの違うものを外すか、モデルに合うものを選んでください）",
            fatal: true,
        });
    }
    if m.contains("out of memory") || m.contains("allocation on device") {
        return Some(FailureHint {
            text: "GPU のメモリが足りませんでした。大きさや高解像度化の倍率を下げるか、GPU を使うほかのアプリを閉じてください",
            fatal: false,
        });
    }
    None
}

/// `/object_info/CheckpointLoaderSimple` の応答から、選べるモデル名の一覧を取り出す。
pub fn parse_checkpoint_list(body: &Value) -> Vec<String> {
    parse_combo_options(body, "CheckpointLoaderSimple", "ckpt_name")
}

/// `/object_info/{class}` の応答から、選択式の入力 `input` の選択肢を取り出す（名前順）。
/// 古い形式 `[[名前...]]` と新しい形式 `["COMBO", {"options": [名前...]}]` の両方に対応する。
/// ノードが入っていなければ空になる。
pub fn parse_combo_options(body: &Value, class: &str, input: &str) -> Vec<String> {
    let Some(spec) = body
        .get(class)
        .and_then(|n| n.get("input"))
        .and_then(|i| i.get("required"))
        .and_then(|r| r.get(input))
        .and_then(Value::as_array)
    else {
        return Vec::new();
    };
    let list = match spec.first() {
        Some(Value::Array(names)) => names.clone(),
        Some(Value::String(s)) if s == "COMBO" => spec
            .get(1)
            .and_then(|o| o.get("options"))
            .and_then(Value::as_array)
            .cloned()
            .unwrap_or_default(),
        _ => Vec::new(),
    };
    let mut names: Vec<String> = list
        .into_iter()
        .filter_map(|v| v.as_str().map(str::to_string))
        .collect();
    names.sort_by_key(|n| n.to_lowercase());
    names
}

/// ノードの入力1つ分（`/object_info` から読んだもの）。
#[derive(Debug, Clone, PartialEq, serde::Serialize, serde::Deserialize)]
pub struct NodeInput {
    pub name: String,
    pub required: bool,
    /// 既定値（数値・文字・真偽の既定値、選択肢なら先頭）。ノードどうしをつなぐ入力（IMAGE など）は None
    pub default: Option<Value>,
}

/// `/object_info/{class}` の応答から、ノードの入力の一覧を読む（required → optional の順）。
pub fn parse_node_inputs(body: &Value, class: &str) -> Vec<NodeInput> {
    let mut out = Vec::new();
    let Some(input) = body.get(class).and_then(|n| n.get("input")) else {
        return out;
    };
    for (section, required) in [("required", true), ("optional", false)] {
        let Some(map) = input.get(section).and_then(Value::as_object) else {
            continue;
        };
        for (name, spec) in map {
            let spec = spec.as_array();
            let kind = spec.and_then(|s| s.first());
            let opts = spec.and_then(|s| s.get(1));
            let default = match kind {
                // 古い形式の選択肢: [["a", "b"], {...}]
                Some(Value::Array(list)) => list.first().cloned(),
                Some(Value::String(t)) if t == "COMBO" => {
                    opts.and_then(|o| o.get("default").cloned()).or_else(|| {
                        opts.and_then(|o| o.get("options"))
                            .and_then(Value::as_array)
                            .and_then(|l| l.first().cloned())
                    })
                }
                Some(Value::String(t))
                    if matches!(t.as_str(), "INT" | "FLOAT" | "STRING" | "BOOLEAN") =>
                {
                    opts.and_then(|o| o.get("default").cloned())
                        .or(match t.as_str() {
                            "STRING" => Some(Value::String(String::new())),
                            "BOOLEAN" => Some(Value::Bool(false)),
                            _ => Some(Value::from(0)),
                        })
                }
                _ => None,
            };
            out.push(NodeInput {
                name: name.clone(),
                required,
                default,
            });
        }
    }
    out
}

/// 履歴から、タガーノードが出したタグの一覧を取り出す。タガーの出力がなければ None。
pub fn parse_tagger_tags(prompt_id: &str, body: &Value, node_id: &str) -> Option<Vec<String>> {
    let list = body
        .get(prompt_id)?
        .get("outputs")?
        .get(node_id)?
        .get("tags")?
        .as_array()?;
    let mut tags: Vec<String> = Vec::new();
    for text in list.iter().filter_map(Value::as_str) {
        for t in text.split(',').map(str::trim).filter(|t| !t.is_empty()) {
            if !tags.iter().any(|x| x == t) {
                tags.push(t.to_string());
            }
        }
    }
    Some(tags)
}

/// 生成の結果（画像とタガーの出力）。
/// `/upload/image` の応答から、LoadImage に渡す名前（`subfolder/name`）を作る。
pub fn parse_upload(body: &Value) -> Result<String, ComfyError> {
    let name = body
        .get("name")
        .and_then(Value::as_str)
        .ok_or_else(|| ComfyError::BadResponse("アップロードの応答に name がありません".into()))?;
    match body.get("subfolder").and_then(Value::as_str) {
        Some(sub) if !sub.is_empty() => Ok(format!("{sub}/{name}")),
        _ => Ok(name.to_string()),
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct JobResult {
    pub prompt_id: String,
    pub images: Vec<ImageRef>,
    pub tags: Option<Vec<String>>,
}

/// 生成を待つときの決まり。
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct WaitPolicy {
    /// 問い合わせに返事がない（時間切れ）状態を、ここまで待つ
    pub busy_grace: Duration,
    /// つながらない（落ちた・起動し直している）状態を、ここまで待つ
    pub down_grace: Duration,
    /// 順番待ち・実行中か（`/queue`）を確かめる間隔
    pub queue_check_every: Duration,
}

impl Default for WaitPolicy {
    fn default() -> Self {
        Self {
            busy_grace: Duration::from_secs(5 * 60),
            down_grace: Duration::from_secs(20),
            queue_check_every: Duration::from_secs(10),
        }
    }
}

/// 投入した生成が、ComfyUI の順番待ちのどこにあるか。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum QueuePlace {
    Running,
    Pending,
}

/// `/queue` の応答から、生成が実行中か順番待ちかを読む（どちらにもなければ None）。
/// 項目は `[番号, prompt_id, prompt, extra_data, outputs_to_execute]` の配列。
pub fn parse_queue_place(prompt_id: &str, body: &Value) -> Option<QueuePlace> {
    let has = |key: &str| {
        body.get(key)
            .and_then(Value::as_array)
            .is_some_and(|items| items.iter().any(|it| it.get(1).and_then(Value::as_str) == Some(prompt_id)))
    };
    if has("queue_running") {
        Some(QueuePlace::Running)
    } else if has("queue_pending") {
        Some(QueuePlace::Pending)
    } else {
        None
    }
}

/// 送れなかったときの誤り: 時間切れなら「返事がない」、ほかは「つながらない」。
fn send_error(e: reqwest::Error) -> ComfyError {
    if e.is_timeout() {
        ComfyError::Slow(e.to_string())
    } else {
        ComfyError::Unreachable(e.to_string())
    }
}

#[derive(Debug, Clone)]
pub struct ComfyClient {
    base: String,
    client_id: String,
    http: reqwest::Client,
    wait: WaitPolicy,
}

/// 1 回の問い合わせを待つ長さ
const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);

fn http_client(timeout: Duration) -> reqwest::Client {
    reqwest::Client::builder()
        .no_proxy() // ローカルの ComfyUI へはプロキシを通さない
        .timeout(timeout)
        .build()
        .expect("HTTP クライアントの初期化")
}

/// 既定の待ち時間の HTTP クライアント。`ComfyClient::new` のたびに作ると、接続の使い回しが効かず、
/// 作るたびに TLS の設定などを用意し直すので、プロセスで 1 つを使い回す（clone は中身を分け合うだけ）
///
/// 試験では、試験ごとに別の tokio の実行環境で動かすので（使い回した接続が前の環境に結び付いて失敗する）、毎回作る
#[cfg(test)]
fn shared_client() -> reqwest::Client {
    http_client(REQUEST_TIMEOUT)
}

#[cfg(not(test))]
fn shared_client() -> reqwest::Client {
    static CLIENT: std::sync::OnceLock<reqwest::Client> = std::sync::OnceLock::new();
    CLIENT.get_or_init(|| http_client(REQUEST_TIMEOUT)).clone()
}

impl ComfyClient {
    /// `base` は `http://127.0.0.1:8188` のような接続先。
    pub fn new(base: impl Into<String>, client_id: impl Into<String>) -> Self {
        let base = base.into().trim_end_matches('/').to_string();
        Self {
            base,
            client_id: client_id.into(),
            http: shared_client(),
            wait: WaitPolicy::default(),
        }
    }

    /// 1 回の問い合わせを待つ長さを変える（試験用）。
    pub fn with_request_timeout(mut self, timeout: Duration) -> Self {
        self.http = http_client(timeout);
        self
    }

    /// 生成を待つときの決まりを変える（試験用）。
    pub fn with_wait_policy(mut self, wait: WaitPolicy) -> Self {
        self.wait = wait;
        self
    }

    fn url(&self, path: &str) -> String {
        format!("{}{}", self.base, path)
    }

    /// 接続先（`http://127.0.0.1:8188` など。末尾の / はない）
    pub fn base(&self) -> &str {
        &self.base
    }

    /// 読み込んだモデルを降ろしてもらう（`/free`）。ComfyUI は手が空いていればすぐに降ろす。
    /// 実行結果のキャッシュ（読み込んだチェックポイントなど）は消さないので、次の 1 枚でファイルから読み直すことはない
    pub async fn free_models(&self) -> Result<(), ComfyError> {
        let res = self
            .http
            .post(self.url("/free"))
            .json(&json!({ "unload_models": true }))
            .send()
            .await
            .map_err(|e| ComfyError::Unreachable(e.to_string()))?;
        if res.status().is_success() {
            Ok(())
        } else {
            Err(ComfyError::BadResponse(res.status().to_string()))
        }
    }

    /// ComfyUI にないノード（`/object_info/<名前>` が空のもの）。拡張ノードが入っているかを確かめる。
    pub async fn missing_nodes(&self, classes: &[&str]) -> Result<Vec<String>, ComfyError> {
        let mut out = Vec::new();
        for class in classes {
            let body = self.get_json(&format!("/object_info/{class}")).await?;
            if body.get(*class).is_none() {
                out.push(class.to_string());
            }
        }
        Ok(out)
    }

    async fn get_json(&self, path: &str) -> Result<Value, ComfyError> {
        let res = self.http.get(self.url(path)).send().await.map_err(send_error)?;
        res.json().await.map_err(|e| {
            if e.is_timeout() {
                ComfyError::Slow(e.to_string())
            } else {
                ComfyError::BadResponse(e.to_string())
            }
        })
    }

    pub async fn system_stats(&self) -> Result<SystemStats, ComfyError> {
        parse_system_stats(&self.get_json("/system_stats").await?)
    }

    /// ComfyUI に置かれているチェックポイントの一覧。
    pub async fn list_checkpoints(&self) -> Result<Vec<String>, ComfyError> {
        Ok(parse_checkpoint_list(
            &self.get_json("/object_info/CheckpointLoaderSimple").await?,
        ))
    }

    /// ComfyUI に置かれている LoRA の一覧（loras フォルダからの相対パス）。
    pub async fn list_loras(&self) -> Result<Vec<String>, ComfyError> {
        Ok(parse_combo_options(
            &self.get_json("/object_info/LoraLoader").await?,
            "LoraLoader",
            "lora_name",
        ))
    }

    /// WD14 Tagger ノードで使えるモデルの一覧。ノードが入っていなければ空。
    pub async fn tagger_models(&self) -> Result<Vec<String>, ComfyError> {
        Ok(self.tagger_spec().await?.0)
    }

    /// タガーノードのモデルの一覧と、入力の一覧（版によって入力の名前や数が違うため）。
    pub async fn tagger_spec(&self) -> Result<(Vec<String>, Vec<NodeInput>), ComfyError> {
        let class = crate::workflow::TAGGER_CLASS;
        let body = self
            .get_json(&format!("/object_info/{}", class.replace('|', "%7C")))
            .await?;
        Ok((
            parse_combo_options(&body, class, "model"),
            parse_node_inputs(&body, class),
        ))
    }

    /// KSampler で選べるサンプラーとスケジューラー。
    pub async fn sampler_options(&self) -> Result<(Vec<String>, Vec<String>), ComfyError> {
        let body = self.get_json("/object_info/KSampler").await?;
        Ok((
            parse_combo_options(&body, "KSampler", "sampler_name"),
            parse_combo_options(&body, "KSampler", "scheduler"),
        ))
    }

    /// ComfyUI に置かれているテキストエンコーダー（CLIPLoader で読めるもの。models\text_encoders・clip）と、CLIPLoader の type の選択肢。
    pub async fn text_encoder_options(&self) -> Result<(Vec<String>, Vec<String>), ComfyError> {
        let body = self.get_json("/object_info/CLIPLoader").await?;
        Ok((
            parse_combo_options(&body, "CLIPLoader", "clip_name"),
            parse_combo_options(&body, "CLIPLoader", "type"),
        ))
    }

    /// ComfyUI に置かれている VAE（VAELoader で読めるファイル。taesd などの組み込みの名前は除く）。
    pub async fn list_vaes(&self) -> Result<Vec<String>, ComfyError> {
        let mut list = parse_combo_options(&self.get_json("/object_info/VAELoader").await?, "VAELoader", "vae_name");
        list.retain(|n| n.contains('.'));
        Ok(list)
    }

    /// ComfyUI に置かれているアップスケールモデルの一覧。
    pub async fn list_upscale_models(&self) -> Result<Vec<String>, ComfyError> {
        Ok(parse_combo_options(
            &self.get_json("/object_info/UpscaleModelLoader").await?,
            "UpscaleModelLoader",
            "model_name",
        ))
    }

    /// 画像を ComfyUI の input フォルダ（`subfolder` の下）に上げ、LoadImage に渡す名前を返す。
    pub async fn upload_image(
        &self,
        bytes: Vec<u8>,
        filename: &str,
        subfolder: &str,
    ) -> Result<String, ComfyError> {
        self.upload_file(bytes, filename, subfolder, "image/png").await
    }

    /// ファイル（動画も）を ComfyUI の input フォルダに上げ、LoadImage・LoadVideo に渡す名前を返す。
    pub async fn upload_file(
        &self,
        bytes: Vec<u8>,
        filename: &str,
        subfolder: &str,
        mime: &str,
    ) -> Result<String, ComfyError> {
        let part = reqwest::multipart::Part::bytes(bytes)
            .file_name(filename.to_string())
            .mime_str(mime)
            .map_err(|e| ComfyError::BadResponse(e.to_string()))?;
        let form = reqwest::multipart::Form::new()
            .part("image", part)
            .text("subfolder", subfolder.to_string())
            .text("type", "input")
            .text("overwrite", "true");
        let res = self
            .http
            .post(self.url("/upload/image"))
            .multipart(form)
            .send()
            .await
            .map_err(|e| ComfyError::Unreachable(e.to_string()))?;
        if !res.status().is_success() {
            return Err(ComfyError::Rejected(format!(
                "画像のアップロードが拒否されました（{}）",
                res.status()
            )));
        }
        let body: Value = res
            .json()
            .await
            .map_err(|e| ComfyError::BadResponse(e.to_string()))?;
        parse_upload(&body)
    }

    /// 投入して完了まで待ち、画像とタガーの出力をまとめて返す。
    pub async fn run_to_completion(
        &self,
        prompt: &Value,
        poll: Duration,
        timeout: Duration,
    ) -> Result<JobResult, ComfyError> {
        self.run_to_completion_with(prompt, poll, timeout, |_| {})
            .await
    }

    /// [`run_to_completion`](Self::run_to_completion) と同じ。投入できたら `on_queued(prompt_id)` を呼ぶ
    /// （進み具合を受け取る側に、どの生成を見ればよいかを知らせる）。
    pub async fn run_to_completion_with(
        &self,
        prompt: &Value,
        poll: Duration,
        timeout: Duration,
        on_queued: impl FnOnce(&str),
    ) -> Result<JobResult, ComfyError> {
        let prompt_id = self.queue_prompt(prompt).await?;
        on_queued(&prompt_id);
        let images = self.wait_for_images(&prompt_id, poll, timeout).await?;
        let tags = if prompt.get(crate::workflow::TAGGER_NODE_ID).is_some() {
            let body = self.get_json(&format!("/history/{prompt_id}")).await?;
            parse_tagger_tags(&prompt_id, &body, crate::workflow::TAGGER_NODE_ID)
        } else {
            None
        };
        Ok(JobResult {
            prompt_id,
            images,
            tags,
        })
    }

    /// 投入して完了まで待ち、ノードごとの出力（一時の置き場のものも）を返す。保存ノードの出力が 1 つもなければ失敗。
    pub async fn run_collect(
        &self,
        prompt: &Value,
        poll: Duration,
        timeout: Duration,
        on_queued: impl FnOnce(&str),
    ) -> Result<(String, Vec<NodeOutput>), ComfyError> {
        let prompt_id = self.queue_prompt(prompt).await?;
        on_queued(&prompt_id);
        self.wait_for_images(&prompt_id, poll, timeout).await?;
        let body = self.get_json(&format!("/history/{prompt_id}")).await?;
        Ok((prompt_id.clone(), parse_outputs(&prompt_id, &body)))
    }

    /// ワークフローを投入し、prompt_id を返す。
    pub async fn queue_prompt(&self, prompt: &Value) -> Result<String, ComfyError> {
        let res = self
            .http
            .post(self.url("/prompt"))
            .json(&json!({ "prompt": prompt, "client_id": self.client_id }))
            .send()
            .await
            .map_err(send_error)?;
        let ok = res.status().is_success();
        let body: Value = res
            .json()
            .await
            .map_err(|e| ComfyError::BadResponse(e.to_string()))?;
        if !ok {
            return Err(rejection(&body));
        }
        body.get("prompt_id")
            .and_then(Value::as_str)
            .map(str::to_string)
            .ok_or_else(|| ComfyError::BadResponse("prompt_id がありません".into()))
    }

    pub async fn job_state(&self, prompt_id: &str) -> Result<JobState, ComfyError> {
        let body = self.get_json(&format!("/history/{prompt_id}")).await?;
        Ok(parse_history(prompt_id, &body))
    }

    /// 生成が実行中か・順番待ちか（どちらにもなければ None）。
    pub async fn queue_place(&self, prompt_id: &str) -> Result<Option<QueuePlace>, ComfyError> {
        Ok(parse_queue_place(prompt_id, &self.get_json("/queue").await?))
    }

    /// 投入した生成を取り消す（順番待ちなら外し、実行中なら中断する）。待つのをやめたときに、
    /// 見放した生成が ComfyUI の中で走り続けて次の生成を待たせないようにする。うまくいかなくても気にしない。
    pub async fn cancel_prompt(&self, prompt_id: &str) {
        match self.queue_place(prompt_id).await {
            Ok(Some(QueuePlace::Pending)) => {
                let _ = self
                    .http
                    .post(self.url("/queue"))
                    .json(&json!({ "delete": [prompt_id] }))
                    .send()
                    .await;
            }
            Ok(Some(QueuePlace::Running)) => {
                let _ = self.interrupt().await;
            }
            _ => {}
        }
    }

    /// 生成が終わるまで待ち、出力画像の一覧を返す。
    ///
    /// - `timeout` は ComfyUI が実行していた時間で数える（順番待ちの間は数えない）。過ぎたら生成を取り消す
    /// - 問い合わせに返事がない（重い処理の最中）ときは [`WaitPolicy::busy_grace`] まで、
    ///   つながらない（落ちた）ときは [`WaitPolicy::down_grace`] まで待つ
    /// - 順番待ちにも履歴にもなくなったら [`ComfyError::Lost`]
    pub async fn wait_for_images(
        &self,
        prompt_id: &str,
        poll: Duration,
        timeout: Duration,
    ) -> Result<Vec<ImageRef>, ComfyError> {
        let policy = self.wait;
        let mut last = Instant::now();
        // 実行していた時間（`/queue` で分かるまでは、実行中として数える）
        let mut running_for = Duration::ZERO;
        let mut place = QueuePlace::Running;
        let mut next_check = last + policy.queue_check_every;
        // 返事がない・つながらない状態が始まった時刻
        let mut silent_since: Option<Instant> = None;
        let mut down_since: Option<Instant> = None;
        // 順番待ちにも履歴にもなかった回数（終わった直後のすれ違いがあるので、2 回続いたら消えたとみなす）
        let mut missing = 0u8;
        loop {
            match self.job_state(prompt_id).await {
                Ok(JobState::Success(images)) if images.is_empty() => return Err(ComfyError::NoImage),
                Ok(JobState::Success(images)) => return Ok(images),
                Ok(JobState::Failed(msg)) => return Err(ComfyError::ExecutionFailed(msg)),
                Ok(JobState::Running) => {
                    silent_since = None;
                    down_since = None;
                }
                Err(ComfyError::Slow(_)) => {
                    down_since = None;
                    if silent_since.get_or_insert_with(Instant::now).elapsed() >= policy.busy_grace {
                        return Err(ComfyError::NotResponding(policy.busy_grace.as_secs().div_ceil(60).max(1)));
                    }
                }
                Err(ComfyError::Unreachable(e)) => {
                    silent_since = None;
                    if down_since.get_or_insert_with(Instant::now).elapsed() >= policy.down_grace {
                        return Err(ComfyError::Unreachable(e));
                    }
                }
                Err(e) => return Err(e),
            }
            let now = Instant::now();
            if place == QueuePlace::Running {
                running_for += now - last;
            }
            last = now;
            // 答えている間だけ、順番待ちのどこにあるかを確かめる
            if now >= next_check && silent_since.is_none() && down_since.is_none() {
                next_check = now + policy.queue_check_every;
                match self.queue_place(prompt_id).await {
                    Ok(Some(p)) => {
                        place = p;
                        missing = 0;
                    }
                    Ok(None) => {
                        missing += 1;
                        if missing >= 2 {
                            return Err(ComfyError::Lost);
                        }
                    }
                    // 古い ComfyUI など、確かめられなければ今までどおり
                    Err(_) => {}
                }
            }
            if running_for >= timeout {
                self.cancel_prompt(prompt_id).await;
                return Err(ComfyError::Timeout(timeout.as_secs()));
            }
            tokio::time::sleep(poll).await;
        }
    }

    /// 画像のバイト列を取得する。返事がない・つながらないときは、少し待って 3 回まで試す。
    pub async fn fetch_image(&self, img: &ImageRef) -> Result<Vec<u8>, ComfyError> {
        let mut tries = 0;
        loop {
            tries += 1;
            match self.fetch_image_once(img).await {
                Err(ComfyError::Slow(_) | ComfyError::Unreachable(_)) if tries < 3 => {
                    tokio::time::sleep(Duration::from_secs(2)).await;
                }
                other => return other,
            }
        }
    }

    async fn fetch_image_once(&self, img: &ImageRef) -> Result<Vec<u8>, ComfyError> {
        let res = self
            .http
            .get(self.url("/view"))
            .query(&[
                ("filename", &img.filename),
                ("subfolder", &img.subfolder),
                ("type", &img.kind),
            ])
            .send()
            .await
            .map_err(send_error)?;
        if !res.status().is_success() {
            return Err(ComfyError::BadResponse(format!(
                "/view が {} を返しました",
                res.status()
            )));
        }
        Ok(res
            .bytes()
            .await
            .map_err(|e| ComfyError::BadResponse(e.to_string()))?
            .to_vec())
    }

    /// 実行中の生成を中断する（緊急停止用）。
    pub async fn interrupt(&self) -> Result<(), ComfyError> {
        self.http
            .post(self.url("/interrupt"))
            .send()
            .await
            .map_err(|e| ComfyError::Unreachable(e.to_string()))?;
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// OFF にした LoRA を使った投入を ComfyUI が拒んだときの返事（2026-11-19 に夜なべで起きた形）
    fn missing_lora_body() -> Value {
        json!({
            "error": {"type": "prompt_outputs_failed_validation", "message": "Prompt outputs failed validation", "details": "", "extra_info": {}},
            "node_errors": {"kiln_lora_1": {
                "errors": [{
                    "type": "value_not_in_list",
                    "message": "Value not in list",
                    "details": "lora_name: 'Anima\\LidaZA_AnimaBaseV10_byKonan.safetensors' not in (list of length 79)",
                    "extra_info": {"input_name": "lora_name", "input_config": null, "received_value": "Anima\\LidaZA_AnimaBaseV10_byKonan.safetensors"}
                }],
                "dependent_outputs": ["9"],
                "class_type": "LoraLoader"
            }}
        })
    }

    #[test]
    fn missing_lora_is_reported_by_name() {
        match rejection(&missing_lora_body()) {
            ComfyError::MissingModel { input, name } => {
                assert_eq!(input, "lora_name");
                assert_eq!(name, "Anima\\LidaZA_AnimaBaseV10_byKonan.safetensors");
            }
            other => panic!("MissingModel のはず: {other:?}"),
        }
        let text = rejection(&missing_lora_body()).to_string();
        assert!(text.contains("LoRA「LidaZA_AnimaBaseV10_byKonan.safetensors」がありません"), "{text}");
        assert!(text.contains("OFF"), "{text}");
    }

    #[test]
    fn other_rejections_keep_the_node_details() {
        // サンプラーの名前の間違いは、モデルのファイルではないので MissingModel にしない
        let body = json!({
            "error": {"message": "Prompt outputs failed validation"},
            "node_errors": {"3": {"class_type": "KSampler", "errors": [{
                "type": "value_not_in_list", "message": "Value not in list",
                "details": "sampler_name: 'nope' not in [...]",
                "extra_info": {"input_name": "sampler_name", "received_value": "nope"}
            }]}}
        });
        match rejection(&body) {
            ComfyError::Rejected(m) => assert_eq!(m, "Prompt outputs failed validation（KSampler: Value not in list: sampler_name: 'nope' not in [...]）"),
            other => panic!("Rejected のはず: {other:?}"),
        }
        // node_errors がなければ、ComfyUI の文のまま
        match rejection(&json!({"error": {"message": "Value not in list: ckpt_name"}})) {
            ComfyError::Rejected(m) => assert_eq!(m, "Value not in list: ckpt_name"),
            other => panic!("Rejected のはず: {other:?}"),
        }
    }

    #[test]
    fn reads_video_and_temp_outputs_per_node() {
        let body = json!({"p": {"outputs": {
            "kiln_preview_0": {"images": [{"filename": "t.png", "subfolder": "", "type": "temp"}]},
            "kiln_save": {"images": [{"filename": "clip_00001_.mp4", "subfolder": "kiln-rokuro", "type": "output"}], "animated": [true]}
        }}});
        let mut out = parse_outputs("p", &body);
        out.sort_by(|a, b| a.node.cmp(&b.node));
        assert_eq!(out.len(), 2);
        assert_eq!(out[0].node, "kiln_preview_0");
        assert_eq!(out[0].file.kind, "temp");
        assert_eq!(out[1].file.filename, "clip_00001_.mp4");
        assert!(parse_outputs("other", &body).is_empty());
    }

    #[test]
    fn history_not_yet_listed_is_running() {
        assert_eq!(parse_history("abc", &json!({})), JobState::Running);
    }

    #[test]
    fn finds_the_prompt_in_the_queue() {
        let body = json!({
            "queue_running": [[3, "run-1", {}, {}, []]],
            "queue_pending": [[4, "wait-1", {}, {}, []], [5, "wait-2", {}, {}, []]]
        });
        assert_eq!(parse_queue_place("run-1", &body), Some(QueuePlace::Running));
        assert_eq!(parse_queue_place("wait-2", &body), Some(QueuePlace::Pending));
        assert_eq!(parse_queue_place("gone", &body), None);
        assert_eq!(parse_queue_place("run-1", &json!({})), None);
    }

    #[test]
    fn history_success_collects_output_images() {
        let body = json!({
            "abc": {
                "status": {"status_str": "success", "completed": true, "messages": []},
                "outputs": {
                    "12": {"images": [{"filename": "preview.png", "subfolder": "", "type": "temp"}]},
                    "9": {"images": [{"filename": "kiln_00001_.png", "subfolder": "", "type": "output"}]}
                }
            }
        });
        let JobState::Success(images) = parse_history("abc", &body) else {
            panic!()
        };
        assert_eq!(images.len(), 1, "プレビュー（temp）は含めない");
        assert_eq!(images[0].filename, "kiln_00001_.png");
    }

    #[test]
    fn history_error_reports_exception_message() {
        let body = json!({
            "abc": {
                "status": {
                    "status_str": "error",
                    "completed": false,
                    "messages": [
                        ["execution_start", {"prompt_id": "abc"}],
                        ["execution_error", {"exception_message": "CUDA out of memory"}]
                    ]
                },
                "outputs": {}
            }
        });
        assert!(explain_failure("CUDA out of memory").is_some_and(|h| !h.fatal));
        assert_eq!(
            parse_history("abc", &body),
            JobState::Failed("CUDA out of memory".into())
        );
    }

    #[test]
    fn explains_failures_that_repeat_every_time() {
        // 拡散モデルだけのモデルを CheckpointLoaderSimple で読んだとき（ComfyUI の CLIPTextEncode の文）
        let clip = "ERROR: clip input is invalid: None\n\nIf the clip is from a checkpoint loader node your checkpoint does not contain a valid clip or text encoder model.";
        let h = explain_failure(clip).expect("分かる失敗");
        assert!(h.fatal && h.text.contains("テキストエンコーダー"));
        assert!(explain_failure("ERROR: VAE is invalid: None\n\nIf the VAE is from a checkpoint loader node your checkpoint does not contain a valid VAE.").is_some_and(|h| h.fatal));
        assert!(explain_failure("mat1 and mat2 shapes cannot be multiplied (77x2560 and 1024x2048)").is_some_and(|h| h.fatal));
        // GPU のメモリ不足は、焼き直せば通ることがあるので止めない
        assert!(explain_failure("Allocation on device").is_some_and(|h| !h.fatal));
        assert_eq!(explain_failure("something new"), None);
    }

    #[test]
    fn system_stats_reads_devices() {
        let body = json!({
            "system": {"comfyui_version": "0.3.60"},
            "devices": [{"name": "cuda:0 NVIDIA GeForce RTX", "vram_total": 17171480576u64, "vram_free": 9000000000u64}]
        });
        let s = parse_system_stats(&body).unwrap();
        assert_eq!(s.comfyui_version.as_deref(), Some("0.3.60"));
        assert_eq!(s.devices[0].vram_total, 17171480576);
        assert_eq!(s.devices[0].torch_vram_total, 0);
        assert!(parse_system_stats(&json!({})).is_err());
    }

    #[test]
    fn checkpoint_list_supports_both_formats() {
        let old = json!({"CheckpointLoaderSimple": {"input": {"required": {"ckpt_name": [["b.safetensors", "A.safetensors"]]}}}});
        assert_eq!(
            parse_checkpoint_list(&old),
            vec!["A.safetensors", "b.safetensors"]
        );
        let new = json!({"CheckpointLoaderSimple": {"input": {"required": {"ckpt_name": ["COMBO", {"options": ["x.safetensors"]}]}}}});
        assert_eq!(parse_checkpoint_list(&new), vec!["x.safetensors"]);
        assert!(parse_checkpoint_list(&json!({})).is_empty());
    }

    #[test]
    fn tagger_tags_are_split_and_deduplicated() {
        let body = json!({"p": {"outputs": {"kiln_tagger": {"tags": ["1girl, umbrella, rain", "rain, night"]}}}});
        assert_eq!(
            parse_tagger_tags("p", &body, "kiln_tagger").unwrap(),
            vec!["1girl", "umbrella", "rain", "night"]
        );
        assert_eq!(
            parse_tagger_tags("p", &json!({"p": {"outputs": {}}}), "kiln_tagger"),
            None
        );
        let tagger = json!({"WD14Tagger|pysssss": {"input": {"required": {"model": [["wd-v1-4-moat-tagger-v2", "wd-eva02-large-tagger-v3"]]}}}});
        assert_eq!(
            parse_combo_options(&tagger, "WD14Tagger|pysssss", "model").len(),
            2
        );
    }

    #[test]
    fn client_trims_trailing_slash() {
        let c = ComfyClient::new("http://127.0.0.1:8188/", "kiln");
        assert_eq!(c.url("/prompt"), "http://127.0.0.1:8188/prompt");
    }
}
