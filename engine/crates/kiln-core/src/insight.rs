//! 分析の「賢い」部分（2026-11-19）。残した・棄却したも使い、要素ごとの効き目を、いっしょに使ったほかの要素から切り分けて見積もる。
//!
//! - 残りやすさ: 分析に使うすべての画像で、焼き上がり（残した）を 1、棄却（ひび割れ・素焼き）を 0 とする（棄却は★1 と同じ扱い。
//!   画像の★を書き換えはしない）
//! - ★の高さ: ★を付けた画像だけで、しきい値以上を 1、しきい値の 1 つ下を 0.5、それより下を 0 とする
//! - 見積もり: L2 で正則化したロジスティック回帰（ニュートン法）。要素はモデル・LoRA・LoRA の強さ（夜なべの記録だけ。ふだんの焼成は
//!   強さを記録していない）・サンプラー・ステップ数・CFG・解像度・本文のタグ。いつも一緒に使うものの効き目を分け合うので、
//!   単純な割合より「その要素だけの効き目」に近い（因果を示すものではない）。幅は最適点のヘッセ行列の逆から出した 90%（ラプラス近似）。
//!   幅が 0 をまたがないものを「はっきり」とする
//! - 3 枚未満の要素・ほぼすべての画像に入っている要素・品質タグは使わない。LoRA といつも一緒に出るタグ（トリガー語）は LoRA にまとめる
//! - ほかに、LoRA の強さごとの残る率（夜なべの記録から）、日ごと・夜なべの回ごとの移り変わり、LLM に要点を書かせるための集計の文（[`facts`]）
use std::collections::{BTreeMap, HashMap};
use std::fmt::Write as _;

use serde::{Deserialize, Serialize};

use crate::explore::{fmt_strength, score_range, short};
use crate::trend::{cfg_bin, steps_bin, tags_of, TrendRow};

/// 要素の種類。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FeatureKind {
    Model,
    Lora,
    Strength,
    Sampler,
    Steps,
    Cfg,
    Size,
    Tag,
}

impl FeatureKind {
    pub fn label(self) -> &'static str {
        match self {
            FeatureKind::Model => "モデル",
            FeatureKind::Lora => "LoRA",
            FeatureKind::Strength => "LoRA の強さ",
            FeatureKind::Sampler => "サンプラー",
            FeatureKind::Steps => "ステップ数",
            FeatureKind::Cfg => "CFG",
            FeatureKind::Size => "解像度",
            FeatureKind::Tag => "言葉",
        }
    }
}

/// 1 つの要素の効き目。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Effect {
    pub kind: FeatureKind,
    pub key: String,
    /// 画面に出す名前（LoRA は短い名前、強さは「名前 0.8」、ステップ数は「21〜25」など）
    pub label: String,
    /// この要素を含む枚数（その見積もりに使った画像のうち）
    pub count: u32,
    /// この要素を含む画像の実際の割合（残りやすさなら残った割合、★の高さなら良い割合）
    pub raw_rate: f64,
    /// 全体の割合から何ポイント動かすか（-1〜1）と、その 90% の幅
    pub delta: f64,
    pub lo: f64,
    pub hi: f64,
    /// 幅が 0 をまたがない（効き目がはっきりしている）
    pub sure: bool,
}

/// 1 つの見積もり（残りやすさか★の高さ）。
#[derive(Debug, Clone, PartialEq, Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct EffectModel {
    /// 使った枚数
    pub rows: u32,
    /// 全体の割合
    pub base_rate: f64,
    /// 使った要素の数
    pub features: u32,
    /// 効き目（はっきりしたものを先に、動かす幅の大きい順）
    pub effects: Vec<Effect>,
}

/// LoRA の 1 つの強さの数。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct StrengthCell {
    pub strength: f32,
    pub count: u32,
    /// 残した（焼き上がり）
    pub kept: u32,
    /// 残る率の見込み（(1+残した) / (2+枚数)）
    pub keep_rate: f64,
    pub rated: u32,
    /// ★がしきい値以上
    pub high: u32,
}

/// LoRA ごとの、強さごとの残る率（夜なべの記録から）。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct StrengthRow {
    pub key: String,
    pub name: String,
    pub cells: Vec<StrengthCell>,
    /// 残る率の見込みがいちばん高い強さ
    pub best: f32,
    /// いちばん良い強さと悪い強さの差がはっきりしている（90% の幅が重ならない）
    pub clear: bool,
}

