//! ローカル LLM（Ollama / LM Studio などの OpenAI 互換 API）による本文づくり。
//!
//! LLM に任せるのは「何を描くか」の本文だけ。品質タグとネガティブは [`crate::prompt`] のルールで付けるため、
//! LLM が品質タグを混ぜてきても取り除く。

use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use thiserror::Error;

use crate::prompt::{BaseModel, normalize_tag};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum LlmProvider {
    #[default]
    Ollama,
    /// LM Studio など
    OpenAiCompatible,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct LlmConfig {
    pub provider: LlmProvider,
    pub base_url: String,
    pub model: String,
    /// 応答後すぐにモデルを VRAM から降ろす（画像生成に VRAM を譲る）
    pub unload_after: bool,
}

impl Default for LlmConfig {
    fn default() -> Self {
        Self {
            provider: LlmProvider::Ollama,
            base_url: "http://127.0.0.1:11434".into(),
            model: String::new(),
            unload_after: true,
        }
    }
}

#[derive(Debug, Error)]
pub enum LlmError {
    #[error("LLM に接続できません（{0}）。Ollama や LM Studio が起動しているか確認してください")]
    Unreachable(String),
    #[error("使うモデルが設定されていません。設定画面で選んでください")]
    NoModel,
    #[error("LLM の応答を読めませんでした: {0}")]
    BadResponse(String),
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Draft {
    pub body: String,
    /// LLM による短い説明（日本語）
    pub note: Option<String>,
}

/// ベースモデルに合わせた指示文。
pub fn system_prompt(base: BaseModel) -> String {
    let format = if base.uses_tags() {
        "Write the image description as comma-separated Danbooru-style tags in English, 10 to 25 tags. \
         Order: number of people, character features, clothing, pose and action, setting, lighting, camera and composition. \
         Use lowercase and spaces, not underscores."
    } else {
        "Write the image description as one or two natural English sentences, concrete and visual."
    };
    format!(
        "You turn a user's request (often in Japanese) into a prompt for an image generation model.\n\
         {format}\n\
         Do NOT include quality tags (masterpiece, best quality, score_9 and similar) and do NOT write a negative prompt; \
         they are added automatically.\n\
         Reply with JSON only: {{\"body\": \"<the prompt>\", \"note\": \"<one short sentence in Japanese explaining your choices>\"}}"
    )
}

pub fn build_request(cfg: &LlmConfig, base: BaseModel, request: &str) -> Value {
    build_chat(cfg, &system_prompt(base), request, 0.7)
}

/// 指示文と依頼から、プロバイダーに合わせたチャットのリクエストを作る。
pub fn build_chat(cfg: &LlmConfig, system: &str, user: &str, temperature: f32) -> Value {
    let messages = json!([
        {"role": "system", "content": system},
        {"role": "user", "content": user},
    ]);
    match cfg.provider {
        LlmProvider::Ollama => json!({
            "model": cfg.model,
            "messages": messages,
            "stream": false,
            "format": "json",
            "keep_alive": if cfg.unload_after { "0" } else { "5m" },
            "options": {"temperature": temperature},
        }),
        LlmProvider::OpenAiCompatible => json!({
            "model": cfg.model,
            "messages": messages,
            "temperature": temperature,
            "stream": false,
        }),
    }
}

fn is_quality_tag(tag: &str) -> bool {
    let t = normalize_tag(tag);
    t.starts_with("score ")
        || [BaseModel::Pony, BaseModel::Illustrious, BaseModel::Sdxl]
            .iter()
            .flat_map(|b| b.quality_tags())
            .any(|q| normalize_tag(q) == t)
        || [
            "high quality",
            "highres",
            "absurdres",
            "8k",
            "4k",
            "ultra detailed",
        ]
        .contains(&t.as_str())
}

/// LLM の出力（JSON を含む文字列）から本文を取り出して整える。
pub fn parse_draft(content: &str, base: BaseModel) -> Result<Draft, LlmError> {
    let start = content.find('{');
    let end = content.rfind('}');
    let (body, note) = match (start, end) {
        (Some(s), Some(e)) if e > s => {
            let v: Value = serde_json::from_str(&content[s..=e])
                .map_err(|e| LlmError::BadResponse(e.to_string()))?;
            let body = v
                .get("body")
                .or_else(|| v.get("prompt"))
                .and_then(Value::as_str)
                .ok_or_else(|| LlmError::BadResponse("body がありません".into()))?
                .to_string();
            let note = v
                .get("note")
                .and_then(Value::as_str)
                .map(str::to_string)
                .filter(|n| !n.trim().is_empty());
            (body, note)
        }
        // JSON で返さなかった場合は、全体を本文として扱う
        _ => (content.trim().to_string(), None),
    };

    let body = if base.uses_tags() {
        let mut seen: Vec<String> = Vec::new();
        let tags: Vec<String> = body
            .split([',', '\n'])
            .map(|t| {
                t.trim()
                    .trim_matches(['"', '.', '-', '*'])
                    .trim()
                    .replace('_', " ")
            })
            .filter(|t| !t.is_empty() && !is_quality_tag(t))
            .filter(|t| {
                let n = normalize_tag(t);
                let fresh = !seen.contains(&n);
                seen.push(n);
                fresh
            })
            .collect();
        tags.join(", ")
    } else {
        body.trim().trim_matches('"').trim().to_string()
    };
    if body.is_empty() {
        return Err(LlmError::BadResponse("本文が空でした".into()));
    }
    Ok(Draft { body, note })
}

/// 応答の本体から LLM の文章を取り出す。
pub fn extract_content(provider: LlmProvider, body: &Value) -> Option<String> {
    match provider {
        LlmProvider::Ollama => body
            .get("message")?
            .get("content")?
            .as_str()
            .map(str::to_string),
        LlmProvider::OpenAiCompatible => body
            .get("choices")?
            .get(0)?
            .get("message")?
            .get("content")?
            .as_str()
            .map(str::to_string),
    }
}

fn client() -> reqwest::Client {
    reqwest::Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(180))
        .build()
        .expect("HTTP クライアントの初期化")
}

fn url(cfg: &LlmConfig, path: &str) -> String {
    format!("{}{}", cfg.base_url.trim_end_matches('/'), path)
}

/// 依頼文から本文の下書きを作る。
pub async fn draft(cfg: &LlmConfig, base: BaseModel, request: &str) -> Result<Draft, LlmError> {
    let content = chat(cfg, build_request(cfg, base, request)).await?;
    parse_draft(&content, base)
}

/// LLM に送って、応答の文章を返す。
async fn chat(cfg: &LlmConfig, payload: Value) -> Result<String, LlmError> {
    if cfg.model.trim().is_empty() {
        return Err(LlmError::NoModel);
    }
    let path = match cfg.provider {
        LlmProvider::Ollama => "/api/chat",
        LlmProvider::OpenAiCompatible => "/v1/chat/completions",
    };
    let res = client()
        .post(url(cfg, path))
        .json(&payload)
        .send()
        .await
        .map_err(|e| LlmError::Unreachable(e.to_string()))?;
    let status = res.status();
    let body: Value = res
        .json()
        .await
        .map_err(|e| LlmError::BadResponse(e.to_string()))?;
    if !status.is_success() {
        let msg = body
            .get("error")
            .map(|e| e.to_string())
            .unwrap_or_else(|| status.to_string());
        return Err(LlmError::BadResponse(msg));
    }
    extract_content(cfg.provider, &body)
        .ok_or_else(|| LlmError::BadResponse("応答に文章がありません".into()))
}

// ---- 改善案とバリエーション ----

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ReviseMode {
    /// 指示が画像に出やすくなるよう、本文を直す
    Improve,
    /// 主題は保ったまま、構図・服装・背景などを変えた案を出す
    Variations,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ReviseRequest {
    pub mode: ReviseMode,
    /// 今の本文（品質タグを除いたもの）
    pub body: String,
    /// 利用者の要望（例: 「もっと夜っぽく」）。空でもよい
    #[serde(default)]
    pub instruction: String,
    /// 直近の焼成で棄却された理由（例: 「指示したタグが出ていません: umbrella」）
    #[serde(default)]
    pub issues: Vec<String>,
    /// 出してほしい案の数（1〜5）
    #[serde(default = "default_count")]
    pub count: u8,
}

fn default_count() -> u8 {
    3
}

/// 改善案・バリエーションの指示文。
pub fn revise_system_prompt(base: BaseModel, mode: ReviseMode, count: u8) -> String {
    let format = if base.uses_tags() {
        "Each prompt is comma-separated Danbooru-style tags in English (lowercase, spaces instead of underscores), 10 to 30 tags."
    } else {
        "Each prompt is one or two natural English sentences, concrete and visual."
    };
    let task = match mode {
        ReviseMode::Improve => {
            "Improve the given image prompt so the image generator follows it more reliably. \
             Keep the subject and intent. Make important elements explicit and early, remove contradictions and vague words, \
             and if problems from previous attempts are listed, fix their likely causes \
             (for example a missing object should be stated more clearly or moved earlier)."
        }
        ReviseMode::Variations => {
            "Write variations of the given image prompt. Keep the main subject and character the same, \
             but change other things such as pose, outfit, setting, time of day, lighting or camera angle. Each variation must differ clearly."
        }
    };
    format!(
        "You help a user write prompts for an image generation model.\n{task}\n{format}\n\
         Do NOT include quality tags (masterpiece, best quality, score_9 and similar) and do NOT write a negative prompt.\n\
         Give exactly {count} different options.\n\
         Reply with JSON only: {{\"items\": [{{\"body\": \"<prompt>\", \"note\": \"<one short sentence in Japanese: what you changed>\"}}]}}"
    )
}

/// 依頼の中身（LLM への user メッセージ）。
pub fn revise_user_message(req: &ReviseRequest) -> String {
    let mut msg = format!("Current prompt:\n{}\n", req.body.trim());
    if !req.instruction.trim().is_empty() {
        msg.push_str(&format!(
            "\nWhat the user wants (may be Japanese):\n{}\n",
            req.instruction.trim()
        ));
    }
    if !req.issues.is_empty() {
        msg.push_str("\nProblems in recent images (may be Japanese):\n");
        for i in req.issues.iter().take(8) {
            msg.push_str(&format!("- {i}\n"));
        }
    }
    msg
}

pub fn build_revise_request(cfg: &LlmConfig, base: BaseModel, req: &ReviseRequest) -> Value {
    let count = req.count.clamp(1, 5);
    // バリエーションは幅を出したいので、少し高めにする
    let temperature = match req.mode {
        ReviseMode::Improve => 0.5,
        ReviseMode::Variations => 0.9,
    };
    build_chat(
        cfg,
        &revise_system_prompt(base, req.mode, count),
        &revise_user_message(req),
        temperature,
    )
}

/// 改善案の応答から案を取り出す。壊れた案は捨て、今の本文と同じ案や重複も除く。
pub fn parse_revisions(
    content: &str,
    base: BaseModel,
    current: &str,
) -> Result<Vec<Draft>, LlmError> {
    let start = content
        .find('{')
        .ok_or_else(|| LlmError::BadResponse("JSON がありません".into()))?;
    let end = content
        .rfind('}')
        .filter(|&e| e > start)
        .ok_or_else(|| LlmError::BadResponse("JSON が閉じていません".into()))?;
    let v: Value = serde_json::from_str(&content[start..=end])
        .map_err(|e| LlmError::BadResponse(e.to_string()))?;
    // {"items": [...]} のほか、配列を別の名前で返すモデルもあるので、最初に見つかった配列を使う
    let items = v
        .get("items")
        .and_then(Value::as_array)
        .or_else(|| {
            v.as_object()
                .and_then(|o| o.values().find_map(Value::as_array))
        })
        .ok_or_else(|| LlmError::BadResponse("案の一覧がありません".into()))?;
    let key = |s: &str| {
        let mut t: Vec<String> = s
            .split(',')
            .map(normalize_tag)
            .filter(|t| !t.is_empty())
            .collect();
        t.sort();
        t.join(",")
    };
    let mut seen = vec![key(current)];
    let mut out = Vec::new();
    for item in items {
        let text = match item {
            Value::String(s) => json!({ "body": s }).to_string(),
            other => other.to_string(),
        };
        if let Ok(d) = parse_draft(&text, base) {
            let k = key(&d.body);
            if !seen.contains(&k) {
                seen.push(k);
                out.push(d);
            }
        }
    }
    if out.is_empty() {
        return Err(LlmError::BadResponse("使える案がありませんでした".into()));
    }
    Ok(out)
}

/// 今の本文の改善案、またはバリエーションを出す。
pub async fn revise(
    cfg: &LlmConfig,
    base: BaseModel,
    req: &ReviseRequest,
) -> Result<Vec<Draft>, LlmError> {
    if req.body.trim().is_empty() {
        return Err(LlmError::BadResponse("本文が空です".into()));
    }
    let content = chat(cfg, build_revise_request(cfg, base, req)).await?;
    parse_revisions(&content, base, &req.body)
}

/// 使えるモデルの一覧。
pub async fn list_models(cfg: &LlmConfig) -> Result<Vec<String>, LlmError> {
    let path = match cfg.provider {
        LlmProvider::Ollama => "/api/tags",
        LlmProvider::OpenAiCompatible => "/v1/models",
    };
    let body: Value = client()
        .get(url(cfg, path))
        .send()
        .await
        .map_err(|e| LlmError::Unreachable(e.to_string()))?
        .json()
        .await
        .map_err(|e| LlmError::BadResponse(e.to_string()))?;
    let (list, key) = match cfg.provider {
        LlmProvider::Ollama => (body.get("models"), "name"),
        LlmProvider::OpenAiCompatible => (body.get("data"), "id"),
    };
    Ok(list
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|m| m.get(key)?.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn revise_prompt_includes_instruction_and_issues() {
        let req = ReviseRequest {
            mode: ReviseMode::Improve,
            body: "1girl, rain".into(),
            instruction: "もっと夜っぽく".into(),
            issues: vec!["指示したタグが出ていません: umbrella".into()],
            count: 9,
        };
        let cfg = LlmConfig {
            model: "m".into(),
            ..Default::default()
        };
        let r = build_revise_request(&cfg, BaseModel::Illustrious, &req);
        let system = r["messages"][0]["content"].as_str().unwrap();
        assert!(system.contains("exactly 5"), "案の数は 5 までに抑える");
        assert!(system.contains("fix their likely causes"));
        let user = r["messages"][1]["content"].as_str().unwrap();
        assert!(
            user.contains("1girl, rain")
                && user.contains("もっと夜っぽく")
                && user.contains("umbrella")
        );
        assert_eq!(r["options"]["temperature"], 0.5);

        let v = ReviseRequest {
            mode: ReviseMode::Variations,
            instruction: String::new(),
            issues: vec![],
            ..req
        };
        let r = build_revise_request(&cfg, BaseModel::Flux, &v);
        assert!(
            r["messages"][0]["content"]
                .as_str()
                .unwrap()
                .contains("natural English sentences")
        );
        assert!(
            !r["messages"][1]["content"]
                .as_str()
                .unwrap()
                .contains("Problems")
        );
    }

    #[test]
    fn parses_revisions_dropping_duplicates_and_quality_tags() {
        let content = r#"Sure! {"items": [
            {"body": "masterpiece, 1girl, holding umbrella, rain, night", "note": "傘を前に"},
            {"body": "rain, 1girl"},
            {"body": "night, 1girl, rain, holding umbrella"},
            {"oops": 1},
            "1girl, umbrella, sunset"
        ]}"#;
        let out = parse_revisions(content, BaseModel::Illustrious, "1girl, rain").unwrap();
        let bodies: Vec<&str> = out.iter().map(|d| d.body.as_str()).collect();
        assert_eq!(
            bodies,
            [
                "1girl, holding umbrella, rain, night",
                "1girl, umbrella, sunset"
            ]
        );
        assert_eq!(out[0].note.as_deref(), Some("傘を前に"));

        let other_key = r#"{"variations": [{"body": "1girl, beach"}]}"#;
        assert_eq!(
            parse_revisions(other_key, BaseModel::Illustrious, "1girl")
                .unwrap()
                .len(),
            1
        );
        assert!(parse_revisions(r#"{"items": []}"#, BaseModel::Illustrious, "x").is_err());
        assert!(parse_revisions("no json", BaseModel::Illustrious, "x").is_err());
    }

    #[test]
    fn system_prompt_depends_on_base_model() {
        assert!(system_prompt(BaseModel::Illustrious).contains("Danbooru"));
        assert!(system_prompt(BaseModel::Flux).contains("natural English sentences"));
    }

    #[test]
    fn ollama_request_asks_for_json_and_unloads() {
        let cfg = LlmConfig {
            model: "qwen3:8b".into(),
            ..Default::default()
        };
        let r = build_request(&cfg, BaseModel::Illustrious, "雨の駅");
        assert_eq!(r["format"], "json");
        assert_eq!(r["keep_alive"], "0");
        assert_eq!(r["messages"][1]["content"], "雨の駅");
        let lm = LlmConfig {
            provider: LlmProvider::OpenAiCompatible,
            ..cfg
        };
        assert!(
            build_request(&lm, BaseModel::Sdxl, "x")
                .get("format")
                .is_none()
        );
    }

    #[test]
    fn parses_and_cleans_tag_drafts() {
        let content = r#"Sure! {"body": "masterpiece, best quality, 1girl, holding_umbrella, train station, 1girl,\nnight, score_9", "note": "雨の夜の駅を描写"}"#;
        let d = parse_draft(content, BaseModel::Illustrious).unwrap();
        assert_eq!(d.body, "1girl, holding umbrella, train station, night");
        assert_eq!(d.note.as_deref(), Some("雨の夜の駅を描写"));
    }

    #[test]
    fn accepts_plain_text_and_prompt_key() {
        assert_eq!(
            parse_draft("1girl, rain", BaseModel::Sdxl).unwrap().body,
            "1girl, rain"
        );
        assert_eq!(
            parse_draft(r#"{"prompt": "A cabin in fog."}"#, BaseModel::Flux)
                .unwrap()
                .body,
            "A cabin in fog."
        );
        assert!(
            parse_draft(
                r#"{"body": "masterpiece, best quality"}"#,
                BaseModel::Illustrious
            )
            .is_err()
        );
        assert!(parse_draft(r#"{"other": 1}"#, BaseModel::Sdxl).is_err());
    }

    #[test]
    fn extracts_content_for_both_providers() {
        let o = json!({"message": {"role": "assistant", "content": "{}"}});
        assert_eq!(
            extract_content(LlmProvider::Ollama, &o).as_deref(),
            Some("{}")
        );
        let a = json!({"choices": [{"message": {"content": "hi"}}]});
        assert_eq!(
            extract_content(LlmProvider::OpenAiCompatible, &a).as_deref(),
            Some("hi")
        );
        assert_eq!(extract_content(LlmProvider::Ollama, &a), None);
    }

    #[tokio::test]
    async fn missing_model_is_reported_before_calling() {
        let cfg = LlmConfig::default();
        assert!(matches!(
            draft(&cfg, BaseModel::Sdxl, "x").await,
            Err(LlmError::NoModel)
        ));
    }
}
