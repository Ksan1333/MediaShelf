//! ローカル LLM（Ollama / LM Studio などの OpenAI 互換 API）による本文づくり。
//!
//! LLM に任せるのは「何を描くか」の本文だけ。品質タグとネガティブは [`crate::prompt`] のルールで付けるため、
//! LLM が品質タグを混ぜてきても取り除く。

use std::time::Duration;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use thiserror::Error;

use crate::prompt::{BaseModel, Orientation, normalize_tag};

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
    #[error("このモデルは、訳すのを断りました。設定の「作る」の「ローカルLLM」で、別のモデルを選んでください")]
    Declined,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Draft {
    pub body: String,
    /// LLM による短い説明（日本語）
    pub note: Option<String>,
    /// 場面に合う構図（依頼から本文を作るときに聞く。分からなければ None）
    #[serde(default)]
    pub orientation: Option<Orientation>,
    /// 依頼がはっきり求めている絵の種類（イラストか写真か。どちらでもよければ None）
    #[serde(default)]
    pub style: Option<Style>,
}

/// 絵の種類。モデルが依頼に向いているかを見るのに使う。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Style {
    /// アニメ・漫画・イラスト・絵画
    Illustration,
    /// 写真・実写
    Photo,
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
         Also choose the frame: \"portrait\" (tall, for one person or a standing figure), \"landscape\" (wide, for scenery \
         or several people side by side) or \"square\" (when neither fits clearly).\n\
         And say what kind of picture the user asked for: \"photo\" only if they clearly want a real photo or a photorealistic look, \
         \"illustration\" only if they clearly want anime, manga, illustration or painting, otherwise \"any\".\n\
         Reply with JSON only: {{\"body\": \"<the prompt>\", \"orientation\": \"portrait|landscape|square\", \
         \"style\": \"photo|illustration|any\", \"note\": \"<one short sentence in Japanese explaining your choices>\"}}"
    )
}

/// LLM が答えた構図を読む（言い方の揺れを許す。知らない値は None）。
fn parse_orientation(v: Option<&Value>) -> Option<Orientation> {
    let t = v?.as_str()?.trim().to_ascii_lowercase();
    match t.as_str() {
        "portrait" | "vertical" | "tall" => Some(Orientation::Portrait),
        "landscape" | "horizontal" | "wide" => Some(Orientation::Landscape),
        "square" => Some(Orientation::Square),
        _ => None,
    }
}