/// 日ごと・夜なべの回ごとの数。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Period {
    /// 日ごとなら日の番号（1970-01-01 から）、夜なべなら回の id
    pub key: i64,
    /// 始まり（UNIX 秒。日ごとならその日の 0 時、夜なべなら最初の 1 枚）
    pub start: i64,
    pub count: u32,
    pub kept: u32,
    pub rated: u32,
    pub high: u32,
    /// そのうち夜なべの画像
    pub nights: u32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct Insight {
    /// 残りやすさ（すべての画像）
    pub keep: EffectModel,
    /// ★の高さ（★を付けた画像が少ないうちは None）
    pub like: Option<EffectModel>,
    pub strengths: Vec<StrengthRow>,
    pub days: Vec<Period>,
    pub nights: Vec<Period>,
}

/// 要素を使うのに要る枚数
pub const MIN_COUNT: u32 = 3;
/// この割合以上の画像に入っている要素は比べない（いつも付ける 1girl などは、入っていない少しの画像との差だけで「崩れやすい」と出てしまうため。2026-11-19）
pub const COMMON_SHARE: f64 = 0.9;
/// 見積もりに要る枚数
pub const MIN_ROWS: usize = 20;
/// ★の高さを見積もるのに要る★の数
pub const MIN_RATED: usize = 20;
/// 正則化の強さ（log オッズに標準偏差 1 の事前分布を置くのと同じ）
const LAMBDA: f64 = 1.0;
/// 90% の幅
const Z90: f64 = 1.645;
/// LoRA と、この割合以上いっしょに出るタグは、その LoRA のトリガー語とみなして LoRA にまとめる
const SAME_AS_LORA: f64 = 0.9;
/// 一度に調べる要素の数の上限（計算は要素の数の 3 乗で増える。多く出てくるものを残す）
const MAX_FEATURES: usize = 400;

fn model_key(name: &str) -> String {
    name.trim().replace('\\', "/").to_lowercase()
}

fn sigmoid(x: f64) -> f64 {
    1.0 / (1.0 + (-x).exp())
}

fn logit(p: f64) -> f64 {
    (p / (1.0 - p)).ln()
}

/// 何を・何人描くかの言葉（1girl・2girls・1boy・solo・no humans など）。言い換えて避けられる言葉ではなく、
/// 人物の絵のほうが崩れやすいことがそのまま出るだけなので、言葉の見積もりには入れない（2026-11-20）
fn is_subject_tag(tag: &str) -> bool {
    let t = tag.trim().to_lowercase().replace('_', " ");
    let digits = t.chars().take_while(|c| c.is_ascii_digit()).count();
    let rest = &t[digits..];
    (digits > 0 && ["girl", "girls", "boy", "boys", "other", "others"].contains(&rest.trim_end_matches('+').trim()))
        || ["solo", "solo focus", "duo", "trio", "group", "no humans", "multiple girls", "multiple boys", "6+girls", "6+boys"].contains(&t.as_str())
}

/// 1 枚の画像の要素（種類・鍵・画面に出す名前）
fn features_of(r: &TrendRow, multi_model: bool) -> Vec<(FeatureKind, String, String)> {
    let mut v: Vec<(FeatureKind, String, String)> = Vec::new();
    if multi_model {
        if let Some(c) = r.checkpoint.as_deref().filter(|c| !c.trim().is_empty()) {
            v.push((FeatureKind::Model, model_key(c), short(c)));
        }
    }
    for l in &r.loras {
        v.push((FeatureKind::Lora, model_key(l), short(l)));
    }
    if let Some(c) = &r.combo {
        for l in &c.loras {
            let s = fmt_strength(l.strength);
            v.push((FeatureKind::Lora, model_key(&l.name), short(&l.name)));
            v.push((FeatureKind::Strength, format!("{}@{s}", model_key(&l.name)), format!("{} {s}", short(&l.name))));
        }
    }
    match (&r.sampler, &r.scheduler) {
        (Some(s), Some(k)) => v.push((FeatureKind::Sampler, format!("{s} / {k}"), format!("{s} / {k}"))),
        (Some(s), None) => v.push((FeatureKind::Sampler, s.clone(), s.clone())),
        _ => {}
    }
    if let Some(s) = r.steps {
        let (k, l) = steps_bin(s);
        v.push((FeatureKind::Steps, k, l));
    }
    if let Some(c) = r.cfg {
        let (k, l) = cfg_bin(c);
        v.push((FeatureKind::Cfg, k, l));
    }
    if r.width > 0 {
        let s = format!("{}×{}", r.width, r.height);
        v.push((FeatureKind::Size, s.clone(), s));
    }
    for t in tags_of(r) {
        if !crate::llm::is_quality_tag(&t) && !is_subject_tag(&t) {
            v.push((FeatureKind::Tag, t.clone(), t));
        }
    }
    v.sort();
    v.dedup_by(|a, b| a.0 == b.0 && a.1 == b.1);
    v
}

