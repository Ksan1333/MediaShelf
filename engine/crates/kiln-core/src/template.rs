//! テンプレート変数 `{名前}` とワイルドカード `__名前__` の展開。
//!
//! - 変数: 焼成の前に1回だけ値を決める（例: `{髪型}` → `long hair`）
//! - ワイルドカード: 1枚ごとに候補からランダムに選ぶ（例: `__expression__` → `smile`）

use std::collections::HashMap;

/// `{名前}` の名前を、出てきた順に重複なしで返す。
pub fn variables(text: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for name in scan_braces(text).into_iter().map(|(_, _, n)| n) {
        if !out.contains(&name) {
            out.push(name);
        }
    }
    out
}

fn is_name(s: &str) -> bool {
    !s.is_empty() && s.chars().count() <= 32 && !s.contains([',', '{', '}', '\n', ':'])
}

/// (開始バイト, 終了バイト, 名前) の一覧。
fn scan_braces(text: &str) -> Vec<(usize, usize, String)> {
    let mut out = Vec::new();
    let mut start = None;
    for (i, ch) in text.char_indices() {
        match ch {
            '{' => start = Some(i),
            '}' => {
                if let Some(s) = start.take() {
                    let name = text[s + 1..i].trim();
                    if is_name(name) {
                        out.push((s, i + 1, name.to_string()));
                    }
                }
            }
            _ => {}
        }
    }
    out
}

/// 値がある変数だけを置き換える。値のない変数はそのまま残す。
pub fn fill_variables(text: &str, values: &HashMap<String, String>) -> String {
    let mut out = String::with_capacity(text.len());
    let mut last = 0;
    for (s, e, name) in scan_braces(text) {
        if let Some(v) = values
            .get(&name)
            .map(|v| v.trim())
            .filter(|v| !v.is_empty())
        {
            out.push_str(&text[last..s]);
            out.push_str(v);
            last = e;
        }
    }
    out.push_str(&text[last..]);
    out
}

/// (開始バイト, 終了バイト, 名前) の一覧。`__name__` の name は空白・カンマを含まない。
fn scan_wildcards(text: &str) -> Vec<(usize, usize, String)> {
    let mut out = Vec::new();
    let mut i = 0;
    while let Some(off) = text[i..].find("__") {
        let s = i + off;
        let rest = &text[s + 2..];
        match rest.find("__") {
            Some(len) if len > 0 && !rest[..len].contains([' ', ',', '\n']) => {
                let e = s + 2 + len + 2;
                out.push((s, e, rest[..len].to_string()));
                i = e;
            }
            _ => i = s + 2,
        }
    }
    out
}

/// ワイルドカードの名前を、出てきた順に重複なしで返す。
pub fn wildcards(text: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for (_, _, n) in scan_wildcards(text) {
        if !out.contains(&n) {
            out.push(n);
        }
    }
    out
}

/// ワイルドカードを候補からランダムに選んで置き換える。候補のないものはそのまま残す。
/// `next` は乱数（再現できるよう呼び出し側が渡す）。
pub fn expand_wildcards(
    text: &str,
    lists: &HashMap<String, Vec<String>>,
    next: &mut impl FnMut() -> u64,
) -> String {
    let mut out = String::with_capacity(text.len());
    let mut last = 0;
    for (s, e, name) in scan_wildcards(text) {
        if let Some(items) = lists.get(&name).filter(|l| !l.is_empty()) {
            out.push_str(&text[last..s]);
            // 「twintails + ahoge」のように + でつないだ候補は、一緒に入れる（夜なべの言葉の組と同じ）
            let item = &items[(next() % items.len() as u64) as usize];
            if item.contains('+') {
                out.push_str(&item.split('+').map(str::trim).filter(|t| !t.is_empty()).collect::<Vec<_>>().join(", "));
            } else {
                out.push_str(item);
            }
            last = e;
        }
    }
    out.push_str(&text[last..]);
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finds_and_fills_variables() {
        let t = "1girl, {髪型}, {服装}, rain, {髪型}";
        assert_eq!(variables(t), vec!["髪型", "服装"]);
        let mut v = HashMap::new();
        v.insert("髪型".to_string(), "long hair".to_string());
        assert_eq!(
            fill_variables(t, &v),
            "1girl, long hair, {服装}, rain, long hair"
        );
    }

    #[test]
    fn ignores_weight_syntax_and_empty_braces() {
        assert!(variables("(tag:1.2), {}, {a,b}").is_empty());
        assert_eq!(
            fill_variables("{ x }", &HashMap::from([("x".into(), " y ".into())])),
            "y"
        );
    }

    #[test]
    fn expands_plus_joined_items_together() {
        let lists = HashMap::from([("hair".to_string(), vec!["twintails + ahoge".to_string()])]);
        let mut n = || 0u64;
        assert_eq!(expand_wildcards("1girl, __hair__", &lists, &mut n), "1girl, twintails, ahoge");
    }

    #[test]
    fn finds_wildcards_but_not_score_tags() {
        let t = "score_9, 1girl, __expression__, __pose__, __expression__, __hair_color__";
        assert_eq!(wildcards(t), vec!["expression", "pose", "hair_color"]);
        assert!(wildcards("score_8_up, rating_safe").is_empty());
    }

    #[test]
    fn expands_wildcards_with_given_rng() {
        let lists = HashMap::from([(
            "expression".to_string(),
            vec!["smile".to_string(), "crying".to_string()],
        )]);
        let mut n = 0u64;
        let mut next = || {
            n += 1;
            n
        };
        let out = expand_wildcards(
            "1girl, __expression__, __pose__, __expression__",
            &lists,
            &mut next,
        );
        assert_eq!(out, "1girl, crying, __pose__, smile");
    }
}
