//! ComfyUI サーバーとの通信。
//!
//! 使うエンドポイント: `POST /prompt`、`GET /history/{id}`、`GET /view`、
//! `GET /system_stats`、`POST /interrupt`。
//! 待ち受けは 127.0.0.1 を前提とし、認証は扱わない。

use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum ComfyError {
    #[error("ComfyUI に接続できません（{0}）。起動しているか、接続先を確認してください")]
    Unreachable(String),
    #[error("ComfyUI が投入を受け付けませんでした: {0}")]
    Rejected(String),
    #[error("ComfyUI の応答を読めませんでした: {0}")]
    BadResponse(String),
    #[error("生成が失敗しました: {0}")]
    ExecutionFailed(String),
    #[error("{0} 秒待っても生成が終わりませんでした")]
    Timeout(u64),
    #[error("生成結果に画像がありません")]
    NoImage,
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

#[derive(Debug, Clone)]
pub struct ComfyClient {
    base: String,
    client_id: String,
    http: reqwest::Client,
}

impl ComfyClient {
    /// `base` は `http://127.0.0.1:8188` のような接続先。
    pub fn new(base: impl Into<String>, client_id: impl Into<String>) -> Self {
        let base = base.into().trim_end_matches('/').to_string();
        let http = reqwest::Client::builder()
            .no_proxy() // ローカルの ComfyUI へはプロキシを通さない
            .timeout(Duration::from_secs(30))
            .build()
            .expect("HTTP クライアントの初期化");
        Self {
            base,
            client_id: client_id.into(),
            http,
        }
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

    async fn get_json(&self, path: &str) -> Result<Value, ComfyError> {
        let res = self
            .http
            .get(self.url(path))
            .send()
            .await
            .map_err(|e| ComfyError::Unreachable(e.to_string()))?;
        res.json()
            .await
            .map_err(|e| ComfyError::BadResponse(e.to_string()))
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
        let part = reqwest::multipart::Part::bytes(bytes)
            .file_name(filename.to_string())
            .mime_str("image/png")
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
        let prompt_id = self.queue_prompt(prompt).await?;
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

    /// ワークフローを投入し、prompt_id を返す。
    pub async fn queue_prompt(&self, prompt: &Value) -> Result<String, ComfyError> {
        let res = self
            .http
            .post(self.url("/prompt"))
            .json(&json!({ "prompt": prompt, "client_id": self.client_id }))
            .send()
            .await
            .map_err(|e| ComfyError::Unreachable(e.to_string()))?;
        let ok = res.status().is_success();
        let body: Value = res
            .json()
            .await
            .map_err(|e| ComfyError::BadResponse(e.to_string()))?;
        if !ok {
            let msg = body
                .get("error")
                .and_then(|e| e.get("message"))
                .and_then(Value::as_str)
                .map(str::to_string)
                .unwrap_or_else(|| body.to_string());
            return Err(ComfyError::Rejected(msg));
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

    /// 生成が終わるまで待ち、出力画像の一覧を返す。
    pub async fn wait_for_images(
        &self,
        prompt_id: &str,
        poll: Duration,
        timeout: Duration,
    ) -> Result<Vec<ImageRef>, ComfyError> {
        let started = Instant::now();
        loop {
            match self.job_state(prompt_id).await? {
                JobState::Success(images) if images.is_empty() => return Err(ComfyError::NoImage),
                JobState::Success(images) => return Ok(images),
                JobState::Failed(msg) => return Err(ComfyError::ExecutionFailed(msg)),
                JobState::Running => {}
            }
            if started.elapsed() >= timeout {
                return Err(ComfyError::Timeout(timeout.as_secs()));
            }
            tokio::time::sleep(poll).await;
        }
    }

    /// 画像のバイト列を取得する。
    pub async fn fetch_image(&self, img: &ImageRef) -> Result<Vec<u8>, ComfyError> {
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
            .map_err(|e| ComfyError::Unreachable(e.to_string()))?;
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

    #[test]
    fn history_not_yet_listed_is_running() {
        assert_eq!(parse_history("abc", &json!({})), JobState::Running);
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
        assert_eq!(
            parse_history("abc", &body),
            JobState::Failed("CUDA out of memory".into())
        );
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