/// 並んだ 2 つの番号の集まりの重なり（共通 / 合わせた数）
fn jaccard(a: &[usize], b: &[usize]) -> f64 {
    let (mut i, mut j, mut inter) = (0, 0, 0usize);
    while i < a.len() && j < b.len() {
        match a[i].cmp(&b[j]) {
            std::cmp::Ordering::Less => i += 1,
            std::cmp::Ordering::Greater => j += 1,
            std::cmp::Ordering::Equal => {
                inter += 1;
                i += 1;
                j += 1;
            }
        }
    }
    let union = a.len() + b.len() - inter;
    if union == 0 {
        0.0
    } else {
        inter as f64 / union as f64
    }
}

/// 見積もりに使う表（要素の名前、画像ごとの要素の番号、結果）
struct Design {
    names: Vec<(FeatureKind, String, String)>,
    x: Vec<Vec<usize>>,
    y: Vec<f64>,
}

fn design(rows: &[(&TrendRow, f64)], multi_model: bool) -> Design {
    let feats: Vec<Vec<(FeatureKind, String, String)>> = rows.iter().map(|(r, _)| features_of(r, multi_model)).collect();
    let n = rows.len() as u32;
    let mut members: BTreeMap<(FeatureKind, String), (String, Vec<usize>)> = BTreeMap::new();
    for (i, f) in feats.iter().enumerate() {
        for (k, key, label) in f {
            members.entry((*k, key.clone())).or_insert_with(|| (label.clone(), Vec::new())).1.push(i);
        }
    }
    // 少ないもの・ほとんどの画像に入っているもの（いつも付ける言葉。切片と見分けられない）を除く
    members.retain(|_, (_, m)| {
        let c = m.len() as u32;
        c >= MIN_COUNT && c + MIN_COUNT <= n && (c as f64) < n as f64 * COMMON_SHARE
    });
    // LoRA といつも一緒に出るタグ（トリガー語・セットで入れる語）は LoRA にまとめる
    let loras: Vec<Vec<usize>> = members.iter().filter(|((k, _), _)| *k == FeatureKind::Lora).map(|(_, (_, m))| m.clone()).collect();
    members.retain(|(k, _), (_, m)| *k != FeatureKind::Tag || !loras.iter().any(|l| jaccard(m, l) >= SAME_AS_LORA));
    if members.len() > MAX_FEATURES {
        // 言葉（タグ）は数が多いので、モデル・LoRA・設定を先に残す
        let mut order: Vec<_> = members.iter().map(|((k, key), (_, m))| (*k == FeatureKind::Tag, std::cmp::Reverse(m.len()), *k, key.clone())).collect();
        order.sort();
        for (_, _, k, key) in order.into_iter().skip(MAX_FEATURES) {
            members.remove(&(k, key));
        }
    }
    let names: Vec<(FeatureKind, String, String)> = members.iter().map(|((k, key), (label, _))| (*k, key.clone(), label.clone())).collect();
    let index: HashMap<(FeatureKind, String), usize> = names.iter().enumerate().map(|(i, (k, key, _))| ((*k, key.clone()), i)).collect();
    let x = feats
        .iter()
        .map(|f| {
            let mut v: Vec<usize> = f.iter().filter_map(|(k, key, _)| index.get(&(*k, key.clone())).copied()).collect();
            v.sort_unstable();
            v.dedup();
            v
        })
        .collect();
    Design { names, x, y: rows.iter().map(|(_, y)| *y).collect() }
}

/// 勾配とヘッセ行列（n × n。最後が切片）。係数は正則化し、切片はしない
fn grad_hess(d: &Design, beta: &[f64], lambda: f64) -> (Vec<f64>, Vec<f64>) {
    let p = d.names.len();
    let n = p + 1;
    let mut g = vec![0.0; n];
    let mut h = vec![0.0; n * n];
    for (row, &y) in d.x.iter().zip(&d.y) {
        let eta = (beta[p] + row.iter().map(|&j| beta[j]).sum::<f64>()).clamp(-30.0, 30.0);
        let mu = sigmoid(eta);
        let r = mu - y;
        let w = (mu * (1.0 - mu)).max(1e-9);
        for &a in row {
            g[a] += r;
            h[a * n + p] += w;
            h[p * n + a] += w;
            for &b in row {
                h[a * n + b] += w;
            }
        }
        g[p] += r;
        h[p * n + p] += w;
    }
    for j in 0..p {
        g[j] += lambda * beta[j];
        h[j * n + j] += lambda;
    }
    (g, h)
}

