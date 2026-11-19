//! LoRA のジャンル（絵柄・キャラ・服装・ポーズなど）。焼成の画面の「焼き方」の LoRA の欄と、LoRA を選ぶ一覧で、
//! ジャンルごとに分けて出す（夜なべの「LoRA のグループから」でも、ジャンルごとに読み込める）。
//!
//! 決め方: 手で決めたもの（設定の `lora_genres`。画面の側で先に見る）→ Civitai のカテゴリー（付随情報の `tags`）→ 名前とトリガー語。
//! ここは自動で決める部分。Civitai の「concept」は広すぎる（画質の調整・シチュエーション・効果がみな入る）ので、
//! concept だけで決まるときは、名前から分かるジャンルを先に使う。

use crate::models::Sidecar;

/// 決まったジャンル（この順に並べる）。画面の `src/lib/genre.ts` も同じ順。
/// 自分で作ったジャンル（「キャラ（作品名）」など）は、設定の `lora_genres` にだけある。
pub const GENRES: [&str; 12] = [
    "絵柄",
    "キャラ",
    "服装",
    "ポーズ",
    "表情",
    "構図",
    "背景",
    "もの",
    "効果",
    "画質・調整",
    "シチュエーション",
    "その他",
];

/// Civitai のタグ（カテゴリーが 1 つ入っている）→ ジャンル。上から順に見て、先に当たったものを使う。
/// キャラの LoRA に clothing が付いていてもキャラ。「Detail Tweaker」のように concept でも detail が付けば画質・調整
const TAG_RULES: &[(&[&str], &str)] = &[
    (&["character", "celebrity"], "キャラ"),
    (&["style", "art style", "artist style", "artstyle"], "絵柄"),
    (&["clothing", "outfit", "costume"], "服装"),
    (&["poses", "pose", "action"], "ポーズ"),
    (&["background", "buildings", "scenery", "landscape"], "背景"),
    (&["objects", "vehicle", "animal", "assets"], "もの"),
    (&["expression", "facial expression"], "表情"),
    (&["composition", "camera angle", "perspective"], "構図"),
    (&["lighting", "light", "effect", "effects"], "効果"),
    (&["tool", "slider", "enhancer", "detail", "detailed", "details"], "画質・調整"),
    (&["concept"], "シチュエーション"),
];

/// 名前（Civitai のモデル名・版の名前・ファイル名）の語 → ジャンル。上から順に見る。
/// 英語は語の切れ目で見る（pose が purpose・exposed に、light が highlight に当たらないように）。日本語はそのまま探す
const NAME_RULES: &[(&[&str], &str)] = &[
    (&["style", "styles", "artstyle", "art style", "画風", "絵柄"], "絵柄"),
    (&["character", "characters", "キャラ"], "キャラ"),
    (
        &["outfit", "outfits", "costume", "costumes", "clothes", "clothing", "uniform", "swimsuit", "衣装", "服装"],
        "服装",
    ),
    (&["pose", "poses", "posing", "ポーズ"], "ポーズ"),
    (&["expression", "expressions", "表情"], "表情"),
    (&["composition", "camera angle", "構図", "アングル"], "構図"),
    (&["background", "backgrounds", "scenery", "landscape", "背景", "風景"], "背景"),
    (&["lighting", "light", "glow", "effect", "effects", "エフェクト"], "効果"),
    (&["detail", "details", "detailer", "tweaker", "slider", "enhancer", "画質"], "画質・調整"),
    (&["concept", "situation", "シチュエーション"], "シチュエーション"),
];

/// LoRA のジャンルを自動で決める（分からなければ None）。`name` は ComfyUI で指定する名前か、ファイルの場所
pub fn auto_genre(name: &str, sidecar: Option<&Sidecar>) -> Option<&'static str> {
    let file = file_stem(name);
    let (text, trained): (String, &[String]) = match sidecar {
        Some(s) => (format!("{} {} {file}", s.model_name, s.version_name), &s.trained_words),
        None => (file.to_string(), &[]),
    };
    match sidecar.and_then(|s| s.tags.as_deref()).and_then(tag_genre) {
        Some((g, true)) => Some(g),
        weak => name_genre(&text, trained).or(weak.map(|(g, _)| g)),
    }
}

