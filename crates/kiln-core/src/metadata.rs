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

/// 焼き直し（窯出しでまとめて再生成するとき）に要る設定のうち、要約（[`Summary`]）にないもの。
/// Kiln が焼くときに差し込んだノード（`kiln_clip_skip`・`kiln_hires_*`・`kiln_text_encoder`・`kiln_vae`）から読む。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct RerunExtras {
    /// スケジューラー（1 回目のサンプラーの scheduler）
    pub scheduler: Option<String>,
    /// Clip skip（A1111 の書き方。2 以上のときだけ）
    pub clip_skip: Option<u32>,
    /// 高解像度化
    pub hires: Option<crate::workflow::HiresSpec>,
    /// 別に読み込んだテキストエンコーダー・VAE
    pub parts: Option<crate::workflow::ModelParts>,
}

/// ComfyUI の `prompt`（API 形式）から [`RerunExtras`] を読む。`width` は 1 回目の幅（高解像度化の倍率を出すのに使う）。
pub fn rerun_extras(prompt: &Value, width: Option<u64>) -> RerunExtras {
    use crate::workflow::{HIRES_LANCZOS, HIRES_LATENT, HiresSpec, ModelParts, PART_TEXT_ENCODER_ID, PART_VAE_ID};
    let input = |id: &str, key: &str| -> Option<&Value> { prompt.get(id)?.get("inputs")?.get(key) };
    let text = |id: &str, key: &str| input(id, key).and_then(Value::as_str).map(str::to_string);
    let num = |id: &str, key: &str| input(id, key).and_then(Value::as_f64);

    let scheduler = Workflow::from_api_json(&prompt.to_string())
        .ok()
        .and_then(|wf| wf.slots().sampler.clone())
        .and_then(|id| text(&id, "scheduler"));
    let clip_skip = input("kiln_clip_skip", "stop_at_clip_layer")
        .and_then(Value::as_i64)
        .map(|n| n.unsigned_abs() as u32)
        .filter(|n| *n >= 2);
    let hires = prompt.get("kiln_hires_sampler").and_then(|_| {
        // 潜在で広げたか（LatentUpscale）、画像で広げたか（アップスケールモデルか Lanczos のあと ImageScale）
        let (to_width, upscaler) = if prompt.get("kiln_hires_upscale").is_some() {
            (num("kiln_hires_upscale", "width"), HIRES_LATENT.to_string())
        } else {
            (
                num("kiln_hires_resize", "width"),
                text("kiln_hires_model", "model_name").unwrap_or_else(|| HIRES_LANCZOS.to_string()),
            )
        };
        let from = width.filter(|w| *w > 0)? as f64;
        Some(HiresSpec {
            scale: (to_width? / from) as f32,
            steps: num("kiln_hires_sampler", "steps").unwrap_or(0.0) as u32,
            denoise: num("kiln_hires_sampler", "denoise").unwrap_or(0.4) as f32,
            cfg: num("kiln_hires_sampler", "cfg").map(|v| v as f32),
            upscaler,
        })
    });
    let text_encoder = text(PART_TEXT_ENCODER_ID, "clip_name");
    let vae = text(PART_VAE_ID, "vae_name");
    let parts = (text_encoder.is_some() || vae.is_some()).then(|| ModelParts {
        text_encoder,
        clip_type: text(PART_TEXT_ENCODER_ID, "type").unwrap_or_default(),
        vae,
    });
    RerunExtras {
        scheduler,
        clip_skip,
        hires,
        parts,
    }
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

    #[test]
    fn rerun_extras_reads_what_kiln_inserted() {
        use crate::workflow::{HiresSpec, ModelParts};
        let p = GenParams {
            scheduler: "karras".into(),
            clip_skip: Some(2),
            hires: Some(HiresSpec {
                scale: 1.5,
                steps: 12,
                denoise: 0.45,
                cfg: Some(4.0),
                upscaler: "4x-UltraSharp.pth".into(),
            }),
            // テキストエンコーダーを別に読むと Clip skip は掛けないので、ここでは VAE だけ
            parts: Some(ModelParts {
                text_encoder: None,
                clip_type: String::new(),
                vae: Some("vae-sample.safetensors".into()),
            }),
            ..Default::default()
        };
        let graph = Workflow::default_txt2img().apply(&p);
        let x = rerun_extras(&graph, Some(p.width as u64));
        assert_eq!(x.scheduler.as_deref(), Some("karras"));
        assert_eq!(x.clip_skip, Some(2));
        let h = x.hires.unwrap();
        let want = p.hires.as_ref().unwrap();
        assert_eq!(h.target_size(p.width, p.height), want.target_size(p.width, p.height));
        assert_eq!((h.steps, h.denoise, h.cfg, h.upscaler.as_str()), (12, 0.45, Some(4.0), "4x-UltraSharp.pth"));
        assert_eq!(x.parts, p.parts);
    }

    #[test]
    fn rerun_extras_reads_a_separate_text_encoder() {
        use crate::workflow::ModelParts;
        let parts = ModelParts {
            text_encoder: Some("te-sample.safetensors".into()),
            clip_type: "stable_diffusion".into(),
            vae: Some("vae-sample.safetensors".into()),
        };
        let graph = Workflow::default_txt2img().apply(&GenParams {
            parts: Some(parts.clone()),
            ..Default::default()
        });
        assert_eq!(rerun_extras(&graph, Some(832)).parts, Some(parts));
    }

    #[test]
    fn rerun_extras_reads_latent_hires() {
        use crate::workflow::{HIRES_LATENT, HiresSpec};
        let p = GenParams {
            hires: Some(HiresSpec {
                scale: 2.0,
                steps: 0,
                denoise: 0.5,
                cfg: None,
                upscaler: HIRES_LATENT.into(),
            }),
            ..Default::default()
        };
        let graph = Workflow::default_txt2img().apply(&p);
        let h = rerun_extras(&graph, Some(p.width as u64)).hires.unwrap();
        assert_eq!(h.upscaler, HIRES_LATENT);
        assert_eq!(h.target_size(p.width, p.height), (p.width * 2, p.height * 2));
        // 2 回目のステップ数・CFG は 1 回目と同じ値が入っている
        assert_eq!((h.steps, h.cfg), (p.steps, Some(p.cfg)));
    }

    #[test]
    fn rerun_extras_is_empty_for_a_plain_graph() {
        let graph = Workflow::default_txt2img().apply(&GenParams::default());
        let x = rerun_extras(&graph, Some(832));
        assert_eq!(x.scheduler.as_deref(), Some("normal"));
        assert_eq!(x.clip_skip, None);
        assert!(x.hires.is_none());
        assert!(x.parts.is_none());
    }
}