/// コレスキー分解（下三角を a に書く）。正定値でなければ false
fn cholesky(a: &mut [f64], n: usize) -> bool {
    for j in 0..n {
        let mut d = a[j * n + j];
        for k in 0..j {
            d -= a[j * n + k] * a[j * n + k];
        }
        if d <= 1e-12 || !d.is_finite() {
            return false;
        }
        let d = d.sqrt();
        a[j * n + j] = d;
        for i in j + 1..n {
            let mut s = a[i * n + j];
            for k in 0..j {
                s -= a[i * n + k] * a[j * n + k];
            }
            a[i * n + j] = s / d;
        }
    }
    true
}

/// L Lᵀ x = b を解く
fn solve(l: &[f64], n: usize, b: &[f64]) -> Vec<f64> {
    let mut z = vec![0.0; n];
    for i in 0..n {
        let mut s = b[i];
        for k in 0..i {
            s -= l[i * n + k] * z[k];
        }
        z[i] = s / l[i * n + i];
    }
    let mut x = vec![0.0; n];
    for i in (0..n).rev() {
        let mut s = z[i];
        for k in i + 1..n {
            s -= l[k * n + i] * x[k];
        }
        x[i] = s / l[i * n + i];
    }
    x
}

/// (L Lᵀ)⁻¹ の対角。L⁻¹ の列 i（L z = e_i の解）の 2 乗の和
fn inverse_diag(l: &[f64], n: usize) -> Vec<f64> {
    let mut out = vec![0.0; n];
    let mut z = vec![0.0; n];
    for i in 0..n {
        for k in i..n {
            let mut s = if k == i { 1.0 } else { 0.0 };
            for m in i..k {
                s -= l[k * n + m] * z[m];
            }
            z[k] = s / l[k * n + k];
        }
        out[i] = z[i..].iter().map(|v| v * v).sum();
    }
    out
}

/// L2 で正則化したロジスティック回帰（結果は 0〜1 の割合でもよい）。係数（最後が切片）と標準誤差を返す。解けなければ None
fn fit(d: &Design, lambda: f64) -> Option<(Vec<f64>, Vec<f64>)> {
    let p = d.names.len();
    let n = p + 1;
    if d.y.is_empty() {
        return None;
    }
    let ybar = d.y.iter().sum::<f64>() / d.y.len() as f64;
    let mut beta = vec![0.0; n];
    beta[p] = logit(ybar.clamp(0.01, 0.99));
    for _ in 0..60 {
        let (g, mut h) = grad_hess(d, &beta, lambda);
        if !cholesky(&mut h, n) {
            return None;
        }
        let step = solve(&h, n, &g);
        // 1 回で大きく動きすぎないように（離れた所から始めたとき）
        let biggest = step.iter().fold(0.0f64, |m, s| m.max(s.abs()));
        let scale = if biggest > 4.0 { 4.0 / biggest } else { 1.0 };
        for j in 0..n {
            beta[j] -= step[j] * scale;
        }
        if biggest < 1e-8 {
            break;
        }
    }
    let (_, mut h) = grad_hess(d, &beta, lambda);
    if !cholesky(&mut h, n) {
        return None;
    }
    let se = inverse_diag(&h, n).into_iter().map(|v| v.max(0.0).sqrt()).collect();
    Some((beta, se))
}

fn estimate(rows: &[(&TrendRow, f64)], multi_model: bool) -> EffectModel {
    let base_rate = if rows.is_empty() { 0.0 } else { rows.iter().map(|(_, y)| y).sum::<f64>() / rows.len() as f64 };
    let mut out = EffectModel { rows: rows.len() as u32, base_rate, features: 0, effects: Vec::new() };
    if rows.len() < MIN_ROWS {
        return out;
    }
    let d = design(rows, multi_model);
    out.features = d.names.len() as u32;
    if d.names.is_empty() {
        return out;
    }
    let Some((beta, se)) = fit(&d, LAMBDA) else {
        return out;
    };
    let p = d.names.len();
    let mut sum = vec![0.0; p];
    let mut cnt = vec![0u32; p];
    for (row, y) in d.x.iter().zip(&d.y) {
        for &j in row {
            sum[j] += y;
            cnt[j] += 1;
        }
    }
    let lb = logit(base_rate.clamp(1e-3, 1.0 - 1e-3));
    let at = |v: f64| sigmoid(lb + v) - base_rate;
    out.effects = d
        .names
        .iter()
        .enumerate()
        .map(|(j, (kind, key, label))| {
            let (b, s) = (beta[j], se[j]);
            Effect {
                kind: *kind,
                key: key.clone(),
                label: label.clone(),
                count: cnt[j],
                raw_rate: if cnt[j] > 0 { sum[j] / cnt[j] as f64 } else { 0.0 },
                delta: at(b),
                lo: at(b - Z90 * s),
                hi: at(b + Z90 * s),
                sure: b - Z90 * s > 0.0 || b + Z90 * s < 0.0,
            }
        })
        .collect();
    out.effects.sort_by(|a, b| b.sure.cmp(&a.sure).then(b.delta.abs().total_cmp(&a.delta.abs())).then(a.label.cmp(&b.label)));
    out
}