/// Civitai のタグからジャンルを決める。2 つ目は確かさ（concept だけで決まったときは弱い）
fn tag_genre(tags: &[String]) -> Option<(&'static str, bool)> {
    let lower: Vec<String> = tags.iter().map(|t| t.trim().to_lowercase()).collect();
    TAG_RULES
        .iter()
        .find(|(list, _)| list.iter().any(|w| lower.iter().any(|t| t == w)))
        .map(|(_, g)| (*g, *g != "シチュエーション"))
}

/// 名前とトリガー語からジャンルを決める
fn name_genre(text: &str, trained: &[String]) -> Option<&'static str> {
    let words = words_of(text);
    let lower = text.to_lowercase();
    let hit = |list: &[&str]| {
        list.iter().any(|w| {
            if w.is_ascii() {
                words.contains(&format!(" {w} "))
            } else {
                lower.contains(w)
            }
        })
    };
    let tags = trained_tags(trained);
    // 絵柄: 名前に style など。トリガー語が絵師のタグ（Anima の「@名前」・「artist:名前」）なら絵柄
    if hit(NAME_RULES[0].0) || tags.iter().any(|t| t.starts_with('@') || t.starts_with("artist:")) {
        return Some("絵柄");
    }
    // キャラ: 名前に character など。トリガー語に髪や目（long hair・blue eyes など）があれば、その人の見た目を覚えた LoRA
    if hit(NAME_RULES[1].0) || tags.iter().any(|t| looks(t)) {
        return Some("キャラ");
    }
    NAME_RULES[2..].iter().find(|(list, _)| hit(list)).map(|(_, g)| *g)
}

/// 見た目を表すタグ（キャラの LoRA のトリガー語によく入る）
fn looks(t: &str) -> bool {
    t.ends_with(" hair")
        || t.ends_with(" eyes")
        || matches!(t, "twintails" | "ponytail" | "side ponytail" | "bangs" | "ahoge" | "braid")
}

/// トリガー語を 1 つずつに（「a, b | c」のように 1 つの欄に並べてあることも多い）。小文字にする
fn trained_tags(trained: &[String]) -> Vec<String> {
    trained
        .iter()
        .flat_map(|w| w.split([',', '|']))
        .map(|t| t.trim().to_lowercase())
        .filter(|t| !t.is_empty())
        .collect()
}

/// 英数字の語を空白で区切って小文字にし、前後にも空白を付ける（「 pastel wash style 」）。
/// camelCase・数字の境目でも区切る（kanaStyleV2 → kana style v 2、LoRAPose → lo ra pose）。英数字以外は区切りにする
fn words_of(text: &str) -> String {
    let cs: Vec<char> = text.chars().collect();
    let mut out = String::from(" ");
    for (i, &c) in cs.iter().enumerate() {
        if !c.is_ascii_alphanumeric() {
            if !out.ends_with(' ') {
                out.push(' ');
            }
            continue;
        }
        if let Some(p) = i.checked_sub(1).map(|j| cs[j]).filter(char::is_ascii_alphanumeric) {
            let next_lower = cs.get(i + 1).is_some_and(char::is_ascii_lowercase);
            let boundary = (c.is_ascii_uppercase() && (p.is_ascii_lowercase() || p.is_ascii_digit()))
                || (c.is_ascii_uppercase() && p.is_ascii_uppercase() && next_lower)
                || (c.is_ascii_digit() != p.is_ascii_digit());
            if boundary && !out.ends_with(' ') {
                out.push(' ');
            }
        }
        out.push(c.to_ascii_lowercase());
    }
    if !out.ends_with(' ') {
        out.push(' ');
    }
    out
}

