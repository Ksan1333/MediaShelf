//! ComfyUI の「API 形式」ワークフロー（ノードID → ノード定義）を扱う。
//!
//! 主要ノードを自動で検出して「スロット」に対応付け、生成パラメータを差し込む。

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use thiserror::Error;

/// 同梱の標準 txt2img ワークフロー。
const DEFAULT_TXT2IMG: &str = include_str!("../assets/txt2img_api.json");

#[derive(Debug, Error, PartialEq)]
pub enum WorkflowError {
    #[error("JSON として読めません: {0}")]
    InvalidJson(String),
    #[error("API 形式のワークフローではありません（ノードの一覧が見つかりません）")]
    NotApiFormat,
    #[error("サンプラー（KSampler）のノードが見つかりません")]
    NoSampler,
    #[error("{0} につながるテキスト入力（CLIPTextEncode）が見つかりません")]
    NoTextEncoder(&'static str),
}

/// 自動検出した主要ノードのID。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct SlotMap {
    pub sampler: Option<String>,
    pub positive: Option<String>,
    pub negative: Option<String>,
    pub latent: Option<String>,
    pub checkpoint: Option<String>,
    pub save: Option<String>,
}

/// 1回の生成に使うパラメータ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct GenParams {
    pub positive: String,
    pub negative: String,
    pub seed: u64,
    pub steps: u32,
    pub cfg: f32,
    pub sampler_name: String,
    pub scheduler: String,
    pub width: u32,
    pub height: u32,
    /// None のときはワークフローに書かれたモデルをそのまま使う。
    pub checkpoint: Option<String>,
    pub filename_prefix: String,
}

impl Default for GenParams {
    fn default() -> Self {
        Self {
            positive: String::new(),
            negative: String::new(),
            seed: 0,
            steps: 28,
            cfg: 5.5,
            sampler_name: "euler_ancestral".into(),
            scheduler: "normal".into(),
            width: 832,
            height: 1216,
            checkpoint: None,
            filename_prefix: "kiln".into(),
        }
    }
}

/// タグ判定に使う ComfyUI のノード（ComfyUI-WD14-Tagger）。
pub const TAGGER_CLASS: &str = "WD14Tagger|pysssss";
/// Kiln が差し込むタガーノードのID（既存のIDと重ならない名前にする）。
pub const TAGGER_NODE_ID: &str = "kiln_tagger";

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TaggerOptions {
    pub model: String,
    pub threshold: f32,
    pub character_threshold: f32,
}

#[derive(Debug, Clone)]
pub struct Workflow {
    graph: Map<String, Value>,
    slots: SlotMap,
}

const SAMPLERS: [&str; 2] = ["KSampler", "KSamplerAdvanced"];

fn class_of(node: &Value) -> Option<&str> {
    node.get("class_type")?.as_str()
}