/// ★の高さの結果（しきい値以上 1・1 つ下 0.5・それより下 0）
fn like_score(rating: u8, threshold: u8) -> f64 {
    if rating >= threshold {
        1.0
    } else if rating + 1 == threshold {
        0.5
    } else {
        0.0
    }
}

fn strengths(rows: &[TrendRow], threshold: u8) -> Vec<StrengthRow> {
    type Acc = (u32, u32, u32, u32);
    let mut acc: BTreeMap<String, (String, BTreeMap<i32, Acc>)> = BTreeMap::new();
    for r in rows {
        let Some(c) = &r.combo else { continue };
        for l in &c.loras {
            let e = acc.entry(model_key(&l.name)).or_insert_with(|| (short(&l.name), BTreeMap::new()));
            let a = e.1.entry((l.strength * 100.0).round() as i32).or_default();
            a.0 += 1;
            a.1 += (r.verdict == "fired") as u32;
            a.2 += (r.rating > 0) as u32;
            a.3 += (r.rating >= threshold) as u32;
        }
    }
    let mut out: Vec<StrengthRow> = Vec::new();
    for (key, (name, cells)) in acc {
        let cells: Vec<StrengthCell> = cells
            .into_iter()
            .filter(|(_, a)| a.0 >= 2)
            .map(|(s, (count, kept, rated, high))| StrengthCell {
                strength: s as f32 / 100.0,
                count,
                kept,
                keep_rate: (1.0 + kept as f64) / (2.0 + count as f64),
                rated,
                high,
            })
            .collect();
        let total: u32 = cells.iter().map(|c| c.count).sum();
        if cells.len() < 2 || total < 6 {
            continue;
        }
        let best = cells.iter().max_by(|a, b| a.keep_rate.total_cmp(&b.keep_rate)).unwrap();
        let worst = cells.iter().min_by(|a, b| a.keep_rate.total_cmp(&b.keep_rate)).unwrap();
        let range = |c: &StrengthCell| score_range(c.kept as f64, (c.count - c.kept) as f64);
        let clear = range(best).0 > range(worst).1;
        out.push(StrengthRow { key, name, best: best.strength, clear, cells });
    }
    out.sort_by(|a, b| {
        let n = |r: &StrengthRow| r.cells.iter().map(|c| c.count).sum::<u32>();
        b.clear.cmp(&a.clear).then(n(b).cmp(&n(a))).then(a.name.cmp(&b.name))
    });
    out
}

fn add_to(p: &mut Period, r: &TrendRow, threshold: u8) {
    p.count += 1;
    p.kept += (r.verdict == "fired") as u32;
    p.rated += (r.rating > 0) as u32;
    p.high += (r.rating >= threshold) as u32;
    p.nights += r.combo.is_some() as u32;
}

/// 日ごと（`tz_offset_min` は UTC から何分進んでいるか。日本は 540）
fn days(rows: &[TrendRow], threshold: u8, tz_offset_min: i32) -> Vec<Period> {
    let off = tz_offset_min as i64 * 60;
    let mut map: BTreeMap<i64, Period> = BTreeMap::new();
    for r in rows.iter().filter(|r| r.created_at > 0) {
        let day = (r.created_at + off).div_euclid(86_400);
        let p = map.entry(day).or_insert_with(|| Period { key: day, start: day * 86_400 - off, count: 0, kept: 0, rated: 0, high: 0, nights: 0 });
        add_to(p, r, threshold);
    }
    map.into_values().collect()
}

/// 夜なべの回ごと（5 枚以上）
fn nights(rows: &[TrendRow], threshold: u8) -> Vec<Period> {
    let mut map: BTreeMap<i64, Period> = BTreeMap::new();
    for r in rows.iter().filter(|r| r.combo.is_some()) {
        let Some(id) = r.run_id else { continue };
        let p = map.entry(id).or_insert_with(|| Period { key: id, start: r.created_at, count: 0, kept: 0, rated: 0, high: 0, nights: 0 });
        p.start = p.start.min(r.created_at);
        add_to(p, r, threshold);
    }
    let mut v: Vec<Period> = map.into_values().filter(|p| p.count >= 5).collect();
    v.sort_by_key(|p| (p.start, p.key));
    v
}

