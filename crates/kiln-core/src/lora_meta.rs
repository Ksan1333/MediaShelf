// LoRA のファイル（safetensors）の見出しに書かれた学習の情報から、トリガー語を推定する（2026-11-20）。
// Civitai にトリガー語が登録されていない LoRA（付随情報の trainedWords が空・照合していない）でも、
// 学習に使ったタグの数（kohya の ss_tag_frequency）や modelspec.trigger_phrase から、たいてい分かる。
// 推定するのは、学習した画像の半分以上に入っていて、「@」で始まるか、LoRA・学習フォルダの名前と同じ綴りを含むタグだけ
// （1girl・long hair のような、どの画像にも多い一般のタグは選ばない）。

use std::fs::File;
use std::io::Read;
use std::path::Path;

/// 見出しの長さの上限（学習のタグの数を含めても、ふつうは数 MB まで）
const MAX_HEADER: u64 = 64 * 1024 * 1024;
/// トリガー語とみなす、学習した画像に入っていた割合
const MIN_SHARE: f64 = 0.5;
/// 推定するトリガー語の数の上限
const MAX_WORDS: usize = 2;

/// safetensors の見出しの __metadata__ を読む。読めなければ None
pub fn read_metadata(path: &Path) -> Option<serde_json::Map<String, serde_json::Value>> {
    if !path.extension().is_some_and(|e| e.eq_ignore_ascii_case("safetensors")) {
        return None;
    }
    let mut f = File::open(path).ok()?;
    let mut len = [0u8; 8];
    f.read_exact(&mut len).ok()?;
    let n = u64::from_le_bytes(len);
    if !(2..=MAX_HEADER).contains(&n) {
        return None;
    }
    let mut buf = vec![0u8; n as usize];
    f.read_exact(&mut buf).ok()?;
    let mut header: serde_json::Map<String, serde_json::Value> = serde_json::from_slice(&buf).ok()?;
    match header.remove("__metadata__")? {
        serde_json::Value::Object(m) => Some(m),
        _ => None,
    }
}

/// LoRA のファイルからトリガー語を推定する（`name` は ComfyUI での名前。フォルダを含んでよい）
pub fn file_triggers(path: &Path, name: &str) -> Vec<String> {
    read_metadata(path).map(|m| triggers_from_metadata(&m, name)).unwrap_or_default()
}

/// 綴りだけを残した小文字（「@mil_xration」と「MilXration」を同じに見る）
fn letters(s: &str) -> String {
    s.chars().filter(|c| c.is_alphanumeric()).flat_map(char::to_lowercase).collect()
}

/// 名前の中の、4 文字以上の綴りのかたまり（区切り・数字の前後で分ける）
fn name_tokens(s: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut prev_lower = false;
    for c in s.chars() {
        // 「MilXration」「takorin_ILXL」のような大文字の切れ目でも分ける
        let split = !c.is_alphabetic() || (c.is_uppercase() && prev_lower);
        if split && cur.chars().count() >= 4 {
            out.push(cur.to_lowercase());
        }
        if split {
            cur.clear();
        }
        if c.is_alphabetic() {
            cur.push(c);
        }
        prev_lower = c.is_lowercase();
    }
    if cur.chars().count() >= 4 {
        out.push(cur.to_lowercase());
    }
    // つなげた形（「MilXration」→ milxration）も入れる
    let whole = letters(s.trim_end_matches(".safetensors"));
    if whole.chars().count() >= 4 {
        out.push(whole);
    }
    out.sort();
    out.dedup();
    out
}

