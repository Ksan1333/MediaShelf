//! 夜なべ: 寝ている間に、LoRA・強さ・言葉の組み合わせを 1 枚ごとに変えて焼き、朝に★を付けた結果から、
//! 良い組み合わせを見つけ、次の夜なべで良いものを多めに試す。
//!
//! - 1 枚ごとに、候補の LoRA から決めた数を選び、それぞれの強さを候補から選び、言葉の組ごとに 1 つ選ぶ（[`Picker::pick`]）
//! - 選んだものは画像の記録に残す（[`Combo`]。DB の `images.combo`）
//! - 結果は「要素」（LoRA・LoRA と強さ・言葉）ごとに数える（[`summarize`]）。良い: ★4 以上。悪い: ★2 以下・ひび割れ（棄却は★1 と同じ）。
//!   ★3 は半分ずつ。★を付けていない焼き上がりは、その夜なべを見た（★を付けたか棄却した画像が 1 枚でもあり、焼き終えた）なら
//!   棄却せずに残したものとして★3 と同じに数え、まだ見ていなければ数えない（2026-11-19。ユーザーは★より棄却で選り分けるため）
//! - ★を付けると分かることが多い順に並べる（[`rating_order`]）
//! - 「前の結果から良いものを多めに」なら、要素ごとに Beta(1+良い, 1+悪い) から引いた値で選ぶ（トンプソン抽出）。
//!   良いものほど選ばれやすく、試した数が少ないものもときどき選ばれる
use serde::{Deserialize, Serialize};
use std::collections::HashMap;

/// 候補の LoRA。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ExploreLora {
    pub name: String,
    /// 使うときに本文の先頭に足すトリガー語（なければ足さない）
    #[serde(default)]
    pub trigger: Option<String>,
}

/// LoRA の組。1 枚ごとに、組ごとに 1 つ選ぶ（A 組 5 個・B 組 10 個なら 5 × 10 通り）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct LoraGroup {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub loras: Vec<ExploreLora>,
}

/// 言葉の組（例: 表情 = smile / crying / angry）。1 枚ごとに 1 つ選ぶ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct WordGroup {
    pub name: String,
    pub options: Vec<String>,
}

/// 夜なべの設定（焼成の依頼に付ける）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Explore {
    /// LoRA の組（2026-11-19 から）。空でない組が 1 つでもあれば、こちらを使い、loras・lora_min・lora_max は見ない
    #[serde(default)]
    pub lora_groups: Vec<LoraGroup>,
    /// 前の形: 候補から lora_min〜lora_max 個を選ぶ
    #[serde(default)]
    pub loras: Vec<ExploreLora>,
    /// 1 枚に使う LoRA の数（最小・最大。候補の数を超えない）
    #[serde(default = "one")]
    pub lora_min: u32,
    #[serde(default = "one")]
    pub lora_max: u32,
    /// 強さの候補（空なら 0.8）
    #[serde(default)]
    pub strengths: Vec<f32>,
    #[serde(default)]
    pub words: Vec<WordGroup>,
    /// 前の夜なべの結果から、良いものを多めに試す
    #[serde(default)]
    pub learn: bool,
    /// この時刻（UNIX 秒）になったら止める
    #[serde(default)]
    pub until: Option<i64>,
    /// 何枚焼いたら止めるか（試した数。ひび割れも数える）
    #[serde(default = "default_cap")]
    pub cap: u32,
}

fn one() -> u32 {
    1
}
fn default_cap() -> u32 {
    300
}

/// 1 枚に使った組み合わせ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct Combo {
    #[serde(default)]
    pub loras: Vec<ComboLora>,
    /// 言葉の組の名前と、選んだ言葉
    #[serde(default)]
    pub words: Vec<(String, String)>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ComboLora {
    pub name: String,
    pub strength: f32,
    #[serde(default)]
    pub trigger: Option<String>,
}

impl Combo {
    /// 同じ組み合わせかを比べる鍵（LoRA は名前順）
    pub fn key(&self) -> String {
        let mut l: Vec<String> = self.loras.iter().map(|l| format!("{}@{}", short(&l.name), fmt_strength(l.strength))).collect();
        l.sort();
        let w: Vec<String> = self.words.iter().map(|(g, c)| format!("{g}={c}")).collect();
        format!("{} | {}", l.join(" + "), w.join(" / "))
    }

    /// この組み合わせの要素の鍵（数えるときに使う）
    pub fn factors(&self) -> Vec<(FactorKind, String)> {
        let mut out = Vec::new();
        if self.loras.is_empty() {
            out.push((FactorKind::Lora, NO_LORA.to_string()));
        }
        for l in &self.loras {
            out.push((FactorKind::Lora, short(&l.name)));
            out.push((FactorKind::Strength, format!("{}@{}", short(&l.name), fmt_strength(l.strength))));
        }
        for (g, c) in &self.words {
            out.push((FactorKind::Word, format!("{g}={c}")));
        }
        out
    }
}