/// 分析に使う行（モデルを選んでいれば、そのモデルだけ）から、効き目・強さ・移り変わりを出す。
/// `multi_model` は、モデルも要素に入れるか（モデルを 1 つに絞ったときは入れない）
pub fn analyze(rows: &[TrendRow], threshold: u8, tz_offset_min: i32, multi_model: bool) -> Insight {
    let threshold = threshold.clamp(1, 5);
    let keep_rows: Vec<(&TrendRow, f64)> = rows.iter().map(|r| (r, if r.verdict == "fired" { 1.0 } else { 0.0 })).collect();
    let rated: Vec<(&TrendRow, f64)> = rows.iter().filter(|r| r.rating > 0).map(|r| (r, like_score(r.rating, threshold))).collect();
    let varied = rated.iter().any(|(_, y)| *y < 1.0) && rated.iter().any(|(_, y)| *y > 0.0);
    Insight {
        keep: estimate(&keep_rows, multi_model),
        like: (rated.len() >= MIN_RATED && varied).then(|| estimate(&rated, multi_model)),
        strengths: strengths(rows, threshold),
        days: days(rows, threshold, tz_offset_min),
        nights: nights(rows, threshold),
    }
}

/// 1970-01-01 からの日数を（年, 月, 日）に（Howard Hinnant のやり方）
fn civil(days: i64) -> (i64, u32, u32) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let m = if mp < 10 { mp + 3 } else { mp - 9 } as u32;
    (yoe + era * 400 + (m <= 2) as i64, m, d)
}

fn pts(v: f64) -> String {
    format!("{:+.0}", v * 100.0)
}

fn pct(v: f64) -> String {
    format!("{:.0}%", v * 100.0)
}

fn rate(n: u32, of: u32) -> String {
    if of == 0 {
        "—".into()
    } else {
        pct(n as f64 / of as f64)
    }
}

fn effect_line(s: &mut String, e: &Effect, what: &str) {
    let _ = writeln!(
        s,
        "- {}「{}」: {what} {} ポイント（90% の幅 {}〜{}。{} 枚、実際の割合 {}）",
        e.kind.label(),
        e.label,
        pts(e.delta),
        pts(e.lo),
        pts(e.hi),
        e.count,
        pct(e.raw_rate)
    );
}