/// 見出しの __metadata__ からトリガー語を推定する。
pub fn triggers_from_metadata(meta: &serde_json::Map<String, serde_json::Value>, name: &str) -> Vec<String> {
    let text = |k: &str| meta.get(k).and_then(|v| v.as_str()).unwrap_or("").trim().to_string();
    // 作った人が書いたトリガー語があれば、それを使う
    let phrase = text("modelspec.trigger_phrase");
    if !phrase.is_empty() {
        return phrase.split(',').map(|t| t.trim().to_string()).filter(|t| !t.is_empty()).take(MAX_WORDS).collect();
    }
    // 学習に使ったタグの数（フォルダごと）を合わせる
    let Ok(freq) = serde_json::from_str::<std::collections::BTreeMap<String, std::collections::BTreeMap<String, f64>>>(&text("ss_tag_frequency")) else {
        return Vec::new();
    };
    let mut count: std::collections::BTreeMap<String, f64> = std::collections::BTreeMap::new();
    for tags in freq.values() {
        for (t, c) in tags {
            let t = t.trim();
            if !t.is_empty() {
                *count.entry(t.to_string()).or_default() += c;
            }
        }
    }
    // 画像の枚数（学習フォルダの img_count の合計。なければいちばん多いタグの数）
    let images: f64 = serde_json::from_str::<std::collections::BTreeMap<String, serde_json::Value>>(&text("ss_dataset_dirs"))
        .ok()
        .map(|dirs| dirs.values().filter_map(|d| d.get("img_count").and_then(|n| n.as_f64())).sum())
        .filter(|n: &f64| *n > 0.0)
        .unwrap_or_else(|| count.values().cloned().fold(0.0, f64::max));
    if images <= 0.0 {
        return Vec::new();
    }
    // LoRA の名前と学習フォルダの名前（「12_fuuka」の数字は除く）の綴り
    let file = name.rsplit(['/', '\\']).next().unwrap_or(name);
    let mut tokens = name_tokens(file);
    for dir in freq.keys() {
        tokens.extend(name_tokens(dir.trim_start_matches(|c: char| c.is_ascii_digit() || c == '_')));
    }
    let named = |t: &str| {
        let l = letters(t);
        l.chars().count() >= 4 && tokens.iter().any(|k| l.contains(k.as_str()) || (k.contains(&l) && l.chars().count() >= 5))
    };
    let mut found: Vec<(String, f64)> = count
        .into_iter()
        .filter(|(t, c)| c / images >= MIN_SHARE && (t.starts_with('@') || named(t)))
        .collect();
    found.sort_by(|a, b| b.1.total_cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
    found.into_iter().take(MAX_WORDS).map(|(t, _)| t).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn meta(freq: &str, dirs: &str) -> serde_json::Map<String, serde_json::Value> {
        let mut m = serde_json::Map::new();
        m.insert("ss_tag_frequency".into(), freq.into());
        if !dirs.is_empty() {
            m.insert("ss_dataset_dirs".into(), dirs.into());
        }
        m
    }

    #[test]
    fn finds_the_trigger_in_the_training_tags() {
        // 「@」で始まる語は、名前と違っても選ぶ
        let m = meta(r#"{"geulimykun_(skbyunea413)":{"@geulimykun":20,"1girl":18,"breasts":18}}"#, r#"{"x":{"n_repeats":1,"img_count":20}}"#);
        assert_eq!(triggers_from_metadata(&m, "Anima/geulimykun.safetensors"), vec!["@geulimykun"]);
        // 名前と同じ綴り（括弧・下線の違いは見ない）
        let m = meta(r#"{"img":{"geulimykun_(skbyunea413)":83,"1girl":72}}"#, r#"{"img":{"n_repeats":4,"img_count":83}}"#);
        assert_eq!(triggers_from_metadata(&m, "Illustrious/geulimykunCIVITAI.safetensors"), vec!["geulimykun_(skbyunea413)"]);
        // 大文字の切れ目でつなげた名前（MilXration）と、画像の枚数より多く数えたタグ
        let m = meta(r#"{"image_dir":{"@mil_xration":200,"breasts":89}}"#, r#"{"image_dir":{"n_repeats":4,"img_count":100}}"#);
        assert_eq!(triggers_from_metadata(&m, "Anima/MilXration_Rev2_Anima_Ep4.safetensors"), vec!["@mil_xration"]);
        // 「tamakonobi 1girl」のように、9 割に入っているもの
        let m = meta(r#"{"8_chas":{"black hair":44,"tamakonobi 1girl":40,"solo":39}}"#, r#"{"8_chas":{"n_repeats":2,"img_count":45}}"#);
        assert_eq!(triggers_from_metadata(&m, "Anima/tamakonobi.safetensors"), vec!["tamakonobi 1girl"]);
    }

    #[test]
    fn general_tags_are_not_triggers() {
        // どの画像にも 1girl が入っていても、トリガー語にはしない
        let m = meta(r#"{"12_fuuka":{"1girl":47,"short hair":47,"solo":46}}"#, r#"{"12_fuuka":{"n_repeats":12,"img_count":49}}"#);
        assert!(triggers_from_metadata(&m, "Anima/anima-base-fuuka.safetensors").is_empty());
        // 名前と同じ綴りでも、半分より少ない画像にしかなければ選ばない
        let m = meta(r#"{"img":{"motsuaki":10,"1girl":185}}"#, r#"{"img":{"n_repeats":10,"img_count":186}}"#);
        assert!(triggers_from_metadata(&m, "Illustrious/Ill_motsuaki_styleV1.safetensors").is_empty());
        // 学習の情報がない
        assert!(triggers_from_metadata(&serde_json::Map::new(), "a.safetensors").is_empty());
    }

    #[test]
    fn written_trigger_phrase_wins() {
        let mut m = meta(r#"{"img":{"@other":10}}"#, "");
        m.insert("modelspec.trigger_phrase".into(), "pastelwash style, soft colors".into());
        assert_eq!(triggers_from_metadata(&m, "a.safetensors"), vec!["pastelwash style", "soft colors"]);
    }

    #[test]
    fn reads_the_header_of_a_file() {
        let dir = std::env::temp_dir().join(format!("kiln-lora-meta-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let p = dir.join("geulimykun.safetensors");
        let header = serde_json::json!({ "__metadata__": { "ss_tag_frequency": r#"{"d":{"@geulimykun":5,"1girl":5}}"#, "ss_dataset_dirs": r#"{"d":{"img_count":5}}"# } }).to_string();
        let mut bytes = (header.len() as u64).to_le_bytes().to_vec();
        bytes.extend_from_slice(header.as_bytes());
        std::fs::write(&p, bytes).unwrap();
        assert_eq!(file_triggers(&p, "geulimykun.safetensors"), vec!["@geulimykun"]);
        std::fs::remove_dir_all(&dir).ok();
    }
}