/// LoRA を使わなかった 1 枚の要素の名前
pub const NO_LORA: &str = "（LoRA なし）";

pub(crate) fn short(name: &str) -> String {
    let base = name.rsplit(['/', '\\']).next().unwrap_or(name);
    base.strip_suffix(".safetensors").unwrap_or(base).to_string()
}

pub(crate) fn fmt_strength(s: f32) -> String {
    let r = (s * 100.0).round() / 100.0;
    let t = format!("{r:.2}");
    t.trim_end_matches('0').trim_end_matches('.').to_string()
}

/// 言葉の候補の「+」でつないだ語を、本文のタグの並びにする（例: "twintails + ahoge" → "twintails, ahoge"）
fn expand_word(c: &str) -> String {
    c.split('+').map(str::trim).filter(|t| !t.is_empty()).collect::<Vec<_>>().join(", ")
}

/// 本文に言葉を入れる。本文に `{組の名前}` があればそこへ、なければ末尾に足す。
/// 言葉の候補は「+」でつなぐと一緒に入れる。トリガー語（とセットで入れる語。カンマ区切り）は先頭に足す（もう入っていれば足さない）。
pub fn apply(body: &str, combo: &Combo) -> String {
    let mut out = body.to_string();
    let mut tail: Vec<String> = Vec::new();
    for (g, c) in &combo.words {
        let slot = format!("{{{g}}}");
        let c = expand_word(c);
        if out.contains(&slot) {
            out = out.replace(&slot, &c);
        } else if !c.is_empty() {
            tail.push(c);
        }
    }
    if !tail.is_empty() {
        let t = out.trim_end().trim_end_matches(',').to_string();
        out = if t.is_empty() { tail.join(", ") } else { format!("{t}, {}", tail.join(", ")) };
    }
    let has = |text: &str, tag: &str| text.split(',').any(|x| x.trim().eq_ignore_ascii_case(tag));
    let mut heads: Vec<String> = Vec::new();
    for l in &combo.loras {
        for t in l.trigger.as_deref().unwrap_or("").split(',').map(str::trim).filter(|t| !t.is_empty()) {
            if !has(&out, t) && !heads.iter().any(|h| h.eq_ignore_ascii_case(t)) {
                heads.push(t.to_string());
            }
        }
    }
    if !heads.is_empty() {
        out = if out.trim().is_empty() { heads.join(", ") } else { format!("{}, {out}", heads.join(", ")) };
    }
    out
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum FactorKind {
    Lora,
    Strength,
    Word,
}

/// 結果の 1 行（画像 1 枚）。
#[derive(Debug, Clone)]
pub struct Outcome {
    pub combo: Combo,
    /// ★（0 は付けていない）
    pub rating: i64,
    /// fired・cracked・bisque
    pub verdict: String,
    /// その夜なべを見たか（★を付けたか棄却した画像が 1 枚でもあり、焼き終えた回）。見た回の★のない焼き上がりは「残した」とみなす
    pub reviewed: bool,
    /// 自分で付けた印（[`BORED`] と★の理由）
    pub marks: Vec<String>,
}

/// 「飽きた」の印（似た画像が続いて見飽きた）。良い・悪いには数えず、次の夜なべでその要素を少し選びにくくする
pub const BORED: &str = "飽きた";
/// ★5 の上の「神」（★6 として保存する）。良いを★5 の 2 倍に数える
pub const GOD: i64 = 6;
/// 「飽きた」1 枚ごとに、その要素の引いた値に掛ける数（多いほど選ばれにくい）
const BORED_FACTOR: f64 = 0.85;
/// 「飽きた」を数える上限（これより多くても、それ以上は下げない）
const BORED_CAP: f64 = 8.0;

impl Outcome {
    /// 「飽きた」を付けたか
    pub fn bored(&self) -> bool {
        self.marks.iter().any(|m| m == BORED)
    }

    /// 良い・悪いの重み（見ていないもの・★を付けずに「飽きた」を付けたものは None）
    pub fn score(&self) -> Option<(f64, f64)> {
        if self.rating == 0 && self.verdict == "fired" && self.bored() {
            return None;
        }
        match (self.verdict.as_str(), self.rating) {
            (_, r) if r >= GOD => Some((2.0, 0.0)),
            (_, r) if r >= 4 => Some((1.0, 0.0)),
            (_, 3) => Some((0.5, 0.5)),
            (_, r) if (1..=2).contains(&r) => Some((0.0, 1.0)),
            ("cracked", _) => Some((0.0, 1.0)),
            ("bisque", _) => Some((0.0, 0.5)),
            // 見た夜なべで、棄却せずに残したもの（★なし）は★3 と同じ
            ("fired", _) if self.reviewed => Some((0.5, 0.5)),
            _ => None,
        }
    }
}

/// 要素ごとの数。
#[derive(Debug, Clone, PartialEq, Serialize, Default)]
#[serde(rename_all = "camelCase")]
pub struct FactorStat {
    pub kind: Option<FactorKind>,
    pub key: String,
    /// 焼いた枚数
    pub images: u32,
    /// ★を付けた枚数
    pub rated: u32,
    pub good: f64,
    pub bad: f64,
    /// ★の平均（付けたものだけ）
    pub avg_rating: Option<f64>,
    /// ひび割れの枚数
    pub cracked: u32,
    /// 良い割合の見込み（(1+良い) / (2+良い+悪い)。少ないうちは 0.5 に寄る）
    pub score: f64,
    /// 見込みの幅（90%。Beta(1+良い, 1+悪い) を正規分布で近づけたもの）。数が少ないうちは広い
    pub lo: f64,
    pub hi: f64,
    /// 「飽きた」を付けた枚数
    pub bored: u32,
    /// 印（★の理由と「飽きた」）ごとの枚数。多い順（同じなら名前の順）
    pub marks: Vec<(String, u32)>,
}

/// Beta(1+良い, 1+悪い) の分散
fn beta_var(good: f64, bad: f64) -> f64 {
    let (a, b) = (1.0 + good, 1.0 + bad);
    let s = a + b;
    a * b / (s * s * (s + 1.0))
}

/// 見込みの 90% の幅（0〜1 に収める）
pub fn score_range(good: f64, bad: f64) -> (f64, f64) {
    let m = (1.0 + good) / (2.0 + good + bad);
    let d = 1.645 * beta_var(good, bad).sqrt();
    ((m - d).max(0.0), (m + d).min(1.0))
}

#[derive(Default)]
struct Acc {
    images: u32,
    rated: u32,
    good: f64,
    bad: f64,
    rating_sum: i64,
    cracked: u32,
    bored: u32,
    marks: HashMap<String, u32>,
}

impl Acc {
    fn add(&mut self, o: &Outcome) {
        self.images += 1;
        if o.rating > 0 {
            self.rated += 1;
            self.rating_sum += o.rating;
        }
        if o.verdict == "cracked" {
            self.cracked += 1;
        }
        if o.bored() {
            self.bored += 1;
        }
        for m in &o.marks {
            *self.marks.entry(m.clone()).or_default() += 1;
        }
        if let Some((g, b)) = o.score() {
            self.good += g;
            self.bad += b;
        }
    }
    fn stat(&self, kind: Option<FactorKind>, key: String) -> FactorStat {
        let (lo, hi) = score_range(self.good, self.bad);
        FactorStat {
            kind,
            key,
            images: self.images,
            rated: self.rated,
            good: self.good,
            bad: self.bad,
            avg_rating: (self.rated > 0).then(|| self.rating_sum as f64 / self.rated as f64),
            cracked: self.cracked,
            score: (1.0 + self.good) / (2.0 + self.good + self.bad),
            lo,
            hi,
            bored: self.bored,
            marks: {
                let mut m: Vec<(String, u32)> = self.marks.iter().map(|(k, v)| (k.clone(), *v)).collect();
                m.sort_by(|a, b| b.1.cmp(&a.1).then(a.0.cmp(&b.0)));
                m
            },
        }
    }
}

/// 要素ごとに数える（見込みの高い順）。
pub fn summarize(rows: &[Outcome]) -> Vec<FactorStat> {
    let mut acc: HashMap<(FactorKind, String), Acc> = HashMap::new();
    for o in rows {
        for f in o.combo.factors() {
            acc.entry(f).or_default().add(o);
        }
    }
    let mut out: Vec<FactorStat> = acc.into_iter().map(|((k, key), a)| a.stat(Some(k), key)).collect();
    sort_stats(&mut out);
    out
}

/// 組み合わせごとに数える（見込みの高い順）。stat の key は [`Combo::key`]。
pub fn summarize_combos(rows: &[Outcome]) -> Vec<(FactorStat, Combo)> {
    let mut acc: HashMap<String, (Acc, Combo)> = HashMap::new();
    for o in rows {
        acc.entry(o.combo.key()).or_insert_with(|| (Acc::default(), o.combo.clone())).0.add(o);
    }
    let mut out: Vec<(FactorStat, Combo)> = acc.into_iter().map(|(k, (a, c))| (a.stat(None, k), c)).collect();
    out.sort_by(|(a, _), (b, _)| b.score.total_cmp(&a.score).then(b.rated.cmp(&a.rated)).then(a.key.cmp(&b.key)));
    out
}

/// ★を付けると分かることが多い順に、候補の画像（id と組み合わせ）を並べる。
/// 要素ごとに見込みの分散（Beta(1+良い, 1+悪い)）を足し合わせ、大きいもの（まだ幅の広い要素を多く含むもの）から選ぶ。
/// 1 枚選ぶたびに、その要素には★3 を付けたつもりで 1 枚ぶん足す（同じ組み合わせばかり続かないように）。同じなら前のものを先に
pub fn rating_order(history: &[Outcome], candidates: &[(i64, Combo)]) -> Vec<i64> {
    let mut acc: HashMap<(FactorKind, String), (f64, f64)> = HashMap::new();
    for o in history {
        if let Some((g, b)) = o.score() {
            for f in o.combo.factors() {
                let e = acc.entry(f).or_default();
                e.0 += g;
                e.1 += b;
            }
        }
    }
    let factors: Vec<Vec<(FactorKind, String)>> = candidates.iter().map(|(_, c)| c.factors()).collect();
    let mut left: Vec<usize> = (0..candidates.len()).collect();
    let mut out = Vec::with_capacity(candidates.len());
    while !left.is_empty() {
        let gain = |i: usize| -> f64 {
            factors[i]
                .iter()
                .map(|f| {
                    let (g, b) = acc.get(f).copied().unwrap_or((0.0, 0.0));
                    beta_var(g, b)
                })
                .sum()
        };
        let mut best = 0;
        let mut best_gain = gain(left[0]);
        for (p, &i) in left.iter().enumerate().skip(1) {
            let g = gain(i);
            if g > best_gain + 1e-12 {
                best = p;
                best_gain = g;
            }
        }
        let i = left.remove(best);
        for f in &factors[i] {
            let e = acc.entry(f.clone()).or_default();
            e.0 += 0.5;
            e.1 += 0.5;
        }
        out.push(candidates[i].0);
    }
    out
}

fn sort_stats(v: &mut [FactorStat]) {
    v.sort_by(|a, b| b.score.total_cmp(&a.score).then(b.rated.cmp(&a.rated)).then(a.key.cmp(&b.key)));
}

// ---- 選ぶ ----

/// 小さな乱数（xorshift）。シードで決まる（テストで同じ結果になるように）
pub struct Rng(u64);

impl Rng {
    pub fn new(seed: u64) -> Self {
        Self(seed.max(1))
    }
    fn next(&mut self) -> u64 {
        let mut x = self.0;
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        self.0 = x;
        x
    }
    /// 0 以上 1 未満
    fn unit(&mut self) -> f64 {
        (self.next() >> 11) as f64 / (1u64 << 53) as f64
    }
    fn below(&mut self, n: usize) -> usize {
        (self.next() % n.max(1) as u64) as usize
    }
    /// ガンマ分布（形 k ≥ 1。Marsaglia と Tsang のやり方）
    fn gamma(&mut self, k: f64) -> f64 {
        let k = k.max(1.0);
        let d = k - 1.0 / 3.0;
        let c = 1.0 / (9.0 * d).sqrt();
        loop {
            // 正規分布（Box–Muller）
            let u1 = self.unit().max(1e-12);
            let u2 = self.unit();
            let z = (-2.0 * u1.ln()).sqrt() * (2.0 * std::f64::consts::PI * u2).cos();
            let v = (1.0 + c * z).powi(3);
            if v <= 0.0 {
                continue;
            }
            let u = self.unit().max(1e-12);
            if u.ln() < 0.5 * z * z + d - d * v + d * v.ln() {
                return d * v;
            }
        }
    }
    /// Beta(a, b)（a, b ≥ 1）
    fn beta(&mut self, a: f64, b: f64) -> f64 {
        let x = self.gamma(a);
        let y = self.gamma(b);
        x / (x + y)
    }
}

/// 1 枚ごとに組み合わせを選ぶ。
pub struct Picker {
    cfg: Explore,
    /// 学ぶとき: 要素ごとの（良い, 悪い）
    prior: HashMap<(FactorKind, String), (f64, f64)>,
    /// 学ぶとき: 要素ごとの「飽きた」の枚数
    bored: HashMap<(FactorKind, String), f64>,
    rng: Rng,
}

impl Picker {
    /// `history` は前の夜なべの結果（学ばないなら空でよい）
    pub fn new(cfg: Explore, history: &[Outcome], seed: u64) -> Self {
        let mut prior: HashMap<(FactorKind, String), (f64, f64)> = HashMap::new();
        let mut bored: HashMap<(FactorKind, String), f64> = HashMap::new();
        if cfg.learn {
            for o in history {
                if let Some((g, b)) = o.score() {
                    for f in o.combo.factors() {
                        let e = prior.entry(f).or_default();
                        e.0 += g;
                        e.1 += b;
                    }
                }
                if o.bored() {
                    for f in o.combo.factors() {
                        *bored.entry(f).or_default() += 1.0;
                    }
                }
            }
        }
        Self { cfg, prior, bored, rng: Rng::new(seed) }
    }

    /// 焼いた 1 枚の結果を足す（同じ夜のうちにも学ぶ。★はまだないので、ひび割れだけが効く）
    pub fn observe(&mut self, o: &Outcome) {
        if !self.cfg.learn {
            return;
        }
        if let Some((g, b)) = o.score() {
            for f in o.combo.factors() {
                let e = self.prior.entry(f).or_default();
                e.0 += g;
                e.1 += b;
            }
        }
    }

    /// 要素の引いた値（学ばないなら一様な乱数）
    fn draw(&mut self, kind: FactorKind, key: &str) -> f64 {
        if !self.cfg.learn {
            return self.rng.unit();
        }
        let f = (kind, key.to_string());
        let (g, b) = self.prior.get(&f).copied().unwrap_or((0.0, 0.0));
        // 「飽きた」が多い要素ほど、引いた値を小さくして選びにくくする（ほかの組み合わせを多めに試す）
        let n = self.bored.get(&f).copied().unwrap_or(0.0).min(BORED_CAP);
        self.rng.beta(1.0 + g, 1.0 + b) * BORED_FACTOR.powf(n)
    }

    /// 候補から LoRA を外す（素材の画面で OFF にした・消したなどで ComfyUI にない LoRA を、夜なべの途中で除く）。
    /// 区切り（\ と /）と大文字・小文字の違いは同じとみなす。外したら true
    pub fn drop_lora(&mut self, name: &str) -> bool {
        let key = |s: &str| s.trim().replace('/', "\\").to_lowercase();
        let target = key(name);
        let count = |c: &Explore| c.loras.len() + c.lora_groups.iter().map(|g| g.loras.len()).sum::<usize>();
        let before = count(&self.cfg);
        self.cfg.loras.retain(|l| key(&l.name) != target);
        for g in &mut self.cfg.lora_groups {
            g.loras.retain(|l| key(&l.name) != target);
        }
        count(&self.cfg) < before
    }

    /// 強さの候補から 1 つ（学ぶときは引いた値の大きいもの）
    fn pick_strength(&mut self, l: &ExploreLora) -> f32 {
        let strengths = if self.cfg.strengths.is_empty() { vec![0.8] } else { self.cfg.strengths.clone() };
        strengths
            .iter()
            .map(|s| (self.draw(FactorKind::Strength, &format!("{}@{}", short(&l.name), fmt_strength(*s))), *s))
            .max_by(|a, b| a.0.total_cmp(&b.0))
            .map(|(_, s)| s)
            .unwrap_or(0.8)
    }

    /// 組ごとに 1 つ
    fn pick_groups(&mut self) -> Vec<ComboLora> {
        let groups = self.cfg.lora_groups.clone();
        let mut out: Vec<ComboLora> = Vec::new();
        for g in &groups {
            let best = g
                .loras
                .iter()
                .filter(|l| !l.name.trim().is_empty() && !out.iter().any(|o| o.name == l.name))
                .map(|l| (self.draw(FactorKind::Lora, &short(&l.name)), l))
                .max_by(|a, b| a.0.total_cmp(&b.0))
                .map(|(_, l)| l.clone());
            if let Some(l) = best {
                let strength = self.pick_strength(&l);
                out.push(ComboLora { name: l.name, strength, trigger: l.trigger });
            }
        }
        out
    }

    pub fn pick(&mut self) -> Combo {
        let words = self.pick_words();
        if self.cfg.lora_groups.iter().any(|g| !g.loras.is_empty()) {
            return Combo { loras: self.pick_groups(), words };
        }
        let n = self.cfg.loras.len() as u32;
        let lo = self.cfg.lora_min.min(n);
        let hi = self.cfg.lora_max.max(lo).min(n);
        let k = if hi > lo { lo + self.rng.below((hi - lo + 1) as usize) as u32 } else { lo } as usize;
        // LoRA: 引いた値の大きい順に k 個
        let pool = self.cfg.loras.clone();
        let mut drawn: Vec<(f64, &ExploreLora)> = pool.iter().map(|l| (self.draw(FactorKind::Lora, &short(&l.name)), l)).collect();
        drawn.sort_by(|a, b| b.0.total_cmp(&a.0));
        let chosen: Vec<ExploreLora> = drawn.into_iter().take(k).map(|(_, l)| l.clone()).collect();
        let mut loras = Vec::new();
        for l in chosen {
            let strength = self.pick_strength(&l);
            loras.push(ComboLora { name: l.name, strength, trigger: l.trigger });
        }
        Combo { loras, words }
    }

    /// 言葉: 組ごとに 1 つ
    fn pick_words(&mut self) -> Vec<(String, String)> {
        let groups = self.cfg.words.clone();
        let mut words = Vec::new();
        for g in &groups {
            let opts: Vec<&String> = g.options.iter().filter(|o| !o.trim().is_empty()).collect();
            if opts.is_empty() {
                continue;
            }
            let best = opts
                .iter()
                .map(|o| (self.draw(FactorKind::Word, &format!("{}={}", g.name, o.trim())), *o))
                .max_by(|a, b| a.0.total_cmp(&b.0))
                .map(|(_, o)| o.trim().to_string())
                .unwrap_or_default();
            words.push((g.name.clone(), best));
        }
        words
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn cfg(learn: bool) -> Explore {
        Explore {
            lora_groups: vec![],
            loras: vec![
                ExploreLora { name: "styles/good-style.safetensors".into(), trigger: Some("goodstyle".into()) },
                ExploreLora { name: "bad-style.safetensors".into(), trigger: None },
                ExploreLora { name: "other.safetensors".into(), trigger: None },
            ],
            lora_min: 1,
            lora_max: 1,
            strengths: vec![0.6, 1.0],
            words: vec![WordGroup { name: "face".into(), options: vec!["smile".into(), "crying".into(), " ".into()] }],
            learn,
            until: None,
            cap: 100,
        }
    }

    fn outcome(lora: &str, strength: f32, word: &str, rating: i64, verdict: &str) -> Outcome {
        Outcome {
            combo: Combo {
                loras: vec![ComboLora { name: lora.into(), strength, trigger: None }],
                words: vec![("face".into(), word.into())],
            },
            rating,
            verdict: verdict.into(),
            reviewed: false,
            marks: vec![],
        }
    }

    #[test]
    fn bored_is_not_good_or_bad_and_god_counts_double() {
        let mut o = outcome("a.safetensors", 0.8, "smile", 0, "fired");
        o.reviewed = true;
        assert_eq!(o.score(), Some((0.5, 0.5)));
        o.marks = vec![BORED.into()];
        // ★を付けずに「飽きた」なら数えない
        assert_eq!(o.score(), None);
        // ★を付けていれば★で数える。ひび割れはひび割れで数える
        o.rating = 2;
        assert_eq!(o.score(), Some((0.0, 1.0)));
        o.rating = 0;
        o.verdict = "cracked".into();
        assert_eq!(o.score(), Some((0.0, 1.0)));
        // 神は★5 の 2 倍
        assert_eq!(outcome("a.safetensors", 0.8, "smile", GOD, "fired").score(), Some((2.0, 0.0)));
        assert_eq!(outcome("a.safetensors", 0.8, "smile", 5, "fired").score(), Some((1.0, 0.0)));
        // 数えた結果に「飽きた」と理由の数が出る
        let mut rows = vec![outcome("a.safetensors", 0.8, "smile", 0, "fired"), outcome("a.safetensors", 0.8, "smile", 4, "fired")];
        rows[0].marks = vec![BORED.into()];
        rows[1].marks = vec!["キャラが似ていない".into()];
        let s = summarize(&rows);
        let a = s.iter().find(|f| f.key == "a").unwrap();
        assert_eq!((a.images, a.bored, a.good, a.bad), (2, 1, 1.0, 0.0));
        assert_eq!(a.marks, vec![("キャラが似ていない".to_string(), 1), (BORED.to_string(), 1)]);
    }

    #[test]
    fn bored_factors_are_picked_less() {
        // bad-style にだけ「飽きた」が続いた（★はなし）。良い・悪いは同じでも、選ばれにくくなる
        let mut history = Vec::new();
        for _ in 0..10 {
            let mut o = outcome("bad-style.safetensors", 0.6, "crying", 0, "fired");
            o.reviewed = true;
            o.marks = vec![BORED.into()];
            history.push(o);
        }
        let mut p = Picker::new(cfg(true), &history, 5);
        let n = (0..300).filter(|_| short(&p.pick().loras[0].name) == "bad-style").count();
        assert!(n < 50, "bad-style {n}");
        // 言葉も同じ
        let mut p = Picker::new(cfg(true), &history, 9);
        let crying = (0..300).filter(|_| p.pick().words[0].1 == "crying").count();
        assert!(crying < 100, "crying {crying}");
        // 学ばないなら関係ない
        let mut p = Picker::new(cfg(false), &history, 5);
        let n = (0..300).filter(|_| short(&p.pick().loras[0].name) == "bad-style").count();
        assert!((60..140).contains(&n), "{n}");
    }

    #[test]
    fn applies_words_and_triggers() {
        let c = Combo {
            loras: vec![ComboLora { name: "a.safetensors".into(), strength: 0.8, trigger: Some("aaa".into()) }],
            words: vec![("face".into(), "smile".into()), ("place".into(), "beach".into())],
        };
        assert_eq!(apply("1girl, {face}, solo", &c), "aaa, 1girl, smile, solo, beach");
        // トリガー語がもう入っていれば足さない
        assert_eq!(apply("aaa, 1girl,", &Combo { words: vec![], ..c.clone() }), "aaa, 1girl,");
        assert_eq!(apply("", &Combo { loras: vec![], ..c.clone() }), "smile, beach");
        // 「+」でつないだ言葉は一緒に入れる。トリガー語のセット（カンマ区切り）も、ないものだけ先頭に足す
        let c2 = Combo {
            loras: vec![ComboLora { name: "a.safetensors".into(), strength: 0.8, trigger: Some("aaa, ahoge".into()) }],
            words: vec![("hair".into(), "twintails + ahoge".into()), ("face".into(), "smile+ blush".into())],
        };
        // （ahoge は言葉で入るので、トリガー語のセットからは重ねて足さない）
        assert_eq!(apply("aaa, 1girl, {hair}", &c2), "aaa, 1girl, twintails, ahoge, smile, blush");
        assert_eq!(apply("1girl", &Combo { words: vec![], ..c2 }), "aaa, ahoge, 1girl");
    }

    #[test]
    fn picks_within_the_limits() {
        let mut c = cfg(false);
        c.lora_min = 0;
        c.lora_max = 2;
        let mut p = Picker::new(c, &[], 7);
        let mut counts = [0; 3];
        for _ in 0..300 {
            let combo = p.pick();
            assert!(combo.loras.len() <= 2);
            counts[combo.loras.len()] += 1;
            // 同じ LoRA を 2 回使わない
            if combo.loras.len() == 2 {
                assert_ne!(combo.loras[0].name, combo.loras[1].name);
            }
            assert!(combo.loras.iter().all(|l| l.strength == 0.6 || l.strength == 1.0));
            // 空の言葉は選ばない
            assert!(combo.words[0].1 == "smile" || combo.words[0].1 == "crying");
        }
        assert!(counts.iter().all(|&n| n > 50), "{counts:?}");
    }

    #[test]
    fn picks_one_from_each_lora_group() {
        let lora = |n: &str| ExploreLora { name: n.into(), trigger: None };
        let mut c = cfg(false);
        c.lora_groups = vec![
            LoraGroup { name: "A".into(), loras: vec![lora("a1"), lora("a2")] },
            LoraGroup { name: "B".into(), loras: vec![lora("b1"), lora("b2"), lora("b3")] },
            LoraGroup::default(),
        ];
        let mut p = Picker::new(c, &[], 11);
        let mut seen = std::collections::HashSet::new();
        for _ in 0..400 {
            let combo = p.pick();
            assert_eq!(combo.loras.len(), 2, "{combo:?}");
            assert!(combo.loras[0].name.starts_with('a'));
            assert!(combo.loras[1].name.starts_with('b'));
            seen.insert((combo.loras[0].name.clone(), combo.loras[1].name.clone()));
        }
        // 2 × 3 通りがすべて出る
        assert_eq!(seen.len(), 6);
        // 前の形の設定（組なし）も読める
        let old: Explore = serde_json::from_str(r#"{"loras":[{"name":"x"}],"loraMin":1,"loraMax":1}"#).unwrap();
        assert!(old.lora_groups.is_empty());
        assert_eq!(Picker::new(old, &[], 1).pick().loras.len(), 1);
    }

    #[test]
    fn dropped_lora_is_never_picked_again() {
        let lora = |n: &str| ExploreLora { name: n.into(), trigger: None };
        let mut c = cfg(false);
        c.lora_groups = vec![
            LoraGroup { name: "A".into(), loras: vec![lora("Anima\\a1.safetensors"), lora("Anima\\LidaZA.safetensors")] },
            LoraGroup { name: "B".into(), loras: vec![lora("Anima/LidaZA.safetensors")] },
        ];
        let mut p = Picker::new(c, &[], 5);
        // 区切りと大文字・小文字が違っても同じ LoRA として外す。2 回目は外すものがない
        assert!(p.drop_lora("anima/lidaza.safetensors"));
        assert!(!p.drop_lora("Anima\\LidaZA.safetensors"));
        for _ in 0..200 {
            let combo = p.pick();
            // B 組は空になったので、A 組の残りの 1 つだけ
            assert_eq!(combo.loras.len(), 1, "{combo:?}");
            assert_eq!(combo.loras[0].name, "Anima\\a1.safetensors");
        }
        // 前の形（組なし）の候補からも外せる。全部なくなれば LoRA なしで焼く
        let mut old = cfg(false);
        old.loras = vec![lora("x.safetensors")];
        let mut p = Picker::new(old, &[], 2);
        assert!(p.drop_lora("x.safetensors"));
        assert!(p.pick().loras.is_empty());
    }

    #[test]
    fn learning_prefers_what_was_rated_well() {
        let mut history = Vec::new();
        for _ in 0..20 {
            history.push(outcome("styles/good-style.safetensors", 1.0, "smile", 5, "fired"));
            history.push(outcome("bad-style.safetensors", 0.6, "crying", 1, "fired"));
            history.push(outcome("other.safetensors", 0.6, "crying", 0, "cracked"));
        }
        let mut p = Picker::new(cfg(true), &history, 3);
        let mut good = 0;
        let mut smile = 0;
        for _ in 0..200 {
            let c = p.pick();
            if short(&c.loras[0].name) == "good-style" {
                good += 1;
            }
            if c.words[0].1 == "smile" {
                smile += 1;
            }
        }
        assert!(good > 170, "good {good}");
        assert!(smile > 170, "smile {smile}");
        // 学ばないなら偏らない
        let mut p = Picker::new(cfg(false), &history, 3);
        let good = (0..300).filter(|_| short(&p.pick().loras[0].name) == "good-style").count();
        assert!((60..140).contains(&good), "{good}");
    }

    #[test]
    fn summarizes_by_factor_and_combo() {
        let rows = vec![
            outcome("a.safetensors", 0.8, "smile", 5, "fired"),
            outcome("a.safetensors", 0.8, "smile", 4, "fired"),
            outcome("a.safetensors", 1.0, "crying", 0, "cracked"),
            outcome("b.safetensors", 0.8, "smile", 0, "fired"),
        ];
        let s = summarize(&rows);
        let a = s.iter().find(|x| x.key == "a").unwrap();
        assert_eq!((a.images, a.rated, a.cracked), (3, 2, 1));
        assert_eq!(a.avg_rating, Some(4.5));
        assert!((a.score - 3.0 / 5.0).abs() < 1e-9);
        // ★のない焼き上がりは良い・悪いに数えない
        let b = s.iter().find(|x| x.key == "b").unwrap();
        assert_eq!((b.good, b.bad, b.score), (0.0, 0.0, 0.5));
        assert!(s.iter().any(|x| x.key == "face=smile" && x.kind == Some(FactorKind::Word)));
        assert!(s.iter().any(|x| x.key == "a@0.8" && x.kind == Some(FactorKind::Strength)));
        let combos = summarize_combos(&rows);
        assert_eq!(combos[0].0.key, "a@0.8 | face=smile");
        assert_eq!(combos[0].0.rated, 2);
    }

    #[test]
    fn kept_images_count_once_the_night_was_reviewed() {
        let mut o = outcome("a.safetensors", 0.8, "smile", 0, "fired");
        // まだ見ていない夜なべの★のない焼き上がりは数えない
        assert_eq!(o.score(), None);
        // 見た（★か棄却がある）夜なべで残したものは★3 と同じ
        o.reviewed = true;
        assert_eq!(o.score(), Some((0.5, 0.5)));
        // 棄却は見たかに関係なく★1 と同じ。★はそのまま
        assert_eq!(outcome("a.safetensors", 0.8, "smile", 0, "cracked").score(), Some((0.0, 1.0)));
        o.rating = 5;
        assert_eq!(o.score(), Some((1.0, 0.0)));
        // 棄却が多い LoRA は、残したものの多い LoRA より見込みが低い（前は★のない焼き上がりを数えず、試した数の少ないほうが高く出ていた）
        let mut rows = Vec::new();
        for i in 0..20 {
            let mut x = outcome("often.safetensors", 0.8, "smile", 0, if i < 10 { "cracked" } else { "fired" });
            x.reviewed = true;
            rows.push(x);
        }
        for _ in 0..3 {
            let mut x = outcome("rare.safetensors", 0.8, "smile", 0, "cracked");
            x.reviewed = true;
            rows.push(x);
        }
        let s = summarize(&rows);
        let often = s.iter().find(|x| x.key == "often").unwrap();
        let rare = s.iter().find(|x| x.key == "rare").unwrap();
        assert!(often.score > rare.score, "{} {}", often.score, rare.score);
    }

    #[test]
    fn ranges_narrow_as_results_grow() {
        let (lo0, hi0) = score_range(0.0, 0.0);
        let (lo1, hi1) = score_range(10.0, 10.0);
        assert!(lo0 < lo1 && hi1 < hi0, "{lo0} {hi0} {lo1} {hi1}");
        assert!(lo1 < 0.5 && 0.5 < hi1);
        let (lo, hi) = score_range(40.0, 0.0);
        assert!(lo > 0.85 && hi <= 1.0, "{lo} {hi}");
        let rows = vec![outcome("a.safetensors", 0.8, "smile", 5, "fired")];
        let a = summarize(&rows).into_iter().find(|x| x.key == "a").unwrap();
        assert!(a.lo < a.score && a.score < a.hi);
    }

    #[test]
    fn rating_order_starts_with_what_is_least_known() {
        // a はたくさん★が付いている。b・c はまだ
        let mut history: Vec<Outcome> = (0..12).map(|_| outcome("a.safetensors", 0.8, "smile", 5, "fired")).collect();
        history.push(outcome("b.safetensors", 0.8, "smile", 0, "fired"));
        let combo = |l: &str, w: &str| Combo { loras: vec![ComboLora { name: l.into(), strength: 0.8, trigger: None }], words: vec![("face".into(), w.into())] };
        let candidates = vec![
            (1, combo("a.safetensors", "smile")),
            (2, combo("b.safetensors", "crying")),
            (3, combo("b.safetensors", "crying")),
            (4, combo("c.safetensors", "angry")),
        ];
        let order = rating_order(&history, &candidates);
        assert_eq!(order.len(), 4);
        // よく分かっている a は最後。同じ組み合わせ（2 と 3）は続けない
        assert_eq!(*order.last().unwrap(), 1);
        let p2 = order.iter().position(|&x| x == 2).unwrap();
        let p3 = order.iter().position(|&x| x == 3).unwrap();
        assert!(p2.abs_diff(p3) > 1, "{order:?}");
        assert!(rating_order(&history, &[]).is_empty());
    }
}
