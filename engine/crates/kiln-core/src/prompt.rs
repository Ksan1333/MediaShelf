//! プロンプトの仕上げ。
//!
//! 品質タグとネガティブプロンプトは LLM に任せず、ベースモデル別のプリセットで確実に付ける。
//! LLM が作るのは本文（何を描くか）だけ。

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum BaseModel {
    Sd15,
    Sdxl,
    Pony,
    Illustrious,
    Flux,
    /// Z-Image（Turbo）。ネガティブは効かない
    ZImage,
    /// Qwen-Image-2.1
    QwenImage,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Orientation {
    Portrait,
    Landscape,
    Square,
}

impl BaseModel {
    /// タグ列で書くモデルか（Flux・Z-Image・Qwen-Image-2.1 は自然文）。
    pub fn uses_tags(self) -> bool {
        !matches!(self, BaseModel::Flux | BaseModel::ZImage | BaseModel::QwenImage)
    }

    pub fn quality_tags(self) -> &'static [&'static str] {
        match self {
            BaseModel::Pony => &["score_9", "score_8_up", "score_7_up"],
            BaseModel::Illustrious => &["masterpiece", "best quality", "very aesthetic"],
            BaseModel::Sdxl | BaseModel::Sd15 => &["masterpiece", "best quality"],
            BaseModel::Flux | BaseModel::ZImage | BaseModel::QwenImage => &[],
        }
    }

    pub fn default_negative(self) -> &'static [&'static str] {
        const COMMON: &[&str] = &[
            "lowres",
            "bad anatomy",
            "bad hands",
            "extra fingers",
            "blurry",
            "jpeg artifacts",
            "watermark",
            "text",
        ];
        const PONY: &[&str] = &[
            "score_4",
            "score_5",
            "score_6",
            "lowres",
            "bad anatomy",
            "bad hands",
            "extra fingers",
            "blurry",
            "jpeg artifacts",
            "watermark",
            "text",
        ];
        match self {
            BaseModel::Flux | BaseModel::ZImage | BaseModel::QwenImage => &[],
            BaseModel::Pony => PONY,
            _ => COMMON,
        }
    }

    /// 構図に合う推奨解像度。
    pub fn resolution(self, o: Orientation) -> (u32, u32) {
        let (long, short, square) = match self {
            BaseModel::Sd15 => (768, 512, 512),
            _ => (1216, 832, 1024),
        };
        match o {
            Orientation::Portrait => (short, long),
            Orientation::Landscape => (long, short),
            Orientation::Square => (square, square),
        }
    }
}

/// `tags` のうち本文にまだないものを、本文の先頭に足す（キャラクターシートを使うとき）。
/// 本文がタグでなく文章（Flux など）でも、先頭に足すだけなので壊れない。
pub fn prepend_tags(body: &str, tags: &str) -> String {
    let present: Vec<String> = split_tags(body);
    let mut add: Vec<String> = Vec::new();
    for t in tags
        .split([',', '\n'])
        .map(str::trim)
        .filter(|t| !t.is_empty())
    {
        let n = normalize_tag(t);
        if !present.contains(&n) && !add.iter().any(|a| normalize_tag(a) == n) {
            add.push(t.to_string());
        }
    }
    let body = body.trim().trim_matches(',').trim();
    match (add.is_empty(), body.is_empty()) {
        (true, _) => body.to_string(),
        (false, true) => add.join(", "),
        (false, false) => format!("{}, {}", add.join(", "), body),
    }
}

/// タグを比較用の形にそろえる（小文字、アンダースコアを空白に、重み表記を外す）。
pub fn normalize_tag(raw: &str) -> String {
    let mut t = raw.trim();
    // (tag:1.2) や ((tag)) の括弧と重みを外す
    t = t
        .trim_start_matches(['(', '['])
        .trim_end_matches([')', ']']);
    if let Some((head, tail)) = t.rsplit_once(':') {
        if tail.trim().parse::<f32>().is_ok() {
            t = head;
        }
    }
    t.trim().to_lowercase().replace('_', " ")
}

/// カンマ区切りのプロンプトをタグの一覧にする。LoRA 指定、変数、ワイルドカードは除く。
pub fn split_tags(prompt: &str) -> Vec<String> {
    prompt
        .split([',', '\n'])
        .map(str::trim)
        .filter(|t| !t.is_empty())
        .filter(|t| !(t.starts_with("<lora:") || t.starts_with('{') || t.starts_with("__")))
        .map(normalize_tag)
        .filter(|t| !t.is_empty())
        .collect()
}

