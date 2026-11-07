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
    #[error(
        "画面用（UI 形式）のワークフローです。ComfyUI の「Export (API)」で保存した JSON を使ってください"
    )]
    UiFormat,
    #[error(
        "画像を保存するノード（SaveImage）が見つかりません。Kiln は保存された画像を受け取ります"
    )]
    NoSave,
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
    /// 使う LoRA（上から順に重ねる）
    #[serde(default)]
    pub loras: Vec<LoraSpec>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct LoraSpec {
    /// ComfyUI の loras フォルダからの相対パス
    pub name: String,
    pub strength: f32,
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
            loras: Vec::new(),
        }
    }
}

/// `[node, slot]` 形式の接続か。
fn is_link_to(v: &Value, node: &str, slot: u64) -> bool {
    v.as_array().is_some_and(|a| {
        a.len() == 2
            && a[1].as_u64() == Some(slot)
            && match &a[0] {
                Value::String(s) => s == node,
                Value::Number(n) => n.to_string() == node,
                _ => false,
            }
    })
}

/// チェックポイントの出力（model と clip）を使っている入力を、LoRA を通した出力につなぎ替える。
fn insert_loras(g: &mut Map<String, Value>, ckpt: &str, loras: &[LoraSpec]) {
    if loras.is_empty() {
        return;
    }
    // 先に、つなぎ替える入力（ノードID, 入力名, スロット）を集める
    let mut targets: Vec<(String, String, u64)> = Vec::new();
    for (id, node) in g.iter() {
        if let Some(inputs) = node.get("inputs").and_then(Value::as_object) {
            for (key, v) in inputs {
                for slot in [0u64, 1] {
                    if is_link_to(v, ckpt, slot) {
                        targets.push((id.clone(), key.clone(), slot));
                    }
                }
            }
        }
    }
    let mut prev = ckpt.to_string();
    for (i, lora) in loras.iter().enumerate() {
        let id = format!("kiln_lora_{i}");
        g.insert(
            id.clone(),
            serde_json::json!({
                "class_type": "LoraLoader",
                "inputs": {
                    "model": [prev, 0],
                    "clip": [prev, 1],
                    "lora_name": lora.name,
                    "strength_model": lora.strength,
                    "strength_clip": lora.strength
                }
            }),
        );
        prev = id;
    }
    for (id, key, slot) in targets {
        if let Some(inputs) = g
            .get_mut(&id)
            .and_then(|n| n.get_mut("inputs"))
            .and_then(Value::as_object_mut)
        {
            inputs.insert(key, serde_json::json!([prev, slot]));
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
    /// ComfyUI に入っているタガーノードの入力の一覧。分かっていれば、それに合わせて入力を組み立てる
    /// （知らない入力は既定値で埋め、ノードにない入力は送らない）。空なら決め打ちの入力を送る
    #[serde(default)]
    pub declared: Vec<crate::comfy::NodeInput>,
}

impl TaggerOptions {
    /// タガーノードに渡す入力。
    fn inputs(&self, image: Value) -> Map<String, Value> {
        let ours = |name: &str| -> Option<Value> {
            Some(match name {
                "image" => image.clone(),
                "model" => Value::from(self.model.clone()),
                "threshold" => Value::from(self.threshold),
                "character_threshold" => Value::from(self.character_threshold),
                "replace_underscore" => Value::Bool(true),
                "trailing_comma" => Value::Bool(false),
                "exclude_tags" => Value::from(""),
                _ => return None,
            })
        };
        let mut m = Map::new();
        if self.declared.is_empty() {
            for k in [
                "image",
                "model",
                "threshold",
                "character_threshold",
                "replace_underscore",
                "trailing_comma",
                "exclude_tags",
            ] {
                m.insert(k.into(), ours(k).expect("上の一覧はすべて分かる"));
            }
            return m;
        }
        for input in &self.declared {
            if let Some(v) = ours(&input.name).or_else(|| input.default.clone()) {
                m.insert(input.name.clone(), v);
            }
        }
        m
    }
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
        // 画面用の形式は nodes と links の配列を持つ
        if value.get("nodes").is_some_and(Value::is_array) && value.get("links").is_some() {
            return Err(WorkflowError::UiFormat);
        }
        let graph = value
            .as_object()
            .cloned()
            .ok_or(WorkflowError::NotApiFormat)?;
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

    /// Kiln で焼けるかを確かめ、差し込めない設定があれば知らせる文を返す。
    pub fn check(&self) -> Result<Vec<String>, WorkflowError> {
        if self.slots.save.is_none() {
            return Err(WorkflowError::NoSave);
        }
        let mut notes = Vec::new();
        if self.slots.latent.is_none() {
            notes.push(
                "EmptyLatentImage がないため、解像度はワークフローに書かれた値のままになります"
                    .to_string(),
            );
        }
        if self.slots.checkpoint.is_none() {
            notes.push("CheckpointLoaderSimple がないため、モデルと LoRA は差し込めません（ワークフローのまま）".to_string());
        }
        let saves = self
            .graph
            .values()
            .filter(|n| class_of(n) == Some("SaveImage"))
            .count();
        if saves > 1 {
            notes.push(format!(
                "SaveImage が {saves} 個あります。ノードIDの最も小さいものの画像を使います"
            ));
        }
        Ok(notes)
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

        let seed_key = match s
            .sampler
            .as_ref()
            .and_then(|id| self.graph.get(id))
            .and_then(class_of)
        {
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
        if let Some(ckpt) = &s.checkpoint {
            insert_loras(&mut g, ckpt, &p.loras);
        }
        Value::Object(g)
    }

    /// 保存ノードに入る画像（VAE デコード結果）への接続。タガーにも同じ画像を渡すために使う。
    pub fn decoded_image_link(&self) -> Option<Value> {
        let save = self.graph.get(self.slots.save.as_ref()?)?;
        let link = save.get("inputs")?.get("images")?;
        link.as_array()
            .filter(|a| a.len() == 2)
            .map(|_| link.clone())
    }

    /// パラメータを差し込み、さらにタガーノードをつないだグラフを返す。
    /// 保存ノードが見つからない場合はタガーなしのグラフになる。
    pub fn apply_with_tagger(&self, p: &GenParams, t: &TaggerOptions) -> Value {
        let mut g = self.apply(p);
        if let (Some(link), Some(obj)) = (self.decoded_image_link(), g.as_object_mut()) {
            obj.insert(
                TAGGER_NODE_ID.to_string(),
                serde_json::json!({ "class_type": TAGGER_CLASS, "inputs": t.inputs(link) }),
            );
        }
        g
    }
}

/// アップスケール用のグラフ。ComfyUI の input フォルダに上げた画像を、アップスケールモデルで拡大して保存する。
/// 倍率はモデル次第（4x など）なので、目的の倍率へのそろえは受け取った側で行う。
pub fn upscale_graph(input_image: &str, model: &str, filename_prefix: &str) -> Value {
    serde_json::json!({
        "1": { "class_type": "LoadImage", "inputs": { "image": input_image } },
        "2": { "class_type": "UpscaleModelLoader", "inputs": { "model_name": model } },
        "3": { "class_type": "ImageUpscaleWithModel", "inputs": { "upscale_model": ["2", 0], "image": ["1", 0] } },
        "4": { "class_type": "SaveImage", "inputs": { "images": ["3", 0], "filename_prefix": filename_prefix } }
    })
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
            Some("EmptyLatentImage") if slots.latent.is_none() => {
                slots.latent = Some((*id).clone())
            }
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
    #[test]
    fn checks_imported_workflows() {
        use super::*;
        assert!(Workflow::default_txt2img().check().unwrap().is_empty());

        let ui = r#"{"nodes": [{"id": 3, "type": "KSampler"}], "links": [], "version": 0.4}"#;
        assert_eq!(
            Workflow::from_api_json(ui).unwrap_err(),
            WorkflowError::UiFormat
        );

        // 保存ノードなし
        let mut g: Value = serde_json::from_str(DEFAULT_TXT2IMG).unwrap();
        g.as_object_mut().unwrap().remove("9");
        let wf = Workflow::from_api_json(&g.to_string()).unwrap();
        assert_eq!(wf.check(), Err(WorkflowError::NoSave));

        // 解像度・モデルを差し込めない形（latent とローダーを別のクラスに）
        let mut g: Value = serde_json::from_str(DEFAULT_TXT2IMG).unwrap();
        g["5"]["class_type"] = "SDXLEmptyLatentSizePicker+".into();
        g["4"]["class_type"] = "UNETLoader".into();
        let extra = g["9"].clone();
        g.as_object_mut().unwrap().insert("20".into(), extra);
        let notes = Workflow::from_api_json(&g.to_string())
            .unwrap()
            .check()
            .unwrap();
        assert_eq!(notes.len(), 3, "{notes:?}");
    }

    #[test]
    fn upscale_graph_links_load_model_and_save() {
        let g = super::upscale_graph("kiln/0001.png", "4x-UltraSharp.pth", "kiln/up");
        assert_eq!(g["1"]["inputs"]["image"], "kiln/0001.png");
        assert_eq!(g["2"]["inputs"]["model_name"], "4x-UltraSharp.pth");
        assert_eq!(g["3"]["inputs"]["image"], serde_json::json!(["1", 0]));
        assert_eq!(g["4"]["inputs"]["images"], serde_json::json!(["3", 0]));
    }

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
    fn builds_tagger_inputs_from_the_installed_node() {
        use crate::comfy::{NodeInput, parse_node_inputs};
        // 版の違うタガー: trailing_comma がなく、知らない入力 tag_limit がある
        let info = serde_json::json!({ TAGGER_CLASS: { "input": {
            "required": {
                "image": ["IMAGE"],
                "model": [["wd-v1-4-moat-tagger-v2", "wd-eva02-large-tagger-v3"]],
                "threshold": ["FLOAT", {"default": 0.35}],
                "character_threshold": ["FLOAT", {"default": 0.85}],
                "replace_underscore": ["BOOLEAN", {"default": false}],
                "tag_limit": ["INT", {"default": 50}],
                "mode": ["COMBO", {"options": ["fast", "slow"]}]
            },
            "optional": { "exclude_tags": ["STRING", {"default": ""}] }
        }}});
        let declared = parse_node_inputs(&info, TAGGER_CLASS);
        assert_eq!(declared.len(), 8);
        assert!(declared.contains(&NodeInput {
            name: "image".into(),
            required: true,
            default: None
        }));
        let t = TaggerOptions {
            model: "wd-eva02-large-tagger-v3".into(),
            threshold: 0.4,
            character_threshold: 0.9,
            declared,
        };
        let g = Workflow::default_txt2img().apply_with_tagger(&GenParams::default(), &t);
        let inputs = g[TAGGER_NODE_ID]["inputs"].as_object().unwrap();
        assert_eq!(inputs["model"], "wd-eva02-large-tagger-v3");
        assert_eq!(inputs["replace_underscore"], true, "Kiln が決める値");
        assert_eq!(inputs["tag_limit"], 50, "知らない入力は既定値で埋める");
        assert_eq!(inputs["mode"], "fast");
        assert!(
            !inputs.contains_key("trailing_comma"),
            "ノードにない入力は送らない"
        );
        assert_eq!(inputs["image"], serde_json::json!(["8", 0]));
    }

    #[test]
    fn adds_tagger_connected_to_decoded_image() {
        let wf = Workflow::default_txt2img();
        let t = TaggerOptions {
            model: "wd-eva02-large-tagger-v3".into(),
            threshold: 0.35,
            character_threshold: 0.85,
            declared: Vec::new(),
        };
        let g = wf.apply_with_tagger(&GenParams::default(), &t);
        let node = &g[TAGGER_NODE_ID];
        assert_eq!(node["class_type"], TAGGER_CLASS);
        assert_eq!(node["inputs"]["image"], serde_json::json!(["8", 0]));
        assert_eq!(node["inputs"]["model"], "wd-eva02-large-tagger-v3");
        // 元の保存ノードはそのまま
        assert_eq!(g["9"]["inputs"]["images"], serde_json::json!(["8", 0]));
    }

    #[test]
    fn chains_loras_between_checkpoint_and_users() {
        let wf = Workflow::default_txt2img();
        let p = GenParams {
            loras: vec![
                LoraSpec {
                    name: "Illustrious/rain-light.safetensors".into(),
                    strength: 0.6,
                },
                LoraSpec {
                    name: "style.safetensors".into(),
                    strength: 0.8,
                },
            ],
            ..Default::default()
        };
        let g = wf.apply(&p);
        assert_eq!(
            g["kiln_lora_0"]["inputs"]["model"],
            serde_json::json!(["4", 0])
        );
        assert_eq!(
            g["kiln_lora_0"]["inputs"]["clip"],
            serde_json::json!(["4", 1])
        );
        assert_eq!(
            g["kiln_lora_1"]["inputs"]["model"],
            serde_json::json!(["kiln_lora_0", 0])
        );
        assert_eq!(g["kiln_lora_1"]["inputs"]["strength_clip"], 0.8f32 as f64);
        // サンプラーとテキスト入力は最後の LoRA から受け取る
        assert_eq!(
            g["3"]["inputs"]["model"],
            serde_json::json!(["kiln_lora_1", 0])
        );
        assert_eq!(
            g["6"]["inputs"]["clip"],
            serde_json::json!(["kiln_lora_1", 1])
        );
        assert_eq!(
            g["7"]["inputs"]["clip"],
            serde_json::json!(["kiln_lora_1", 1])
        );
        // VAE はチェックポイントのまま
        assert_eq!(g["8"]["inputs"]["vae"], serde_json::json!(["4", 2]));
        // メタデータの要約も壊れない
        assert!(Workflow::from_api_json(&g.to_string()).is_ok());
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
        let g = wf.apply(&GenParams {
            seed: 7,
            ..Default::default()
        });
        assert_eq!(g["1"]["inputs"]["noise_seed"], 7);
        assert!(g["1"]["inputs"].get("seed").is_none());
    }

    #[test]
    fn rejects_ui_format_and_missing_nodes() {
        // UI形式（nodes 配列を持つ）は API 形式ではない
        assert_eq!(
            Workflow::from_api_json(r#"{"nodes": [], "links": []}"#).unwrap_err(),
            WorkflowError::UiFormat
        );
        let no_sampler = r#"{"1": {"class_type": "CLIPTextEncode", "inputs": {}}}"#;
        assert_eq!(
            Workflow::from_api_json(no_sampler).unwrap_err(),
            WorkflowError::NoSampler
        );
        let bad_link = r#"{"1": {"class_type": "KSampler", "inputs": {"positive": ["9", 0], "negative": ["9", 0]}}}"#;
        assert_eq!(
            Workflow::from_api_json(bad_link).unwrap_err(),
            WorkflowError::NoTextEncoder("positive")
        );
    }
}