/// 場所と拡張子を除いたファイル名
fn file_stem(name: &str) -> &str {
    let base = name.rsplit(['/', '\\']).next().unwrap_or(name);
    base.rsplit_once('.').map_or(base, |(s, _)| s)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn side(title: &str, trained: &[&str], tags: Option<&[&str]>) -> Sidecar {
        Sidecar {
            model_name: title.into(),
            trained_words: trained.iter().map(|s| s.to_string()).collect(),
            tags: tags.map(|t| t.iter().map(|s| s.to_string()).collect()),
            ..Default::default()
        }
    }

    #[test]
    fn civitai_categories_decide_first() {
        let g = |tags: &[&str]| auto_genre("x.safetensors", Some(&side("Untitled", &[], Some(tags))));
        assert_eq!(g(&["anime", "character", "clothing"]), Some("キャラ"));
        assert_eq!(g(&["style", "anime"]), Some("絵柄"));
        assert_eq!(g(&["Clothing"]), Some("服装"), "大文字でも");
        assert_eq!(g(&["poses"]), Some("ポーズ"));
        assert_eq!(g(&["buildings"]), Some("背景"));
        assert_eq!(g(&["vehicle"]), Some("もの"));
        // concept でも、detail・enhancer が付けば画質の調整（Civitai の Detail Tweaker はこの形）
        assert_eq!(g(&["concept", "detailed", "enhancer"]), Some("画質・調整"));
        assert_eq!(g(&["concept"]), Some("シチュエーション"));
        assert_eq!(g(&["anime"]), None);
        // concept だけなら、名前で分かるジャンルを先に使う
        let s = side("Rainy Window Style", &[], Some(&["concept"]));
        assert_eq!(auto_genre("x.safetensors", Some(&s)), Some("絵柄"));
        // カテゴリーがはっきりしていれば、名前より先
        let s = side("Made-up Pose Style", &[], Some(&["poses"]));
        assert_eq!(auto_genre("x.safetensors", Some(&s)), Some("ポーズ"));
    }

    #[test]
    fn names_and_trigger_words_decide_without_categories() {
        let n = |name: &str| auto_genre(name, None);
        assert_eq!(n("styles/pastelWashStyle_v2.safetensors"), Some("絵柄"), "camelCase でも");
        assert_eq!(n("school-uniform-outfit.safetensors"), Some("服装"));
        assert_eq!(n("LoRAKneelingPose.safetensors"), Some("ポーズ"));
        assert_eq!(n("Anima\\anima-v1-character-heroine_v2.safetensors"), Some("キャラ"));
        assert_eq!(n("soft_backlight_glow.safetensors"), Some("効果"));
        assert_eq!(n("detail-slider.safetensors"), Some("画質・調整"));
        assert_eq!(n("夕焼けの背景.safetensors"), Some("背景"));
        // 語の途中には当たらない
        assert_eq!(n("purposeful_exposed_highlight.safetensors"), None);
        assert_eq!(n("lifestyler.safetensors"), None);
        // 絵師のタグ（@名前）がトリガー語なら絵柄
        let s = side("Example Painter", &["@example_painter,"], None);
        assert_eq!(auto_genre("x.safetensors", Some(&s)), Some("絵柄"));
        // トリガー語に髪や目の色があればキャラ（服の数が名前にあっても）
        let s = side("Example Heroine - 3 Outfits (Made-up Show)", &["exheroine | red hair, blue eyes, twintails"], None);
        assert_eq!(auto_genre("x.safetensors", Some(&s)), Some("キャラ"));
        // 何も分からなければ None
        let s = side("Untitled", &["xyz"], Some(&["anime"]));
        assert_eq!(auto_genre("x.safetensors", Some(&s)), None);
    }

    #[test]
    fn every_rule_names_a_listed_genre() {
        for (_, g) in TAG_RULES.iter().chain(NAME_RULES.iter()) {
            assert!(GENRES.contains(g), "{g}");
        }
        assert_eq!(words_of("LoRAPose kanaStyleV2"), " lo ra pose kana style v 2 ");
    }
}
