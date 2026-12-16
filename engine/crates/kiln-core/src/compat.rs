//! LoRA の棄却率と相性: LoRA ごとに「ひび割れ・素焼きになった割合」を数え、いっしょに使うと棄却されやすい
//! 組み合わせ（LoRA どうし・モデルと LoRA）を見つける。焼成の前に、相性の悪い組み合わせがあれば知らせる。
//!
//! 単純な数え上げで、因果は示さない。組み合わせを「相性が悪い」とするのは、いっしょに焼いた枚数が
//! [`MIN_PAIR`] 枚以上あり、棄却率が半分以上で、しかもそれぞれを別々に使ったとき（相手なし）より
//! [`PAIR_MARGIN`] 以上高いときだけ（もともと棄却されやすい LoRA を、組み合わせのせいにしないため）。

use std::collections::{BTreeMap, HashMap};

use serde::{Deserialize, Serialize};

use crate::check::{Level, Warning};
use crate::store::usage_key;
use crate::trend::TrendRow;

/// LoRA を「棄却されやすい」とするのに要る、焼いた枚数
pub const MIN_LORA: u32 = 5;
/// 組み合わせを「相性が悪い」とするのに要る、いっしょに焼いた枚数
pub const MIN_PAIR: u32 = 4;
/// 「別々に使ったとき」の棄却率を信じるのに要る枚数（足りなければ全体の棄却率と比べる）
const MIN_ALONE: u32 = 3;
/// 棄却されやすいとする棄却率の下限
const BAD_RATE: f32 = 0.5;
/// LoRA は、全体の棄却率よりこれだけ高いときに棄却されやすいとする
const LORA_MARGIN: f32 = 0.2;
/// 組み合わせは、別々に使ったときの棄却率よりこれだけ高いときに相性が悪いとする
pub const PAIR_MARGIN: f32 = 0.25;