/// プロンプトがタグの並び（カンマで区切った短い語）か、文章かを見分ける。
/// 3 つ以上に区切れていて、1 つの区切りが平均 4 語以下ならタグとみなす。
pub fn looks_like_tags(prompt: &str) -> bool {
    let parts: Vec<&str> = prompt
        .split([',', '\n'])
        .map(str::trim)
        .filter(|t| !t.is_empty())
        .collect();
    if parts.len() < 3 {
        return false;
    }
    let words: usize = parts.iter().map(|p| p.split_whitespace().count()).sum();
    words as f32 / parts.len() as f32 <= 4.0
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Composed {
    pub positive: String,
    pub negative: String,
    /// 自動で先頭に付けた品質タグ（画面で差分として見せる）
    pub added_quality: Vec<String>,
    /// 本文と矛盾したためネガティブから外したタグ
    pub removed_from_negative: Vec<String>,
}

/// 本文に品質タグとネガティブプロンプトを補う。
pub fn compose(body: &str, base: BaseModel, extra_negative: &[&str]) -> Composed {
    let body = body.trim().trim_matches(',').trim();
    let body_tags = split_tags(body);

    let added_quality: Vec<String> = base
        .quality_tags()
        .iter()
        .filter(|q| !body_tags.contains(&normalize_tag(q)))
        .map(|q| q.to_string())
        .collect();

    let positive = match (added_quality.is_empty(), body.is_empty()) {
        (true, _) => body.to_string(),
        (false, true) => added_quality.join(", "),
        (false, false) => format!("{}, {}", added_quality.join(", "), body),
    };

    let mut negative: Vec<String> = Vec::new();
    let mut removed = Vec::new();
    for tag in base.default_negative().iter().chain(extra_negative) {
        let norm = normalize_tag(tag);
        if body_tags.contains(&norm) {
            if !removed.contains(&tag.to_string()) {
                removed.push(tag.to_string());
            }
        } else if !negative.iter().any(|n| normalize_tag(n) == norm) {
            negative.push(tag.to_string());
        }
    }

    Composed {
        positive,
        negative: negative.join(", "),
        added_quality,
        removed_from_negative: removed,
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn tells_tags_from_sentences() {
        use super::looks_like_tags;
        assert!(looks_like_tags("1girl, long hair, rain, night"));
        assert!(looks_like_tags(
            "photo of a young woman by a cafe window, reading a book, soft window light, warm tones, 50mm"
        ));
        assert!(!looks_like_tags("A cabin in fog at dawn, warm light."));
        assert!(!looks_like_tags(
            "A young woman reading by the window, soft light, in the style of an old film photo."
        ));
        assert!(!looks_like_tags(""));
    }

    #[test]
    fn prepends_only_missing_character_tags() {
        use super::prepend_tags;
        assert_eq!(
            prepend_tags(
                "1girl, rain, Silver_Hair",
                "1girl, silver hair, red eyes, red eyes"
            ),
            "red eyes, 1girl, rain, Silver_Hair"
        );
        assert_eq!(prepend_tags("", "1girl, red eyes"), "1girl, red eyes");
        assert_eq!(prepend_tags("1girl, rain", " , "), "1girl, rain");
    }

    use super::*;

    #[test]
    fn normalizes_weights_and_underscores() {
        assert_eq!(normalize_tag("(Wet_Hair:1.2)"), "wet hair");
        assert_eq!(normalize_tag("((rain))"), "rain");
        assert_eq!(normalize_tag("score_9"), "score 9");
        assert_eq!(normalize_tag(" 1girl "), "1girl");
    }

    #[test]
    fn split_skips_lora_variables_and_wildcards() {
        let tags = split_tags("1girl, <lora:rain-light:0.6>, {髪型}, __expression__, night");
        assert_eq!(tags, vec!["1girl", "night"]);
    }

    #[test]
    fn adds_quality_tags_for_illustrious() {
        let c = compose("1girl, rain, night", BaseModel::Illustrious, &[]);
        assert_eq!(
            c.positive,
            "masterpiece, best quality, very aesthetic, 1girl, rain, night"
        );
        assert_eq!(c.added_quality.len(), 3);
        assert!(c.negative.starts_with("lowres, bad anatomy"));
    }

    #[test]
    fn does_not_duplicate_existing_quality_tags() {
        let c = compose("masterpiece, 1girl", BaseModel::Illustrious, &[]);
        assert_eq!(c.added_quality, vec!["best quality", "very aesthetic"]);
        assert_eq!(c.positive.matches("masterpiece").count(), 1);
    }

    #[test]
    fn removes_negative_tags_that_conflict_with_body() {
        let c = compose("1girl, monochrome, text", BaseModel::Sdxl, &["monochrome"]);
        assert!(!c.negative.contains("monochrome"));
        assert!(!c.negative.split(", ").any(|t| t == "text"));
        assert_eq!(c.removed_from_negative, vec!["text", "monochrome"]);
    }

    #[test]
    fn flux_gets_no_tags() {
        let c = compose("A small cabin in a misty forest", BaseModel::Flux, &[]);
        assert_eq!(c.positive, "A small cabin in a misty forest");
        assert_eq!(c.negative, "");
        assert!(!BaseModel::Flux.uses_tags());
    }

    #[test]
    fn pony_uses_score_tags() {
        let c = compose("1girl", BaseModel::Pony, &[]);
        assert!(c.positive.starts_with("score_9, score_8_up, score_7_up"));
        assert!(c.negative.starts_with("score_4"));
    }

    #[test]
    fn resolutions_follow_orientation() {
        assert_eq!(
            BaseModel::Illustrious.resolution(Orientation::Portrait),
            (832, 1216)
        );
        assert_eq!(
            BaseModel::Sdxl.resolution(Orientation::Landscape),
            (1216, 832)
        );
        assert_eq!(BaseModel::Sd15.resolution(Orientation::Square), (512, 512));
    }

    #[test]
    fn empty_body_still_gets_quality() {
        assert_eq!(
            compose("  ", BaseModel::Sdxl, &[]).positive,
            "masterpiece, best quality"
        );
    }
}