/// LLM が答えた絵の種類を読む（"any" や知らない値は None）。
fn parse_style(v: Option<&Value>) -> Option<Style> {
    let t = v?.as_str()?.trim().to_ascii_lowercase();
    match t.as_str() {
        "photo" | "photograph" | "photorealistic" | "realistic" | "real" => Some(Style::Photo),
        "illustration" | "anime" | "manga" | "drawing" | "painting" | "art" => Some(Style::Illustration),
        _ => None,
    }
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
            "think": false, // Qwen3.5 などは、考えるだけで何十秒もかかる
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

pub(crate) fn is_quality_tag(tag: &str) -> bool {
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
    let (body, note, orientation, style) = match (start, end) {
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
            (
                body,
                note,
                parse_orientation(v.get("orientation")),
                parse_style(v.get("style")),
            )
        }
        // JSON で返さなかった場合は、全体を本文として扱う
        _ => (content.trim().to_string(), None, None, None),
    };

    let body = if base.uses_tags() {
        let mut seen: Vec<String> = Vec::new();
        let tags: Vec<String> = body
            .split([',', '\n'])
            .map(|t| {
                let t = t.trim().trim_matches(['"', '.', '-', '*']).trim();
                // ワイルドカード（__name__）と LoRA の指定（<lora:name:1>）は、名前を変えずに残す
                if (t.len() > 4 && t.starts_with("__") && t.ends_with("__")) || t.starts_with('<') {
                    t.to_string()
                } else {
                    t.replace('_', " ")
                }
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
    Ok(Draft {
        body,
        note,
        orientation,
        style,
    })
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

/// 答えを待つ長さ（モデルの読み込みも入る）
const ANSWER: Duration = Duration::from_secs(600);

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
        .timeout(ANSWER) // 外付けの HDD にあるモデルは、読み込みだけで 5 分近くかかる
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

// ---- 日本語を英語にする（2026-12-22 ユーザー希望） ----

/// 訳してはいけない所（`__ワイルドカード__`・`{変数}`・`<lora:名前:0.8>`）を `[[1]]` の形の印に替える。
fn protect(text: &str) -> (String, Vec<String>) {
    let (mut out, mut kept, mut rest) = (String::new(), Vec::new(), text);
    while let Some(c) = rest.chars().next() {
        let end = match c {
            '_' if rest.starts_with("__") => rest[2..].find("__").map(|i| i + 4).filter(|&e| {
                let inner = &rest[2..e - 2];
                !inner.is_empty() && !inner.contains('\n') && inner.trim() == inner
            }),
            '{' => rest.find('}').map(|i| i + 1).filter(|&e| !rest[1..e].contains('{')),
            '<' => rest.find('>').map(|i| i + 1).filter(|&e| {
                rest[1..e].split_once(':').is_some_and(|(kind, _)| !kind.is_empty() && kind.chars().all(|c| c.is_ascii_alphabetic()))
            }),
            _ => None,
        };
        let n = end.unwrap_or(c.len_utf8());
        if end.is_some() {
            kept.push(rest[..n].to_string());
            out.push_str(&format!("[[{}]]", kept.len()));
        } else {
            out.push_str(&rest[..n]);
        }
        rest = &rest[n..];
    }
    (out, kept)
}

pub fn translate_system_prompt(base: BaseModel, kept: &[String]) -> String {
    let format = if base.uses_tags() {
        "Write it as comma-separated lowercase English tags, one idea per tag, in the order of the original."
    } else {
        "Write it as natural English sentences, in the order of the original."
    };
    let markers = if kept.is_empty() {
        String::new()
    } else {
        let list: Vec<String> = kept
            .iter()
            .enumerate()
            .map(|(i, k)| format!("[[{}]] = {}", i + 1, k.trim_matches(['_', '{', '}', '<', '>'])))
            .collect();
        format!(
            "\n- Markers such as [[1]] stand for words that must not change. Copy every marker exactly once, in the matching place.\
             \n- What the markers stand for: {}. Use this only to place them correctly.",
            list.join("; ")
        )
    };
    format!(
        "You are a translator for image-generation prompts. Translate the user's text into English.\n\
         {format}\n\
         Rules:\n\
         - Translate everything the user wrote, faithfully. Do not add, soften, omit or explain anything.\n\
         - Keep parts that are already English exactly as they are, in the same place. Keep weights such as (word:1.2).\n\
         - Output only the translated prompt. No quotes, no notes, no Japanese.{markers}"
    )
}

/// 訳すだけなので、決まった形（JSON）にさせず、続けて押したときに速いようにモデルを 5 分載せておく（生成を始めるときは `vram::comfy` が降ろす）。
fn build_translate_request(cfg: &LlmConfig, base: BaseModel, text: &str, kept: &[String]) -> Value {
    let mut payload = build_chat(cfg, &translate_system_prompt(base, kept), text, 0.2);
    if cfg.provider == LlmProvider::Ollama {
        if let Some(map) = payload.as_object_mut() {
            map.remove("format");
        }
        payload["keep_alive"] = json!("5m");
        payload["options"]["num_ctx"] = json!(4096);
        payload["options"]["num_predict"] = json!(2048);
    }
    payload
}

fn is_japanese(c: char) -> bool {
    matches!(c, '\u{3041}'..='\u{30ff}' | '\u{3400}'..='\u{9fff}' | '\u{ff66}'..='\u{ff9d}')
}

/// 答えを確かめて、印を元の言葉に戻す。断られた・訳し残した・印が消えたものは、プロンプトに入れない。
fn read_translation(content: &str, kept: &[String]) -> Result<String, LlmError> {
    let text = content.rsplit("</think>").next().unwrap_or("").trim().trim_matches(['"', '`']).trim();
    let lower = text.to_lowercase().replace('’', "'");
    if ["i'm sorry", "i am sorry", "sorry,", "i can't", "i cannot", "i'm unable", "i am unable", "i won't", "as an ai"].iter().any(|r| lower.starts_with(r)) {
        return Err(LlmError::Declined);
    }
    if text.is_empty() || text.chars().any(is_japanese) {
        return Err(LlmError::BadResponse("英語になりませんでした。もう一度試すか、設定の「作る」で別のモデルを選んでください".into()));
    }
    let mut out = text.to_string();
    for (i, k) in kept.iter().enumerate() {
        let mark = format!("[[{}]]", i + 1);
        if out.matches(&mark).count() != 1 {
            return Err(LlmError::BadResponse(format!("訳すときに {k} が抜けました。もう一度試してください")));
        }
        out = out.replace(&mark, k);
    }
    Ok(out)
}

/// プロンプトの日本語の所を英語にする。日本語がなければ、そのまま返す。
pub async fn translate(cfg: &LlmConfig, base: BaseModel, text: &str) -> Result<String, LlmError> {
    let (marked, kept) = protect(text.trim());
    if !marked.chars().any(is_japanese) {
        return Ok(text.trim().to_string());
    }
    let content = chat(cfg, build_translate_request(cfg, base, &marked, &kept)).await?;
    read_translation(&content, &kept)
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

// ---- 画像のレビュー（画像を読める LLM） ----

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Review {
    /// 指示どおりか・破綻がないかを合わせた 1〜5 の評価
    pub score: u8,
    /// 指示（本文）に沿っているか
    pub follows: bool,
    /// 見つけた問題（日本語、短く）
    pub issues: Vec<String>,
    /// ひとこと（日本語）
    pub note: String,
}

pub fn review_system_prompt() -> String {
    "You review images made by an image generation model.\n\
     Compare the image with the prompt that was used. Check whether the important elements of the prompt are present, \
     and look for defects: broken hands or fingers, extra or missing limbs, distorted faces or eyes, melted objects, \
     unreadable garbage text, and obvious artifacts.\n\
     Reply with JSON only: {\"score\": <1-5, 5 is best>, \"follows\": <true if the main elements are present>, \
     \"issues\": [\"<each problem as a short Japanese phrase>\"], \"note\": \"<one short Japanese sentence>\"}.\n\
     If there are no problems, use an empty list for issues. Do not invent problems you cannot see."
        .to_string()
}

/// 画像（PNG を base64 にしたもの）と本文から、レビューのリクエストを作る。
pub fn build_review_request(cfg: &LlmConfig, model: &str, prompt: &str, image_b64: &str) -> Value {
    let text = format!("Prompt used for this image:\n{}", prompt.trim());
    build_vision_request(cfg, model, &review_system_prompt(), &text, image_b64, 0.2)
}

/// 画像を読める LLM への頼み（指示・本文・画像 1 枚）。
pub fn build_vision_request(cfg: &LlmConfig, model: &str, system: &str, text: &str, image_b64: &str, temperature: f32) -> Value {
    match cfg.provider {
        LlmProvider::Ollama => json!({
            "model": model,
            "messages": [
                {"role": "system", "content": system},
                {"role": "user", "content": text, "images": [image_b64]},
            ],
            "stream": false,
            "format": "json",
            "keep_alive": if cfg.unload_after { "0" } else { "5m" },
            "options": {"temperature": temperature},
        }),
        LlmProvider::OpenAiCompatible => json!({
            "model": model,
            "messages": [
                {"role": "system", "content": system},
                {"role": "user", "content": [
                    {"type": "text", "text": text},
                    {"type": "image_url", "image_url": {"url": format!("data:image/png;base64,{image_b64}")}},
                ]},
            ],
            "temperature": temperature,
            "stream": false,
        }),
    }
}

/// レビューの応答を読む。点数は 1〜5 に収め、空の問題は捨てる。
pub fn parse_review(content: &str) -> Result<Review, LlmError> {
    let start = content
        .find('{')
        .ok_or_else(|| LlmError::BadResponse("JSON がありません".into()))?;
    let end = content
        .rfind('}')
        .filter(|&e| e > start)
        .ok_or_else(|| LlmError::BadResponse("JSON が閉じていません".into()))?;
    let v: Value = serde_json::from_str(&content[start..=end])
        .map_err(|e| LlmError::BadResponse(e.to_string()))?;
    let score = v
        .get("score")
        .and_then(|s| {
            s.as_f64()
                .or_else(|| s.as_str().and_then(|t| t.trim().parse().ok()))
        })
        .ok_or_else(|| LlmError::BadResponse("score がありません".into()))?;
    let issues: Vec<String> = match v.get("issues") {
        Some(Value::Array(a)) => a
            .iter()
            .filter_map(Value::as_str)
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .take(10)
            .collect(),
        Some(Value::String(s)) if !s.trim().is_empty() => vec![s.trim().to_string()],
        _ => Vec::new(),
    };
    Ok(Review {
        score: score.round().clamp(1.0, 5.0) as u8,
        follows: v
            .get("follows")
            .and_then(Value::as_bool)
            .unwrap_or(issues.is_empty()),
        issues,
        note: v
            .get("note")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_string(),
    })
}

/// 画像を LLM に見てもらう。`png` は送る前に長辺 768 画素に縮める（速さと VRAM のため）。
pub async fn review(
    cfg: &LlmConfig,
    model: &str,
    prompt: &str,
    png: &[u8],
) -> Result<Review, LlmError> {
    if model.trim().is_empty() {
        return Err(LlmError::NoModel);
    }
    let small = shrink_for_review(png).map_err(|e| LlmError::BadResponse(e.to_string()))?;
    use base64::Engine as _;
    let b64 = base64::engine::general_purpose::STANDARD.encode(small);
    let mut cfg = cfg.clone();
    cfg.model = model.to_string();
    let content = chat(&cfg, build_review_request(&cfg, model, prompt, &b64)).await?;
    parse_review(&content)
}

/// レビューに送る大きさ（長辺 768 画素）の PNG にする。生成情報は送らない。
pub fn shrink_for_review(png: &[u8]) -> Result<Vec<u8>, crate::export::ExportError> {
    let img = crate::export::decode(png)?;
    let (w, h) = crate::export::fit_long_edge(
        img.width(),
        img.height(),
        img.width().max(img.height()).min(768),
    );
    crate::export::encode_png(&crate::export::resize(img, w, h), &[])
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

/// 焼いたときのプロンプトを、品質タグ（Kiln が足したものなど）と本文に分ける。
/// 本文だけを LLM に直してもらい、品質タグはあとで前に戻す。品質タグがなければ、全体を本文として返す。
pub fn split_quality(positive: &str) -> (Vec<String>, String) {
    let parts: Vec<&str> = positive
        .split(',')
        .map(str::trim)
        .filter(|t| !t.is_empty())
        .collect();
    let (quality, body): (Vec<&str>, Vec<&str>) = parts.into_iter().partition(|t| is_quality_tag(t));
    if quality.is_empty() {
        return (Vec::new(), positive.trim().to_string());
    }
    (
        quality.iter().map(|t| t.to_string()).collect(),
        body.join(", "),
    )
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

// ---- VRAM を空ける ----

/// Ollama の `/api/ps` の応答から、いま読み込まれているモデルの名前。
fn loaded_models(body: &Value) -> Vec<String> {
    body.get("models")
        .and_then(Value::as_array)
        .map(|a| {
            a.iter()
                .filter_map(|m| m.get("name").or_else(|| m.get("model"))?.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default()
}

/// Ollama のモデルの名前が同じか（`qwen3` と `qwen3:latest` は同じ）。
fn same_model(a: &str, b: &str) -> bool {
    let norm = |s: &str| {
        let s = s.trim().to_ascii_lowercase();
        if s.contains(':') { s } else { format!("{s}:latest") }
    };
    norm(a) == norm(b)
}

/// Ollama にいま読み込まれているモデルのうち、`models` にあるものを VRAM から降ろす（`keep_alive: 0`）。
/// 降ろしたモデルの名前を返す。Ollama 以外（LM Studio など）では何もしない。
pub async fn unload_loaded(cfg: &LlmConfig, models: &[String]) -> Result<Vec<String>, LlmError> {
    if !matches!(cfg.provider, LlmProvider::Ollama) || models.is_empty() {
        return Ok(Vec::new());
    }
    let http = reqwest::Client::builder()
        .no_proxy()
        .timeout(Duration::from_secs(15))
        .build()
        .expect("HTTP クライアントの初期化");
    let body: Value = http
        .get(url(cfg, "/api/ps"))
        .send()
        .await
        .map_err(|e| LlmError::Unreachable(e.to_string()))?
        .json()
        .await
        .map_err(|e| LlmError::BadResponse(e.to_string()))?;
    let mut done = Vec::new();
    for name in loaded_models(&body) {
        if !models.iter().any(|m| same_model(m, &name)) {
            continue;
        }
        let res = http
            .post(url(cfg, "/api/generate"))
            .json(&json!({ "model": name, "keep_alive": 0 }))
            .send()
            .await
            .map_err(|e| LlmError::Unreachable(e.to_string()))?;
        if res.status().is_success() {
            done.push(name);
        }
    }
    Ok(done)
}

// ---- ろくろの動きの指示 ----

/// 動きの案 1 つ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct MotionIdea {
    /// 英語の動きのプロンプト
    pub motion: String,
    /// 画面に出す日本語の要約
    pub summary_ja: String,
}

pub fn motion_system_prompt() -> String {
    "You write motion prompts for an image-to-video model (Wan 2.2). The video starts from the given image and lasts about 5 seconds.\n\
     Look at the image and propose 3 different, restrained motions that fit it. Each motion is one or two English sentences that describe: \
     what the main subject does (small natural movement), how the camera moves (slow push in, pull back, pan, orbit, or static), \
     and what moves in the scene (wind, light, water, hair, clothes). Keep the subject and the style of the image; do not add new people or objects. \
     Do not describe the image itself at length.\n\
     Reply with JSON only: {\"ideas\": [{\"motion\": \"<English motion prompt>\", \"summary_ja\": \"<short Japanese summary, under 40 characters>\"}, ...]}"
        .to_string()
}

/// 動きの案を頼むリクエスト（画像と、あれば元のプロンプト）。
pub fn build_motion_request(cfg: &LlmConfig, model: &str, source_prompt: &str, image_b64: &str) -> Value {
    let text = if source_prompt.trim().is_empty() {
        "Propose 3 motions for this image.".to_string()
    } else {
        format!(
            "The image was made with this prompt:\n{}\n\nPropose 3 motions for this image.",
            source_prompt.trim()
        )
    };
    build_vision_request(cfg, model, &motion_system_prompt(), &text, image_b64, 0.7)
}

fn json_object(content: &str) -> Result<Value, LlmError> {
    let start = content
        .find('{')
        .ok_or_else(|| LlmError::BadResponse("JSON がありません".into()))?;
    let end = content
        .rfind('}')
        .filter(|&e| e > start)
        .ok_or_else(|| LlmError::BadResponse("JSON が閉じていません".into()))?;
    serde_json::from_str(&content[start..=end]).map_err(|e| LlmError::BadResponse(e.to_string()))
}

/// 動きの案を読む（ideas の配列。1 つだけの形・motion だけの形も受ける）。空の案は捨て、3 つまで。
pub fn parse_motions(content: &str) -> Result<Vec<MotionIdea>, LlmError> {
    let v = json_object(content)?;
    let list: Vec<Value> = match v.get("ideas").or_else(|| v.get("motions")) {
        Some(Value::Array(a)) => a.clone(),
        _ if v.get("motion").is_some() => vec![v.clone()],
        _ => Vec::new(),
    };
    let ideas: Vec<MotionIdea> = list
        .iter()
        .filter_map(|x| {
            let motion = match x {
                Value::String(s) => s.trim().to_string(),
                _ => x.get("motion").and_then(Value::as_str)?.trim().to_string(),
            };
            if motion.is_empty() {
                return None;
            }
            let summary_ja = x
                .get("summary_ja")
                .or_else(|| x.get("summary"))
                .and_then(Value::as_str)
                .unwrap_or("")
                .trim()
                .to_string();
            Some(MotionIdea { motion, summary_ja })
        })
        .take(3)
        .collect();
    if ideas.is_empty() {
        return Err(LlmError::BadResponse("動きの案がありません".into()));
    }
    Ok(ideas)
}

/// 画像を見て、動きの案を 3 つ出す。`png` は送る前に長辺 768 画素に縮める。
pub async fn suggest_motions(
    cfg: &LlmConfig,
    model: &str,
    source_prompt: &str,
    png: &[u8],
) -> Result<Vec<MotionIdea>, LlmError> {
    if model.trim().is_empty() {
        return Err(LlmError::NoModel);
    }
    let small = shrink_for_review(png).map_err(|e| LlmError::BadResponse(e.to_string()))?;
    use base64::Engine as _;
    let b64 = base64::engine::general_purpose::STANDARD.encode(small);
    let mut cfg = cfg.clone();
    cfg.model = model.to_string();
    let content = chat(&cfg, build_motion_request(&cfg, model, source_prompt, &b64)).await?;
    parse_motions(&content)
}

pub fn motion_translate_system_prompt() -> String {
    "You turn a Japanese description of how a picture should move into an English motion prompt for an image-to-video model (Wan 2.2, about 5 seconds). \
     Write one or two English sentences covering the subject's movement, the camera movement and the movement in the scene, as the user asked. Keep it restrained.\n\
     Reply with JSON only: {\"motion\": \"<English motion prompt>\", \"summary_ja\": \"<short Japanese summary>\"}"
        .to_string()
}

/// 日本語の動きの指示を、英語の動きのプロンプトにする（本文づくりの LLM を使う）。
pub async fn translate_motion(cfg: &LlmConfig, japanese: &str) -> Result<MotionIdea, LlmError> {
    if japanese.trim().is_empty() {
        return Err(LlmError::BadResponse("動きの指示が空です".into()));
    }
    let content = chat(
        cfg,
        build_chat(cfg, &motion_translate_system_prompt(), japanese.trim(), 0.3),
    )
    .await?;
    parse_motions(&content).map(|mut v| v.remove(0))
}

// ---- 分析の要点（2026-11-19） ----

/// 分析の集計から LLM が書いた要点と、次に試すこと。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct InsightSummary {
    pub points: Vec<String>,
    pub next: Vec<String>,
}

pub fn insight_system_prompt() -> String {
    "あなたは画像生成（Stable Diffusion 系のモデルを ComfyUI で使う）の設定の分析を手伝うアシスタントです。\
     ユーザーが焼いた画像の集計を読み、日本語で要点と次に試すことを書きます。\n\
     守ること:\n\
     - 集計にある数字と名前だけを使う。集計にない数字・モデル名・LoRA 名・タグを作らない\n\
     - 「はっきり効いているもの」を中心に書く。「まだはっきりしない」ものは、試す候補としてだけ触れる\n\
     - 因果は言い切らない（「〜を使うと残りやすい傾向」のように）。「残る」は棄却されずに残ること\n\
     - 要点は 3〜5 個、次に試すことは 2〜3 個。どれも 1〜2 文で、根拠の数字（何ポイント・何枚）を添える\n\
     JSON だけを返す: {\"points\": [\"要点\", ...], \"next\": [\"次に試すこと\", ...]}"
        .to_string()
}

/// 要点の応答を読む（空の項目は捨てる。要点が 1 つもなければ読めなかったとする）
pub fn parse_insight_summary(content: &str) -> Result<InsightSummary, LlmError> {
    let v = json_object(content)?;
    let list = |k: &str| -> Vec<String> {
        v.get(k)
            .and_then(Value::as_array)
            .map(|a| a.iter().filter_map(Value::as_str).map(|s| s.trim().to_string()).filter(|s| !s.is_empty()).take(6).collect())
            .unwrap_or_default()
    };
    let out = InsightSummary { points: list("points"), next: list("next") };
    if out.points.is_empty() {
        return Err(LlmError::BadResponse("要点がありません".into()));
    }
    Ok(out)
}

/// 分析の集計（insight::facts）から、要点と次に試すことを書いてもらう（本文づくりの LLM を使う）
pub async fn summarize_insight(cfg: &LlmConfig, facts: &str) -> Result<InsightSummary, LlmError> {
    let content = chat(cfg, build_insight_request(cfg, facts)).await?;
    parse_insight_summary(&content)
}

/// 集計は長く、考えてから答えるモデル（Qwen3.5 など）は、考えるだけで Ollama の既定の枠（4096）を使い切って答えが空になる。
/// 考えずに答えさせ、枠も広げる（OpenAI 互換は、枠をサーバーが決める）
pub fn build_insight_request(cfg: &LlmConfig, facts: &str) -> Value {
    let mut payload = build_chat(cfg, &insight_system_prompt(), facts, 0.3);
    if cfg.provider == LlmProvider::Ollama {
        payload["options"]["num_ctx"] = json!(8192);
    }
    payload
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn insight_does_not_think_and_has_room() {
        let mut cfg = LlmConfig { model: "m".into(), provider: LlmProvider::Ollama, ..Default::default() };
        let r = build_insight_request(&cfg, "集計");
        assert_eq!((&r["think"], &r["options"]["num_ctx"]), (&json!(false), &json!(8192)));
        cfg.provider = LlmProvider::OpenAiCompatible;
        let r = build_insight_request(&cfg, "集計");
        assert!(r.get("think").is_none() && r.get("options").is_none());
    }

    #[test]
    fn reads_insight_summary_and_drops_empty_items() {
        let s = parse_insight_summary("<think>…</think>{\"points\": [\" LoRA「a」は残りやすい \", \"\"], \"next\": [\"強さ 0.6 を試す\", 3]}").unwrap();
        assert_eq!(s.points, vec!["LoRA「a」は残りやすい"]);
        assert_eq!(s.next, vec!["強さ 0.6 を試す"]);
        assert!(parse_insight_summary("{\"points\": [], \"next\": [\"x\"]}").is_err());
        assert!(parse_insight_summary("わかりません").is_err());
    }

    #[test]
    fn reads_loaded_ollama_models_and_matches_names() {
        let body = json!({"models": [
            {"name": "qwen3:8b", "model": "qwen3:8b", "size_vram": 5_000_000_000u64},
            {"model": "gemma3:latest"},
        ]});
        assert_eq!(loaded_models(&body), ["qwen3:8b", "gemma3:latest"]);
        assert!(loaded_models(&json!({})).is_empty());
        assert!(same_model("gemma3", "gemma3:latest"));
        assert!(same_model(" Qwen3:8B ", "qwen3:8b"));
        assert!(!same_model("qwen3:8b", "qwen3:4b"));
        assert!(!same_model("qwen3", "qwen3:8b"));
    }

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
    fn builds_review_requests_with_the_image() {
        let ollama = LlmConfig {
            model: "text".into(),
            ..Default::default()
        };
        let r = build_review_request(&ollama, "qwen2.5vl:7b", "1girl, rain", "QUJD");
        assert_eq!(r["model"], "qwen2.5vl:7b");
        assert_eq!(r["messages"][1]["images"][0], "QUJD");
        let oa = LlmConfig {
            provider: LlmProvider::OpenAiCompatible,
            ..ollama
        };
        let r = build_review_request(&oa, "vl", "1girl", "QUJD");
        assert_eq!(
            r["messages"][1]["content"][1]["image_url"]["url"],
            "data:image/png;base64,QUJD"
        );
    }

    #[test]
    fn parses_reviews_leniently() {
        let r = parse_review(r#"{"score": 4.6, "follows": true, "issues": ["左手の指が6本", ""], "note": "ほぼ指示どおり"}"#).unwrap();
        assert_eq!((r.score, r.follows, r.issues.len()), (5, true, 1));
        let r = parse_review(r#"ok {"score": "0", "issues": "傘がない"}"#).unwrap();
        assert_eq!(
            (r.score, r.follows, r.issues[0].as_str()),
            (1, false, "傘がない")
        );
        assert!(parse_review(r#"{"note": "x"}"#).is_err());
    }

    #[test]
    fn shrinks_images_before_sending() {
        let big = crate::export::encode_png(
            &image::DynamicImage::new_rgb8(1600, 800),
            &[("prompt".into(), "secret".into())],
        )
        .unwrap();
        let small = shrink_for_review(&big).unwrap();
        let img = crate::export::decode(&small).unwrap();
        assert_eq!((img.width(), img.height()), (768, 384));
        assert!(
            crate::metadata::read_text_chunks(&small)
                .unwrap()
                .is_empty(),
            "生成情報は送らない"
        );
    }

    #[test]
    fn system_prompt_depends_on_base_model() {
        assert!(system_prompt(BaseModel::Illustrious).contains("Danbooru"));
        assert!(system_prompt(BaseModel::Flux).contains("natural English sentences"));
    }

    #[test]
    fn translation_keeps_what_must_not_change() {
        let (marked, kept) = protect("赤い傘、__天気__、{場所}、<lora:架空:0.8>、(逆光:1.2)、a_b __ {x");
        assert_eq!(marked, "赤い傘、[[1]]、[[2]]、[[3]]、(逆光:1.2)、a_b __ {x");
        assert_eq!(kept, ["__天気__", "{場所}", "<lora:架空:0.8>"]);
        assert_eq!(
            read_translation("<think>…</think>\"red umbrella, [[1]], [[2]], (backlight:1.2), [[3]]\"", &kept).unwrap(),
            "red umbrella, __天気__, {場所}, (backlight:1.2), <lora:架空:0.8>"
        );
        assert!(read_translation("red umbrella, [[1]], [[3]]", &kept).is_err(), "印が消えた");
        assert!(read_translation("red 傘", &[]).is_err(), "訳し残し");
        assert!(matches!(read_translation("I’m sorry, but I can’t help.", &[]), Err(LlmError::Declined)));
        assert!(translate_system_prompt(BaseModel::Sdxl, &kept).contains("[[2]] = 場所"));
        assert!(translate_system_prompt(BaseModel::QwenImage, &[]).contains("natural English sentences"));
    }

    #[test]
    fn translation_answers_in_plain_text_and_stays_loaded() {
        let cfg = LlmConfig { model: "m".into(), ..Default::default() };
        let r = build_translate_request(&cfg, BaseModel::Sdxl, "赤い傘", &[]);
        assert!(r.get("format").is_none());
        assert_eq!((&r["think"], &r["keep_alive"]), (&json!(false), &json!("5m")));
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
        assert_eq!((d.orientation, d.style), (None, None));
    }

    #[test]
    fn reads_the_frame_and_the_kind_of_picture() {
        let d = parse_draft(
            r#"{"body": "1girl, beach", "orientation": "Landscape", "style": "photo", "note": "海辺"}"#,
            BaseModel::Sdxl,
        )
        .unwrap();
        assert_eq!(
            (d.orientation, d.style),
            (Some(Orientation::Landscape), Some(Style::Photo))
        );
        let d = parse_draft(
            r#"{"body": "1girl", "orientation": "tall", "style": "anime"}"#,
            BaseModel::Illustrious,
        )
        .unwrap();
        assert_eq!(
            (d.orientation, d.style),
            (Some(Orientation::Portrait), Some(Style::Illustration))
        );
        // どちらでもよい・知らない値・文字列でない値は、分からないとして本文だけ使う
        let d = parse_draft(
            r#"{"body": "1girl", "orientation": "diagonal", "style": "any"}"#,
            BaseModel::Illustrious,
        )
        .unwrap();
        assert_eq!((d.body.as_str(), d.orientation, d.style), ("1girl", None, None));
        let d = parse_draft(r#"{"body": "1girl", "orientation": 3, "style": null}"#, BaseModel::Illustrious).unwrap();
        assert_eq!((d.orientation, d.style), (None, None));
        assert!(system_prompt(BaseModel::Illustrious).contains("\"orientation\""));
    }

    #[test]
    fn keeps_wildcards_and_lora_names_as_written() {
        let d = parse_draft(
            r#"{"body": "1girl, __hair_color__, <lora:my_style:0.8>, long_hair"}"#,
            BaseModel::Illustrious,
        )
        .unwrap();
        assert_eq!(d.body, "1girl, __hair_color__, <lora:my_style:0.8>, long hair");
    }

    #[test]
    fn splits_quality_tags_from_the_body() {
        assert_eq!(
            split_quality("masterpiece, best quality, very aesthetic, 1girl, rain"),
            (
                vec!["masterpiece".to_string(), "best quality".into(), "very aesthetic".into()],
                "1girl, rain".to_string()
            )
        );
        assert_eq!(
            split_quality("score_9, score_8_up, 1girl, smile"),
            (vec!["score_9".to_string(), "score_8_up".into()], "1girl, smile".to_string())
        );
        // 品質タグのない文章は、そのまま本文
        assert_eq!(
            split_quality(" A cabin in fog, at dawn. "),
            (Vec::<String>::new(), "A cabin in fog, at dawn.".to_string())
        );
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

    #[test]
    fn reads_motion_ideas() {
        let v = parse_motions(r#"ok {"ideas": [{"motion": "She blinks, the camera slowly pushes in.", "summary_ja": "瞬きして、ゆっくり寄る"}, {"motion": " "}, {"motion": "Hair sways in the wind.", "summary": "髪がなびく"}, {"motion": "a"}, {"motion": "b"}]}"#).unwrap();
        assert_eq!(v.len(), 3);
        assert_eq!(v[0].summary_ja, "瞬きして、ゆっくり寄る");
        assert_eq!(v[1].summary_ja, "髪がなびく");
        let one = parse_motions(r#"{"motion": "Static camera, leaves fall.", "summary_ja": "葉が落ちる"}"#).unwrap();
        assert_eq!(one[0].motion, "Static camera, leaves fall.");
        assert!(parse_motions(r#"{"ideas": []}"#).is_err());
        assert!(parse_motions("no json").is_err());
    }

    #[test]
    fn the_motion_request_carries_the_image_and_prompt() {
        let cfg = LlmConfig::default();
        let r = build_motion_request(&cfg, "vision", "1girl, smile", "QUJD");
        let text = r.to_string();
        assert!(text.contains("1girl, smile"));
        assert!(text.contains("QUJD"));
        assert!(text.contains("image-to-video"));
    }
}
