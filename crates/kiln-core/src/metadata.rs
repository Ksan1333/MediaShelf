//! PNG に埋め込まれた生成情報の読み取り。
//!
//! - ComfyUI: tEXt チャンクの `prompt`（API形式のグラフ）と `workflow`（UI形式）
//! - A1111 / Forge: tEXt または iTXt チャンクの `parameters`
//!
//! 外部ライブラリに頼らず、PNG のチャンク構造だけを読む。

use serde::{Deserialize, Serialize};
use serde_json::Value;
use thiserror::Error;

use crate::workflow::Workflow;

const PNG_SIGNATURE: [u8; 8] = [0x89, b'P', b'N', b'G', 0x0D, 0x0A, 0x1A, 0x0A];

#[derive(Debug, Error, PartialEq)]
pub enum MetaError {
    #[error("PNG ではありません")]
    NotPng,
    #[error("PNG が途中で切れています")]
    Truncated,
}

/// PNG のテキストチャンクを (キー, 値) の一覧で返す。圧縮されたもの（zTXt 等）は読み飛ばす。
pub fn read_text_chunks(bytes: &[u8]) -> Result<Vec<(String, String)>, MetaError> {
    if bytes.len() < 8 || bytes[..8] != PNG_SIGNATURE {
        return Err(MetaError::NotPng);
    }
    let mut out = Vec::new();
    let mut pos = 8;
    while pos + 8 <= bytes.len() {
        let len = u32::from_be_bytes(bytes[pos..pos + 4].try_into().unwrap()) as usize;
        let kind = &bytes[pos + 4..pos + 8];
        let data_start = pos + 8;
        let data_end = data_start.checked_add(len).ok_or(MetaError::Truncated)?;
        if data_end + 4 > bytes.len() {
            return Err(MetaError::Truncated);
        }
        let data = &bytes[data_start..data_end];
        match kind {
            b"tEXt" => {
                if let Some(nul) = data.iter().position(|&b| b == 0) {
                    // tEXt は Latin-1。ASCII 以外は文字単位で変換する
                    let key: String = data[..nul].iter().map(|&b| b as char).collect();
                    let val: String = data[nul + 1..].iter().map(|&b| b as char).collect();
                    out.push((key, val));
                }
            }
            b"iTXt" => {
                if let Some(entry) = parse_itxt(data) {
                    out.push(entry);
                }
            }
            b"IEND" => break,
            _ => {}
        }
        pos = data_end + 4; // CRC を飛ばす
    }
    Ok(out)
}

fn parse_itxt(data: &[u8]) -> Option<(String, String)> {
    let nul = data.iter().position(|&b| b == 0)?;
    let key = String::from_utf8(data[..nul].to_vec()).ok()?;
    let compressed = *data.get(nul + 1)?;
    if compressed != 0 {
        return None;
    }
    let rest = data.get(nul + 3..)?; // 圧縮フラグと圧縮方式の2バイトを飛ばす
    let lang_end = rest.iter().position(|&b| b == 0)?;
    let rest = &rest[lang_end + 1..];
    let trans_end = rest.iter().position(|&b| b == 0)?;
    let text = String::from_utf8(rest[trans_end + 1..].to_vec()).ok()?;
    Some((key, text))
}

/// 画像から読み取った生成情報。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct GenMetadata {
    pub comfy_prompt: Option<Value>,
    pub comfy_workflow: Option<Value>,
    pub a1111_parameters: Option<String>,
}

impl GenMetadata {
    pub fn is_empty(&self) -> bool {
        self.comfy_prompt.is_none()
            && self.comfy_workflow.is_none()
            && self.a1111_parameters.is_none()
    }
}

pub fn extract(bytes: &[u8]) -> Result<GenMetadata, MetaError> {
    let mut meta = GenMetadata::default();
    for (key, val) in read_text_chunks(bytes)? {
        match key.as_str() {
            "prompt" => meta.comfy_prompt = serde_json::from_str(&val).ok(),
            "workflow" => meta.comfy_workflow = serde_json::from_str(&val).ok(),
            "parameters" => meta.a1111_parameters = Some(val),
            _ => {}
        }
    }
    Ok(meta)
}

/// 一覧の絞り込みや「同じ設定で再生成」に使う要約。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Summary {
    pub positive: Option<String>,
    pub negative: Option<String>,
    pub seed: Option<u64>,
    pub steps: Option<u64>,
    pub cfg: Option<f64>,
    pub sampler: Option<String>,
    pub checkpoint: Option<String>,
    pub width: Option<u64>,
    pub height: Option<u64>,
    /// 使われていた LoRA（再生成で同じものを使うため）
    #[serde(default)]
    pub loras: Vec<crate::workflow::LoraSpec>,
}