/// LLM に要点を書かせるための集計の文（日本語。数字は集計のものだけ）
pub fn facts(t: &crate::trend::Trends, tz_offset_min: i32) -> String {
    let mut s = String::new();
    let i = &t.insight;
    let target = t.model.as_deref().map(|m| format!("モデル「{}」で生成した画像", short(m))).unwrap_or_else(|| "すべてのモデルで生成した画像".into());
    let _ = writeln!(s, "対象: {target}（まだ見ていない組み合わせ探索の画像は除く）");
    let _ = writeln!(
        s,
        "枚数: {} 枚。残した {}（{}）・棄却 {}・★を付けた {}・★{}以上 {}",
        t.total,
        t.kept,
        rate(t.kept, t.total),
        t.total - t.kept,
        t.rated,
        t.threshold,
        t.high
    );
    let _ = writeln!(s, "\n## 残りやすさ（棄却されずに残るか。全体 {}・{} 枚から見積もり）", pct(i.keep.base_rate), i.keep.rows);
    let sure: Vec<&Effect> = i.keep.effects.iter().filter(|e| e.sure).collect();
    if sure.is_empty() {
        let _ = writeln!(s, "はっきり効いている要素はまだない");
    } else {
        let _ = writeln!(s, "はっきり効いているもの:");
        for e in sure.iter().take(12) {
            effect_line(&mut s, e, "残る率");
        }
    }
    let unsure: Vec<&Effect> = i.keep.effects.iter().filter(|e| !e.sure && e.count >= 5).take(5).collect();
    if !unsure.is_empty() {
        let _ = writeln!(s, "まだはっきりしないが、差の大きいもの:");
        for e in unsure {
            effect_line(&mut s, e, "残る率");
        }
    }
    if let Some(like) = &i.like {
        let _ = writeln!(s, "\n## ★の高さ（★を付けた {} 枚。★{}以上を良いとする。全体 {}）", like.rows, t.threshold, pct(like.base_rate));
        let sure: Vec<&Effect> = like.effects.iter().filter(|e| e.sure).collect();
        if sure.is_empty() {
            let _ = writeln!(s, "はっきり効いている要素はまだない");
        }
        for e in sure.iter().take(8) {
            effect_line(&mut s, e, "良い割合");
        }
    } else {
        let _ = writeln!(s, "\n## ★の高さ\n★を付けた画像が少ないので、まだ見積もっていない（{} 枚）", t.rated);
    }
    if !i.strengths.is_empty() {
        let _ = writeln!(s, "\n## LoRA の強さごとの残る率（組み合わせ探索の記録から）");
        for r in i.strengths.iter().take(8) {
            let cells: Vec<String> = r.cells.iter().map(|c| format!("{} は {}（{} 枚）", fmt_strength(c.strength), rate(c.kept, c.count), c.count)).collect();
            let _ = writeln!(
                s,
                "- {}: {}。{}",
                r.name,
                cells.join("、"),
                if r.clear { format!("{} がはっきり残りやすい", fmt_strength(r.best)) } else { "差はまだはっきりしない".into() }
            );
        }
    }
    if !i.days.is_empty() {
        let _ = writeln!(s, "\n## 日ごと（新しい 7 日）");
        let off = tz_offset_min as i64 * 60;
        for p in i.days.iter().rev().take(7).rev() {
            let (_, m, d) = civil((p.start + off).div_euclid(86_400));
            let _ = writeln!(s, "- {m}/{d}: {} 枚（うち組み合わせ探索 {}）、残る {}、★{}以上 {} 枚", p.count, p.nights, rate(p.kept, p.count), t.threshold, p.high);
        }
    }
    if !t.compat.bad_pairs.is_empty() {
        let _ = writeln!(s, "\n## 相性の悪い組み合わせ（いっしょに使うと棄却されやすい）");
        for p in t.compat.bad_pairs.iter().take(4) {
            let _ = writeln!(s, "- 「{}」×「{}」: 棄却 {}（{} / {} 枚）", p.a, p.b, pct(p.rate as f64), p.rejected, p.count);
        }
    }
    s
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::explore::{Combo, ComboLora};

    /// 簡単な乱数（テストで同じ結果になるように）
    struct Lcg(u64);
    impl Lcg {
        fn unit(&mut self) -> f64 {
            self.0 = self.0.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            (self.0 >> 11) as f64 / (1u64 << 53) as f64
        }
    }

    fn row(loras: &[&str], prompt: &str, fired: bool, rating: u8) -> TrendRow {
        TrendRow {
            verdict: if fired { "fired" } else { "cracked" }.into(),
            rating,
            checkpoint: Some("Anima\\anima.safetensors".into()),
            sampler: Some("euler".into()),
            scheduler: Some("normal".into()),
            steps: Some(30),
            cfg: Some(4.0),
            width: 832,
            height: 1216,
            positive: prompt.into(),
            loras: loras.iter().map(|s| s.to_string()).collect(),
            created_at: 1_795_000_000,
            run_id: Some(1),
            combo: None,
        }
    }

    #[test]
    fn separates_a_bad_lora_from_what_it_is_used_with() {
        // bad は棄却されやすい。good はいつも bad と一緒に使われるが、それ自体は悪くない（単純な割合では good も悪く見える）
        let mut rng = Lcg(7);
        let mut rows = Vec::new();
        for _ in 0..400 {
            let use_bad = rng.unit() < 0.5;
            let use_good = if use_bad { rng.unit() < 0.8 } else { rng.unit() < 0.3 };
            let p_keep = if use_bad { 0.2 } else { 0.7 };
            let fired = rng.unit() < p_keep;
            let mut l = Vec::new();
            if use_bad {
                l.push("bad.safetensors");
            }
            if use_good {
                l.push("good.safetensors");
            }
            rows.push(row(&l, "1girl, solo", fired, 0));
        }
        let i = analyze(&rows, 4, 540, false);
        let bad = i.keep.effects.iter().find(|e| e.label == "bad").unwrap();
        let good = i.keep.effects.iter().find(|e| e.label == "good").unwrap();
        assert!(bad.sure && bad.delta < -0.15, "{bad:?}");
        // good の実際の残った割合は全体より低いが、見積もった効き目ははっきりしない（0 に近い）
        assert!(good.raw_rate < i.keep.base_rate, "{good:?} {}", i.keep.base_rate);
        assert!(!good.sure && good.delta.abs() < 0.1, "{good:?}");
        // はっきりしたものが先
        assert!(i.keep.effects[0].sure);
    }

    #[test]
    fn trigger_words_fold_into_the_lora_and_quality_tags_are_ignored() {
        let mut rows = Vec::new();
        for k in 0..30 {
            let with = k % 2 == 0;
            let l: &[&str] = if with { &["styles\\pastelwash.safetensors"] } else { &[] };
            let p = if with { "masterpiece, pastelwash style, 1girl, smile" } else { "masterpiece, 1girl, smile" };
            rows.push(row(l, p, k % 3 != 0, 0));
        }
        let d = design(&rows.iter().map(|r| (r, 1.0)).collect::<Vec<_>>(), false);
        let labels: Vec<&str> = d.names.iter().map(|(_, _, l)| l.as_str()).collect();
        assert!(labels.contains(&"pastelwash"), "{labels:?}");
        // トリガー語は LoRA にまとめ、品質タグとすべての画像に入っているタグは使わない
        assert!(!labels.contains(&"pastelwash style"), "{labels:?}");
        assert!(!labels.contains(&"masterpiece"), "{labels:?}");
        assert!(!labels.contains(&"smile"), "{labels:?}");
    }

    #[test]
    fn words_in_almost_every_image_are_not_compared() {
        // 1girl は 100 枚のうち 95 枚に入れる。入れていない 5 枚はすべて残ったので、比べると「崩れやすい」に見えてしまう
        let mut rows = Vec::new();
        for k in 0..100 {
            let girl = k >= 5;
            let p = match (girl, k % 2 == 0) {
                (false, _) => "scenery, rain",
                (true, true) => "1girl, smile, rain",
                (true, false) => "1girl, rain",
            };
            rows.push(row(&[], p, !girl || k % 3 == 0, 0));
        }
        let d = design(&rows.iter().map(|r| (r, 1.0)).collect::<Vec<_>>(), false);
        let labels: Vec<&str> = d.names.iter().map(|(_, _, l)| l.as_str()).collect();
        assert!(!labels.contains(&"1girl"), "{labels:?}");
        // 9 割より少ない言葉は比べる
        assert!(labels.contains(&"smile") && labels.contains(&"scenery"), "{labels:?}");
        let i = analyze(&rows, 4, 0, false);
        assert!(i.keep.effects.iter().all(|e| e.label != "1girl"));
    }

    #[test]
    fn subject_words_are_not_estimated() {
        for t in ["1girl", "2girls", "1boy", "6+girls", "solo", "no_humans", "multiple girls"] {
            assert!(is_subject_tag(t), "{t}");
        }
        for t in ["smile", "girl", "1990s (style)", "boy"] {
            assert!(!is_subject_tag(t), "{t}");
        }
        // 人物の絵だけ崩れやすくても、1girl は崩れやすい言葉に出さない
        let mut rows = Vec::new();
        for k in 0..100 {
            let girl = k % 4 == 0;
            rows.push(row(&[], if girl { "1girl, solo, smile" } else { "1cat, smile" }, if girl { k % 3 == 0 } else { k % 3 != 0 }, 0));
        }
        let d = design(&rows.iter().map(|r| (r, 1.0)).collect::<Vec<_>>(), false);
        let labels: Vec<&str> = d.names.iter().map(|(_, _, l)| l.as_str()).collect();
        assert!(!labels.contains(&"1girl") && !labels.contains(&"solo"), "{labels:?}");
    }

    #[test]
    fn too_few_rows_give_no_estimates() {
        let rows: Vec<TrendRow> = (0..5).map(|k| row(&["a.safetensors"], "1girl", k % 2 == 0, 0)).collect();
        let i = analyze(&rows, 4, 0, true);
        assert!(i.keep.effects.is_empty());
        assert_eq!(i.keep.rows, 5);
        assert!(i.like.is_none());
    }

    #[test]
    fn strengths_days_and_nights() {
        let mut rows = Vec::new();
        for k in 0..24u32 {
            let s = [0.6f32, 1.0][(k % 2) as usize];
            // 0.6 はほとんど残り、1.0 はほとんど棄却
            let fired = if s < 0.8 { k % 12 != 0 } else { k % 12 == 1 };
            let mut r = row(&["x.safetensors"], "1girl", fired, 0);
            r.combo = Some(Combo { loras: vec![ComboLora { name: "x.safetensors".into(), strength: s, trigger: None }], words: vec![] });
            r.run_id = Some(9);
            // 2 日に分ける（日本時間の 0 時をまたぐ）
            r.created_at = 1_795_000_000 + k as i64 * 3600;
            rows.push(r);
        }
        let i = analyze(&rows, 4, 540, true);
        let x = &i.strengths[0];
        assert_eq!(x.name, "x");
        assert_eq!(x.best, 0.6);
        assert!(x.clear, "{x:?}");
        assert_eq!(i.nights.len(), 1);
        assert_eq!(i.nights[0].count, 24);
        assert_eq!(i.days.iter().map(|p| p.count).sum::<u32>(), 24);
        assert!(i.days.len() >= 2);
        assert_eq!(i.days[0].nights, i.days[0].count);
        // 強さの要素も見積もりに入る
        assert!(i.keep.effects.iter().any(|e| e.kind == FeatureKind::Strength && e.label == "x 1"), "{:?}", i.keep.effects);
    }

    #[test]
    fn like_scores_follow_the_threshold() {
        assert_eq!(like_score(5, 4), 1.0);
        assert_eq!(like_score(4, 4), 1.0);
        assert_eq!(like_score(3, 4), 0.5);
        assert_eq!(like_score(2, 4), 0.0);
        assert_eq!(like_score(4, 5), 0.5);
    }

    #[test]
    fn civil_dates() {
        assert_eq!(civil(0), (1970, 1, 1));
        // 2026-11-19
        assert_eq!(civil(20_776), (2026, 11, 19));
    }
}