/// LoRA ごとの棄却率
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LoraReject {
    /// `usage_key`（フォルダーと拡張子を除いたファイル名の小文字）
    pub key: String,
    /// 画面に出す名前（フォルダーと拡張子を除いたファイル名）
    pub name: String,
    /// その LoRA で焼いた枚数
    pub count: u32,
    /// そのうちひび割れ・素焼きの枚数
    pub rejected: u32,
    pub rate: f32,
    /// 棄却されやすい（枚数が足り、全体より明らかに高い）
    pub bad: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum PairKind {
    /// LoRA どうし
    Lora,
    /// モデル（a）と LoRA（b）
    Model,
}

/// いっしょに使うと棄却されやすい組み合わせ
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BadPair {
    pub kind: PairKind,
    /// モデルとの組み合わせでは、a がモデル
    pub a_key: String,
    pub a: String,
    pub b_key: String,
    pub b: String,
    /// いっしょに焼いた枚数
    pub count: u32,
    pub rejected: u32,
    pub rate: f32,
    /// a を b なしで使ったときの棄却率（枚数が足りなければ None）
    pub a_alone: Option<f32>,
    /// b を a なしで使ったときの棄却率（枚数が足りなければ None）
    pub b_alone: Option<f32>,
    /// 比べた棄却率（別々に使ったときの高いほう。相手なしの枚数が足りない側は、その全体の棄却率）
    pub expected: f32,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Compat {
    /// 数えた枚数（生成に失敗したものは除く）
    pub total: u32,
    pub rejected: u32,
    /// 全体の棄却率
    pub base_rate: f32,
    /// LoRA ごとの棄却率（棄却されやすいもの → 棄却率の高い順）
    pub loras: Vec<LoraReject>,
    /// 相性の悪い組み合わせ（別々に使ったときとの差が大きい順）
    pub bad_pairs: Vec<BadPair>,
}

/// フォルダーと拡張子を除いたファイル名（画面に出す名前）
fn display_name(name: &str) -> String {
    let file = name.rsplit(['/', '\\']).next().unwrap_or(name).trim();
    match file.rfind('.') {
        Some(i) if i > 0 => file[..i].to_string(),
        _ => file.to_string(),
    }
}

fn model_key(name: &str) -> String {
    format!("m:{}", usage_key(name))
}

fn lora_key(name: &str) -> String {
    format!("l:{}", usage_key(name))
}

fn is_rejected(r: &TrendRow) -> bool {
    r.verdict != "fired"
}

fn rate(rejected: u32, count: u32) -> f32 {
    if count == 0 { 0.0 } else { rejected as f32 / count as f32 }
}

/// 焼いた画像から、LoRA ごとの棄却率と相性の悪い組み合わせを数える。
pub fn analyze(rows: &[TrendRow]) -> Compat {
    #[derive(Default, Clone, Copy)]
    struct Acc {
        count: u32,
        rejected: u32,
    }
    let mut names: HashMap<String, String> = HashMap::new();
    let mut single: HashMap<String, Acc> = HashMap::new();
    // 並びを安定させるため、組み合わせは (小さいキー, 大きいキー) で数える
    let mut pairs: BTreeMap<(String, String), Acc> = BTreeMap::new();
    let mut rejected_total = 0u32;
    for r in rows {
        let rej = is_rejected(r);
        rejected_total += rej as u32;
        let mut items: Vec<String> = Vec::new();
        if let Some(c) = r.checkpoint.as_deref().filter(|c| !c.trim().is_empty()) {
            let k = model_key(c);
            names.entry(k.clone()).or_insert_with(|| display_name(c));
            items.push(k);
        }
        for l in &r.loras {
            if l.trim().is_empty() {
                continue;
            }
            let k = lora_key(l);
            names.entry(k.clone()).or_insert_with(|| display_name(l));
            if !items.contains(&k) {
                items.push(k);
            }
        }
        for k in &items {
            let a = single.entry(k.clone()).or_default();
            a.count += 1;
            a.rejected += rej as u32;
        }
        // LoRA を使っていない画像は、組み合わせを数えない
        if !items.iter().any(|k| k.starts_with("l:")) {
            continue;
        }
        for i in 0..items.len() {
            for j in (i + 1)..items.len() {
                let (x, y) = (&items[i], &items[j]);
                let key = if x < y { (x.clone(), y.clone()) } else { (y.clone(), x.clone()) };
                let a = pairs.entry(key).or_default();
                a.count += 1;
                a.rejected += rej as u32;
            }
        }
    }
    let total = rows.len() as u32;
    let base_rate = rate(rejected_total, total);

    let mut loras: Vec<LoraReject> = single
        .iter()
        .filter(|(k, _)| k.starts_with("l:"))
        .map(|(k, a)| {
            let r = rate(a.rejected, a.count);
            LoraReject {
                key: k[2..].to_string(),
                name: names[k].clone(),
                count: a.count,
                rejected: a.rejected,
                rate: r,
                bad: a.count >= MIN_LORA && r >= BAD_RATE && r >= base_rate + LORA_MARGIN,
            }
        })
        .collect();
    loras.sort_by(|a, b| {
        b.bad
            .cmp(&a.bad)
            .then(b.rate.total_cmp(&a.rate))
            .then(b.count.cmp(&a.count))
            .then(a.name.cmp(&b.name))
    });

    let alone = |k: &str, with: Acc| -> Option<f32> {
        let s = single.get(k).copied().unwrap_or_default();
        let n = s.count.saturating_sub(with.count);
        (n >= MIN_ALONE).then(|| rate(s.rejected.saturating_sub(with.rejected), n))
    };
    let mut bad_pairs: Vec<BadPair> = pairs
        .iter()
        .filter(|(_, a)| a.count >= MIN_PAIR)
        .filter_map(|((x, y), acc)| {
            // モデルとの組み合わせは、モデルを a にする（キーの並びでは "l:" が "m:" より前に来る）
            let (x, y, kind) = if y.starts_with("m:") {
                (y, x, PairKind::Model)
            } else if x.starts_with("m:") {
                (x, y, PairKind::Model)
            } else {
                (x, y, PairKind::Lora)
            };
            let r = rate(acc.rejected, acc.count);
            let (a_alone, b_alone) = (alone(x, *acc), alone(y, *acc));
            // 相手なしで使った枚数が足りなければ、その LoRA・モデルの全体の棄却率と比べる（いつも同じ相手と
            // 使っていると、組み合わせのせいか、そのもののせいか分からないので、相性が悪いとはしない）
            let own = |k: &str| single.get(k).map(|s| rate(s.rejected, s.count)).unwrap_or(base_rate);
            let expected = a_alone.unwrap_or_else(|| own(x)).max(b_alone.unwrap_or_else(|| own(y)));
            (r >= BAD_RATE && r >= expected + PAIR_MARGIN).then(|| BadPair {
                kind,
                a_key: x[2..].to_string(),
                a: names[x].clone(),
                b_key: y[2..].to_string(),
                b: names[y].clone(),
                count: acc.count,
                rejected: acc.rejected,
                rate: r,
                a_alone,
                b_alone,
                expected,
            })
        })
        .collect();
    bad_pairs.sort_by(|p, q| {
        (q.rate - q.expected)
            .total_cmp(&(p.rate - p.expected))
            .then(q.count.cmp(&p.count))
            .then(p.a.cmp(&q.a))
            .then(p.b.cmp(&q.b))
    });

    Compat { total, rejected: rejected_total, base_rate, loras, bad_pairs }
}

fn pct(r: f32) -> String {
    format!("{}%", (r * 100.0).round() as i64)
}

fn pct_or_dash(r: Option<f32>) -> String {
    r.map(pct).unwrap_or_else(|| "—".into())
}

/// 焼成の前に、選んだモデル・LoRA に棄却されやすい LoRA や相性の悪い組み合わせがあれば知らせる。
/// `candidates` は夜なべで 1 枚ごとに足す候補の LoRA（候補どうしの組み合わせも知らせる）。
pub fn warnings(c: &Compat, checkpoint: Option<&str>, loras: &[String], candidates: &[String]) -> Vec<Warning> {
    let mut out = Vec::new();
    let fixed: Vec<String> = loras.iter().filter(|l| !l.trim().is_empty()).map(|l| usage_key(l)).collect();
    let cand: Vec<String> = candidates
        .iter()
        .filter(|l| !l.trim().is_empty())
        .map(|l| usage_key(l))
        .filter(|k| !fixed.contains(k))
        .collect();
    let model = checkpoint.filter(|c| !c.trim().is_empty()).map(usage_key);

    for l in c.loras.iter().filter(|l| l.bad) {
        let where_ = if fixed.contains(&l.key) {
            ""
        } else if cand.contains(&l.key) {
            "組み合わせ探索の候補の "
        } else {
            continue;
        };
        out.push(Warning {
            level: Level::Warn,
            message: format!(
                "{where_}LoRA「{}」は棄却されやすいようです（生成した {} 枚のうち {} 枚＝{} が除外。全体は {}）。",
                l.name,
                l.count,
                l.rejected,
                pct(l.rate),
                pct(c.base_rate)
            ),
        });
    }

    let has_lora = |k: &str| fixed.iter().chain(cand.iter()).any(|x| x == k);
    for p in &c.bad_pairs {
        match p.kind {
            PairKind::Model => {
                if model.as_deref() != Some(p.a_key.as_str()) || !has_lora(&p.b_key) {
                    continue;
                }
                let note = if cand.contains(&p.b_key) { "組み合わせ探索の候補の " } else { "" };
                out.push(Warning {
                    level: Level::Warn,
                    message: format!(
                        "モデル「{}」と {note}LoRA「{}」は相性が悪いようです（この組み合わせで生成した {} 枚のうち {} 枚＝{} が除外。LoRA をほかのモデルで使ったときは {}、モデルをこの LoRA なしで使ったときは {}）。",
                        p.a,
                        p.b,
                        p.count,
                        p.rejected,
                        pct(p.rate),
                        pct_or_dash(p.b_alone),
                        pct_or_dash(p.a_alone)
                    ),
                });
            }
            PairKind::Lora => {
                if !has_lora(&p.a_key) || !has_lora(&p.b_key) {
                    continue;
                }
                let both_cand = cand.contains(&p.a_key) && cand.contains(&p.b_key);
                let either_cand = cand.contains(&p.a_key) || cand.contains(&p.b_key);
                let note = if both_cand {
                    "組み合わせ探索の候補どうしの "
                } else if either_cand {
                    "組み合わせ探索の候補を含む "
                } else {
                    ""
                };
                out.push(Warning {
                    level: Level::Warn,
                    message: format!(
                        "{note}LoRA「{}」と「{}」は、いっしょに使うと棄却されやすい組み合わせです（いっしょに生成した {} 枚のうち {} 枚＝{} が除外。別々に使ったときは {} / {}）。",
                        p.a,
                        p.b,
                        p.count,
                        p.rejected,
                        pct(p.rate),
                        pct_or_dash(p.a_alone),
                        pct_or_dash(p.b_alone)
                    ),
                });
            }
        }
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn row(verdict: &str, ckpt: &str, loras: &[&str]) -> TrendRow {
        TrendRow {
            verdict: verdict.into(),
            checkpoint: Some(ckpt.into()),
            loras: loras.iter().map(|s| s.to_string()).collect(),
            ..Default::default()
        }
    }

    /// a と b は別々なら焼き上がるが、いっしょだとひび割れる。c はいつもひび割れる
    fn sample() -> Vec<TrendRow> {
        let mut rows = Vec::new();
        for _ in 0..6 {
            rows.push(row("fired", "SDXL\\Base.safetensors", &["Illustrious\\A.safetensors"]));
            rows.push(row("fired", "SDXL\\Base.safetensors", &["B.safetensors"]));
        }
        rows.push(row("cracked", "SDXL\\Base.safetensors", &["Illustrious\\A.safetensors"]));
        for v in ["cracked", "cracked", "bisque", "cracked", "fired"] {
            rows.push(row(v, "SDXL\\Base.safetensors", &["Illustrious\\A.safetensors", "B.safetensors"]));
        }
        for _ in 0..5 {
            rows.push(row("cracked", "SDXL\\Base.safetensors", &["C.safetensors"]));
        }
        for _ in 0..8 {
            rows.push(row("fired", "SDXL\\Base.safetensors", &[]));
        }
        rows
    }

    #[test]
    fn counts_reject_rate_per_lora() {
        let c = analyze(&sample());
        assert_eq!(c.total, 31);
        assert_eq!(c.rejected, 10);
        let lc = c.loras.iter().find(|l| l.key == "c").unwrap();
        assert_eq!((lc.count, lc.rejected), (5, 5));
        assert!(lc.bad);
        assert_eq!(c.loras[0].key, "c", "棄却されやすいものを先に並べる");
        let la = c.loras.iter().find(|l| l.key == "a").unwrap();
        assert_eq!(la.name, "A", "フォルダーと拡張子を除いた名前で出す");
        assert_eq!((la.count, la.rejected), (12, 5));
        assert!(!la.bad, "棄却率が半分未満なら棄却されやすいとはしない");
    }

    #[test]
    fn finds_pairs_that_fail_only_together() {
        let c = analyze(&sample());
        let p = c.bad_pairs.iter().find(|p| p.kind == PairKind::Lora).expect("a と b の組み合わせ");
        assert_eq!((p.a_key.as_str(), p.b_key.as_str()), ("a", "b"));
        assert_eq!((p.count, p.rejected), (5, 4));
        assert!((p.a_alone.unwrap() - 1.0 / 7.0).abs() < 1e-4);
        assert_eq!(p.b_alone, Some(0.0));
        assert!(
            !c.bad_pairs.iter().any(|p| p.b_key == "c"),
            "いつも棄却される LoRA（c）は、モデルとの相性のせいにしない"
        );
    }

    #[test]
    fn finds_model_and_lora_mismatch() {
        let mut rows = Vec::new();
        for _ in 0..5 {
            rows.push(row("fired", "Good.safetensors", &["Style.safetensors"]));
            rows.push(row("fired", "Pony.safetensors", &[]));
        }
        for _ in 0..4 {
            rows.push(row("cracked", "Pony.safetensors", &["Style.safetensors"]));
        }
        let c = analyze(&rows);
        let p = c.bad_pairs.iter().find(|p| p.kind == PairKind::Model).unwrap();
        assert_eq!((p.a.as_str(), p.b.as_str()), ("Pony", "Style"));
        assert_eq!(p.b_alone, Some(0.0));
        let w = warnings(&c, Some("Pony.safetensors"), &["loras/Style.safetensors".into()], &[]);
        assert_eq!(w.len(), 1);
        assert!(w[0].message.contains("モデル「Pony」と LoRA「Style」"), "{}", w[0].message);
        assert!(warnings(&c, Some("Good.safetensors"), &["Style.safetensors".into()], &[]).is_empty());
    }

    #[test]
    fn warns_for_fixed_and_night_candidates() {
        let c = analyze(&sample());
        let ckpt = Some("Base.safetensors");
        // ふだんの焼成: a と b をいっしょに入れたとき
        let w = warnings(&c, ckpt, &["A.safetensors".into(), "B.safetensors".into()], &[]);
        assert_eq!(w.len(), 1);
        assert!(w[0].message.starts_with("LoRA「A」と「B」"), "{}", w[0].message);
        // 片方だけなら知らせない
        assert!(warnings(&c, ckpt, &["A.safetensors".into()], &[]).is_empty());
        // 夜なべ: 候補どうし・棄却されやすい候補
        let w = warnings(&c, ckpt, &[], &["A.safetensors".into(), "B.safetensors".into(), "C.safetensors".into()]);
        assert_eq!(w.len(), 2);
        assert!(w[0].message.starts_with("組み合わせ探索の候補の LoRA「C」"), "{}", w[0].message);
        assert!(w[1].message.starts_with("組み合わせ探索の候補どうしの LoRA「A」と「B」"), "{}", w[1].message);
        // 焼き方の LoRA と候補の組み合わせ
        let w = warnings(&c, ckpt, &["A.safetensors".into()], &["B.safetensors".into()]);
        assert!(w[0].message.starts_with("組み合わせ探索の候補を含む LoRA「A」と「B」"), "{}", w[0].message);
    }

    #[test]
    fn empty_and_small_data_give_no_warnings() {
        let c = analyze(&[]);
        assert_eq!(c, Compat::default());
        let c = analyze(&[row("cracked", "X", &["A"]), row("cracked", "X", &["A", "B"])]);
        assert!(c.bad_pairs.is_empty() && c.loras.iter().all(|l| !l.bad), "枚数が少ないうちは決めつけない");
        assert!(warnings(&c, Some("X"), &["A".into(), "B".into()], &[]).is_empty());
    }
}