/// ComfyUI の `prompt`（API 形式）から要約を作る。主要ノードが見つからなければ None。
pub fn summarize_comfy(prompt: &Value) -> Option<Summary> {
    let wf = Workflow::from_api_json(&prompt.to_string()).ok()?;
    let s = wf.slots();
    let input = |id: &Option<String>, key: &str| -> Option<Value> {
        prompt.get(id.as_ref()?)?.get("inputs")?.get(key).cloned()
    };
    let text = |id: &Option<String>| input(id, "text").and_then(|v| v.as_str().map(str::to_string));
    Some(Summary {
        positive: text(&s.positive),
        negative: text(&s.negative),
        seed: input(&s.sampler, "seed")
            .or_else(|| input(&s.sampler, "noise_seed"))
            .and_then(|v| v.as_u64()),
        steps: input(&s.sampler, "steps").and_then(|v| v.as_u64()),
        cfg: input(&s.sampler, "cfg").and_then(|v| v.as_f64()),
        sampler: input(&s.sampler, "sampler_name").and_then(|v| v.as_str().map(str::to_string)),
        checkpoint: input(&s.checkpoint, "ckpt_name").and_then(|v| v.as_str().map(str::to_string)),
        width: input(&s.latent, "width").and_then(|v| v.as_u64()),
        height: input(&s.latent, "height").and_then(|v| v.as_u64()),
        loras: {
            let mut ids: Vec<&String> = prompt.as_object()?.keys().collect();
            ids.sort();
            ids.into_iter()
                .filter(|id| {
                    prompt[*id].get("class_type").and_then(Value::as_str) == Some("LoraLoader")
                })
                .filter_map(|id| {
                    let inputs = prompt[id].get("inputs")?;
                    Some(crate::workflow::LoraSpec {
                        name: inputs.get("lora_name")?.as_str()?.to_string(),
                        strength: inputs
                            .get("strength_model")
                            .and_then(Value::as_f64)
                            .unwrap_or(1.0) as f32,
                    })
                })
                .collect()
        },
    })
}

/// テスト用: CRC-32（PNG のチャンク検証と同じ多項式）。
#[cfg(test)]
pub(crate) fn crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &b in data {
        crc ^= b as u32;
        for _ in 0..8 {
            crc = if crc & 1 != 0 {
                (crc >> 1) ^ 0xEDB8_8320
            } else {
                crc >> 1
            };
        }
    }
    !crc
}

#[cfg(test)]
pub(crate) fn test_png(chunks: &[(&[u8; 4], Vec<u8>)]) -> Vec<u8> {
    let mut out = PNG_SIGNATURE.to_vec();
    let mut push = |kind: &[u8; 4], data: &[u8]| {
        out.extend((data.len() as u32).to_be_bytes());
        let mut body = kind.to_vec();
        body.extend(data);
        out.extend(&body);
        out.extend(crc32(&body).to_be_bytes());
    };
    push(b"IHDR", &[0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]);
    for (k, d) in chunks {
        push(k, d);
    }
    push(b"IEND", &[]);
    out
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::workflow::GenParams;

    fn text_chunk(key: &str, val: &str) -> Vec<u8> {
        let mut d = key.as_bytes().to_vec();
        d.push(0);
        d.extend(val.as_bytes());
        d
    }

    #[test]
    fn crc_matches_known_value() {
        assert_eq!(crc32(b"IEND"), 0xAE42_6082);
    }

    #[test]
    fn rejects_non_png() {
        assert_eq!(
            read_text_chunks(b"GIF89a....").unwrap_err(),
            MetaError::NotPng
        );
    }

    #[test]
    fn reads_comfy_metadata_and_summarizes() {
        let graph = Workflow::default_txt2img().apply(&GenParams {
            positive: "1girl, rain".into(),
            negative: "lowres".into(),
            seed: 2847193650,
            checkpoint: Some("anime-xl-v3.safetensors".into()),
            ..Default::default()
        });
        let png = test_png(&[(b"tEXt", text_chunk("prompt", &graph.to_string()))]);
        let meta = extract(&png).unwrap();
        let s = summarize_comfy(meta.comfy_prompt.as_ref().unwrap()).unwrap();
        assert_eq!(s.positive.as_deref(), Some("1girl, rain"));
        assert_eq!(s.seed, Some(2847193650));
        assert_eq!(s.checkpoint.as_deref(), Some("anime-xl-v3.safetensors"));
        assert_eq!((s.width, s.height), (Some(832), Some(1216)));
        assert!(s.loras.is_empty());
    }

    #[test]
    fn summary_lists_loras() {
        use crate::workflow::LoraSpec;
        let graph = Workflow::default_txt2img().apply(&GenParams {
            loras: vec![LoraSpec {
                name: "rain.safetensors".into(),
                strength: 0.5,
            }],
            ..Default::default()
        });
        let s = summarize_comfy(&graph).unwrap();
        assert_eq!(
            s.loras,
            vec![LoraSpec {
                name: "rain.safetensors".into(),
                strength: 0.5
            }]
        );
    }

    #[test]
    fn reads_a1111_parameters_from_itxt() {
        let mut d = b"parameters\0\0\0\0\0".to_vec();
        d.extend("雨の駅, Steps: 28".as_bytes());
        let png = test_png(&[(b"iTXt", d)]);
        let meta = extract(&png).unwrap();
        assert_eq!(meta.a1111_parameters.as_deref(), Some("雨の駅, Steps: 28"));
        assert!(meta.comfy_prompt.is_none());
    }

    #[test]
    fn truncated_png_is_an_error() {
        let png = test_png(&[(b"tEXt", text_chunk("prompt", "{}"))]);
        assert_eq!(
            read_text_chunks(&png[..png.len() - 20]).unwrap_err(),
            MetaError::Truncated
        );
    }

    #[test]
    fn plain_png_has_empty_metadata() {
        assert!(extract(&test_png(&[])).unwrap().is_empty());
    }
}