/// `["6", 0]` のような接続から接続元ノードIDを取り出す。
fn link_source(v: &Value) -> Option<String> {
    let arr = v.as_array()?;
    match arr.first()? {
        Value::String(s) => Some(s.clone()),
        Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

impl Workflow {
    /// ComfyUI の「API形式で保存」した JSON を読み込む。
    pub fn from_api_json(text: &str) -> Result<Self, WorkflowError> {
        let value: Value =
            serde_json::from_str(text).map_err(|e| WorkflowError::InvalidJson(e.to_string()))?;
        let graph = value.as_object().cloned().ok_or(WorkflowError::NotApiFormat)?;
        if graph.is_empty() || !graph.values().all(|n| class_of(n).is_some()) {
            return Err(WorkflowError::NotApiFormat);
        }
        let slots = detect_slots(&graph)?;
        Ok(Self { graph, slots })
    }

    /// 同梱の標準 txt2img ワークフロー。
    pub fn default_txt2img() -> Self {
        Self::from_api_json(DEFAULT_TXT2IMG).expect("同梱ワークフローは常に正しい")
    }

    pub fn slots(&self) -> &SlotMap {
        &self.slots
    }

    /// パラメータを差し込んだ、投入用のグラフを返す（元のワークフローは変更しない）。
    pub fn apply(&self, p: &GenParams) -> Value {
        let mut g = self.graph.clone();
        let mut set = |id: &Option<String>, key: &str, val: Value| {
            if let Some(inputs) = id
                .as_ref()
                .and_then(|id| g.get_mut(id))
                .and_then(|n| n.get_mut("inputs"))
                .and_then(|i| i.as_object_mut())
            {
                inputs.insert(key.to_string(), val);
            }
        };
        let s = &self.slots;
        set(&s.positive, "text", p.positive.clone().into());
        set(&s.negative, "text", p.negative.clone().into());

        let seed_key = match s.sampler.as_ref().and_then(|id| self.graph.get(id)).and_then(class_of) {
            Some("KSamplerAdvanced") => "noise_seed",
            _ => "seed",
        };
        set(&s.sampler, seed_key, p.seed.into());
        set(&s.sampler, "steps", p.steps.into());
        set(&s.sampler, "cfg", serde_json::json!(p.cfg));
        set(&s.sampler, "sampler_name", p.sampler_name.clone().into());
        set(&s.sampler, "scheduler", p.scheduler.clone().into());
        set(&s.latent, "width", p.width.into());
        set(&s.latent, "height", p.height.into());
        if let Some(ckpt) = &p.checkpoint {
            set(&s.checkpoint, "ckpt_name", ckpt.clone().into());
        }
        set(&s.save, "filename_prefix", p.filename_prefix.clone().into());
        Value::Object(g)
    }

    /// 保存ノードに入る画像（VAE デコード結果）への接続。タガーにも同じ画像を渡すために使う。
    pub fn decoded_image_link(&self) -> Option<Value> {
        let save = self.graph.get(self.slots.save.as_ref()?)?;
        let link = save.get("inputs")?.get("images")?;
        link.as_array().filter(|a| a.len() == 2).map(|_| link.clone())
    }

    /// パラメータを差し込み、さらにタガーノードをつないだグラフを返す。
    /// 保存ノードが見つからない場合はタガーなしのグラフになる。
    pub fn apply_with_tagger(&self, p: &GenParams, t: &TaggerOptions) -> Value {
        let mut g = self.apply(p);
        if let (Some(link), Some(obj)) = (self.decoded_image_link(), g.as_object_mut()) {
            obj.insert(
                TAGGER_NODE_ID.to_string(),
                serde_json::json!({
                    "class_type": TAGGER_CLASS,
                    "inputs": {
                        "image": link,
                        "model": t.model,
                        "threshold": t.threshold,
                        "character_threshold": t.character_threshold,
                        "replace_underscore": true,
                        "trailing_comma": false,
                        "exclude_tags": ""
                    }
                }),
            );
        }
        g
    }
}

fn detect_slots(graph: &Map<String, Value>) -> Result<SlotMap, WorkflowError> {
    let mut slots = SlotMap::default();

    // ノードIDの小さい順に見て、最初に見つかったものを採用する（結果を安定させるため）。
    let mut ids: Vec<&String> = graph.keys().collect();
    ids.sort_by_key(|id| (id.parse::<u64>().unwrap_or(u64::MAX), (*id).clone()));

    for id in &ids {
        let node = &graph[*id];
        match class_of(node) {
            Some(c) if SAMPLERS.contains(&c) && slots.sampler.is_none() => {
                slots.sampler = Some((*id).clone())
            }
            Some("EmptyLatentImage") if slots.latent.is_none() => slots.latent = Some((*id).clone()),
            Some("CheckpointLoaderSimple") if slots.checkpoint.is_none() => {
                slots.checkpoint = Some((*id).clone())
            }
            Some("SaveImage") if slots.save.is_none() => slots.save = Some((*id).clone()),
            _ => {}
        }
    }

    let sampler_id = slots.sampler.clone().ok_or(WorkflowError::NoSampler)?;
    let inputs = &graph[&sampler_id]["inputs"];
    let encoder = |key: &'static str| -> Result<String, WorkflowError> {
        let src = link_source(&inputs[key]).ok_or(WorkflowError::NoTextEncoder(key))?;
        match graph.get(&src).and_then(class_of) {
            Some("CLIPTextEncode") => Ok(src),
            _ => Err(WorkflowError::NoTextEncoder(key)),
        }
    };
    slots.positive = Some(encoder("positive")?);
    slots.negative = Some(encoder("negative")?);
    Ok(slots)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn detects_slots_in_default_workflow() {
        let wf = Workflow::default_txt2img();
        let s = wf.slots();
        assert_eq!(s.sampler.as_deref(), Some("3"));
        assert_eq!(s.positive.as_deref(), Some("6"));
        assert_eq!(s.negative.as_deref(), Some("7"));
        assert_eq!(s.latent.as_deref(), Some("5"));
        assert_eq!(s.checkpoint.as_deref(), Some("4"));
        assert_eq!(s.save.as_deref(), Some("9"));
    }

    #[test]
    fn applies_params_without_touching_original() {
        let wf = Workflow::default_txt2img();
        let p = GenParams {
            positive: "1girl, rain".into(),
            negative: "lowres".into(),
            seed: 42,
            width: 1024,
            height: 1024,
            checkpoint: Some("anime-xl-v3.safetensors".into()),
            ..Default::default()
        };
        let g = wf.apply(&p);
        assert_eq!(g["6"]["inputs"]["text"], "1girl, rain");
        assert_eq!(g["7"]["inputs"]["text"], "lowres");
        assert_eq!(g["3"]["inputs"]["seed"], 42);
        assert_eq!(g["5"]["inputs"]["width"], 1024);
        assert_eq!(g["4"]["inputs"]["ckpt_name"], "anime-xl-v3.safetensors");
        // 接続（配列）は壊れていない
        assert_eq!(g["3"]["inputs"]["positive"][0], "6");
        // 元のワークフローは空のまま
        assert_eq!(wf.graph["6"]["inputs"]["text"], "");
    }

    #[test]
    fn adds_tagger_connected_to_decoded_image() {
        let wf = Workflow::default_txt2img();
        let t = TaggerOptions { model: "wd-eva02-large-tagger-v3".into(), threshold: 0.35, character_threshold: 0.85 };
        let g = wf.apply_with_tagger(&GenParams::default(), &t);
        let node = &g[TAGGER_NODE_ID];
        assert_eq!(node["class_type"], TAGGER_CLASS);
        assert_eq!(node["inputs"]["image"], serde_json::json!(["8", 0]));
        assert_eq!(node["inputs"]["model"], "wd-eva02-large-tagger-v3");
        // 元の保存ノードはそのまま
        assert_eq!(g["9"]["inputs"]["images"], serde_json::json!(["8", 0]));
    }

    #[test]
    fn keeps_checkpoint_when_none() {
        let wf = Workflow::default_txt2img();
        let g = wf.apply(&GenParams::default());
        assert_eq!(g["4"]["inputs"]["ckpt_name"], "model.safetensors");
    }

    #[test]
    fn advanced_sampler_uses_noise_seed() {
        let text = r#"{
            "1": {"class_type": "KSamplerAdvanced", "inputs": {"noise_seed": 0, "positive": ["2", 0], "negative": ["3", 0]}},
            "2": {"class_type": "CLIPTextEncode", "inputs": {"text": ""}},
            "3": {"class_type": "CLIPTextEncode", "inputs": {"text": ""}}
        }"#;
        let wf = Workflow::from_api_json(text).unwrap();
        let g = wf.apply(&GenParams { seed: 7, ..Default::default() });
        assert_eq!(g["1"]["inputs"]["noise_seed"], 7);
        assert!(g["1"]["inputs"].get("seed").is_none());
    }

    #[test]
    fn rejects_ui_format_and_missing_nodes() {
        // UI形式（nodes 配列を持つ）は API 形式ではない
        assert_eq!(
            Workflow::from_api_json(r#"{"nodes": [], "links": []}"#).unwrap_err(),
            WorkflowError::NotApiFormat
        );
        let no_sampler = r#"{"1": {"class_type": "CLIPTextEncode", "inputs": {}}}"#;
        assert_eq!(Workflow::from_api_json(no_sampler).unwrap_err(), WorkflowError::NoSampler);
        let bad_link = r#"{"1": {"class_type": "KSampler", "inputs": {"positive": ["9", 0], "negative": ["9", 0]}}}"#;
        assert_eq!(
            Workflow::from_api_json(bad_link).unwrap_err(),
            WorkflowError::NoTextEncoder("positive")
        );
    }
}
