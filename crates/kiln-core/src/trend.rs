//! 傾向分析: ★の高い画像に共通する設定とタグを集計する。
//!
//! 「★が高い画像では、全体と比べて何が多いか」を見るだけの単純な集計で、因果は示さない。
//! 件数が少ないうちは偶然の偏りが大きいので、件数もあわせて表示する。

use std::collections::{HashMap, HashSet};

use serde::{Deserialize, Serialize};

use crate::prompt;

/// 集計に使う画像1件分の情報。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct TrendRow {
    pub verdict: String,
    pub rating: u8,
    pub checkpoint: Option<String>,
    pub sampler: Option<String>,
    pub scheduler: Option<String>,
    pub steps: Option<u32>,
    pub cfg: Option<f32>,
    pub width: u32,
    pub height: u32,
    pub positive: String,
    pub loras: Vec<String>,
    /// 焼いた日時（UNIX 秒。日ごとの移り変わりに）
    pub created_at: i64,
    /// 焼成の回（夜なべの回ごとの移り変わりに）
    pub run_id: Option<i64>,
    /// 夜なべの組み合わせ（LoRA の強さと選んだ言葉が分かる。ふだんの焼成では強さを記録していない）
    pub combo: Option<crate::explore::Combo>,
}

/// ある設定値（モデル名など）ごとの集計。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Group {
    pub key: String,
    /// その値で焼いた枚数
    pub count: u32,
    /// そのうち焼き上がり（採用）の枚数
    pub fired: u32,
    /// そのうち★がしきい値以上の枚数
    pub high: u32,
    /// ★を付けた画像の平均（付けていなければ None）
    pub avg_rating: Option<f32>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NumStat {
    pub all_median: Option<f32>,
    pub high_median: Option<f32>,
    pub high_min: Option<f32>,
    pub high_max: Option<f32>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TagLift {
    pub tag: String,
    /// ★の高い画像のうち、このタグを含む枚数
    pub high: u32,
    /// すべての画像のうち、このタグを含む枚数
    pub all: u32,
    /// 全体に比べて★の高い画像に何倍よく出るか
    pub lift: f32,
}

/// ★の高い画像で最も多かった設定。焼成画面へそのまま渡せる。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Suggestion {
    pub checkpoint: Option<String>,
    pub sampler: Option<String>,
    pub scheduler: Option<String>,
    pub steps: Option<u32>,
    pub cfg: Option<f32>,
    pub size: Option<(u32, u32)>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Trends {
    pub threshold: u8,
    /// 選んだモデル（None ならすべてのモデル）。下の数はすべて、そのモデルの画像だけで数える
    pub model: Option<String>,
    /// モデルを選ぶ欄に出す、すべてのモデルの数（選んだモデルに関係なく）
    pub models: Vec<Group>,
    pub total: u32,
    /// 残した（焼き上がり）枚数
    pub kept: u32,
    pub rated: u32,
    pub high: u32,
    /// 数えなかった、まだ見ていない夜なべの★のない焼き上がり（コマンドで入れる）
    pub unseen: u32,
    pub checkpoints: Vec<Group>,
    pub samplers: Vec<Group>,
    pub sizes: Vec<Group>,
    pub loras: Vec<Group>,
    /// ステップ数・CFG の区切りごと（少ない順）
    pub step_groups: Vec<Group>,
    pub cfg_groups: Vec<Group>,
    pub steps: NumStat,
    pub cfg: NumStat,
    pub liked_tags: Vec<TagLift>,
    /// ★の高い画像が少なすぎるときは None
    pub suggestion: Option<Suggestion>,
    /// LoRA ごとの棄却率と、相性の悪い組み合わせ（★に関係なく、焼き上がりかどうかで数える）
    pub compat: crate::compat::Compat,
    /// 要素ごとの効き目（残りやすさ・★の高さ）・LoRA の強さ・日ごとの移り変わり（insight.rs）。画面へ送るだけで読み込みはしない
    #[serde(skip_deserializing)]
    pub insight: crate::insight::Insight,
}

/// ステップ数の区切り（鍵と、画面に出す名前）
pub(crate) fn steps_bin(s: u32) -> (String, String) {
    let (k, l) = match s {
        0..=20 => ("a", "〜20"),
        21..=25 => ("b", "21〜25"),
        26..=30 => ("c", "26〜30"),
        31..=40 => ("d", "31〜40"),
        _ => ("e", "41〜"),
    };
    (format!("steps:{k}"), l.to_string())
}

/// CFG の区切り（鍵と、画面に出す名前）
pub(crate) fn cfg_bin(c: f32) -> (String, String) {
    let (k, l) = if c <= 2.5 {
        ("a", "〜2.5")
    } else if c <= 4.0 {
        ("b", "3〜4")
    } else if c <= 5.5 {
        ("c", "4.5〜5.5")
    } else if c <= 7.0 {
        ("d", "6〜7")
    } else {
        ("e", "7.5〜")
    };
    (format!("cfg:{k}"), l.to_string())
}

/// 区切りごとに数える（区切りの順に並べる。Group の key は画面に出す名前）
fn group_bins(rows: &[&TrendRow], threshold: u8, bin: impl Fn(&TrendRow) -> Option<(String, String)>) -> Vec<Group> {
    let order: HashMap<String, String> = rows.iter().filter_map(|r| bin(r)).map(|(k, l)| (l, k)).collect();
    let mut groups = group_by(rows, threshold, |r| bin(r).map(|(_, l)| vec![l]).unwrap_or_default());
    groups.sort_by(|a, b| order.get(&a.key).cmp(&order.get(&b.key)));
    groups
}

/// 提案やタグの傾向を出すのに必要な、★の高い画像の最低枚数。
pub const MIN_HIGH: u32 = 3;
const MAX_TAGS: usize = 12;

fn median(mut v: Vec<f32>) -> Option<f32> {
    if v.is_empty() {
        return None;
    }
    v.sort_by(|a, b| a.total_cmp(b));
    let n = v.len();
    Some(if n % 2 == 1 {
        v[n / 2]
    } else {
        (v[n / 2 - 1] + v[n / 2]) / 2.0
    })
}

fn num_stat(
    rows: &[&TrendRow],
    high: &[&TrendRow],
    f: impl Fn(&TrendRow) -> Option<f32>,
) -> NumStat {
    let all: Vec<f32> = rows.iter().filter_map(|r| f(r)).collect();
    let hi: Vec<f32> = high.iter().filter_map(|r| f(r)).collect();
    NumStat {
        all_median: median(all),
        high_min: hi.iter().copied().reduce(f32::min),
        high_max: hi.iter().copied().reduce(f32::max),
        high_median: median(hi),
    }
}

fn group_by(
    rows: &[&TrendRow],
    threshold: u8,
    keys: impl Fn(&TrendRow) -> Vec<String>,
) -> Vec<Group> {
    #[derive(Default)]
    struct Acc {
        count: u32,
        fired: u32,
        high: u32,
        rating_sum: u32,
        rated: u32,
    }
    let mut map: HashMap<String, Acc> = HashMap::new();
    for r in rows {
        for key in keys(r) {
            let a = map.entry(key).or_default();
            a.count += 1;
            a.fired += (r.verdict == "fired") as u32;
            a.high += (r.rating >= threshold) as u32;
            if r.rating > 0 {
                a.rated += 1;
                a.rating_sum += r.rating as u32;
            }
        }
    }
    let mut out: Vec<Group> = map
        .into_iter()
        .map(|(key, a)| Group {
            key,
            count: a.count,
            fired: a.fired,
            high: a.high,
            avg_rating: (a.rated > 0).then(|| a.rating_sum as f32 / a.rated as f32),
        })
        .collect();
    // ★の高い枚数が多い順。同じなら枚数の多い順、最後は名前順で並びを安定させる
    out.sort_by(|a, b| {
        b.high
            .cmp(&a.high)
            .then(b.count.cmp(&a.count))
            .then(a.key.cmp(&b.key))
    });
    out
}

pub(crate) fn tags_of(r: &TrendRow) -> HashSet<String> {
    prompt::split_tags(&r.positive)
        .into_iter()
        .map(|t| prompt::normalize_tag(&t))
        .filter(|t| !t.is_empty())
        .collect()
}

/// `threshold` 以上の★を「★の高い画像」として集計する（すべてのモデル。日ごとは UTC で区切る）。
pub fn analyze(rows: &[TrendRow], threshold: u8) -> Trends {
    analyze_with(rows, threshold, None, 0)
}

/// モデルを選んで集計する（`model` が None ならすべてのモデル）。`tz_offset_min` は日ごとの区切りに使う、UTC から何分進んでいるか
pub fn analyze_with(all_rows: &[TrendRow], threshold: u8, model: Option<&str>, tz_offset_min: i32) -> Trends {
    let threshold = threshold.clamp(1, 5);
    let model = model.map(str::trim).filter(|m| !m.is_empty());
    let same = |a: &str, b: &str| a.trim().replace('\\', "/").eq_ignore_ascii_case(&b.trim().replace('\\', "/"));
    let models = group_by(&all_rows.iter().collect::<Vec<_>>(), threshold, |r| {
        vec![r.checkpoint.clone().unwrap_or_else(|| "（不明）".into())]
    });
    let scoped: Vec<TrendRow> = match model {
        Some(m) => all_rows.iter().filter(|r| r.checkpoint.as_deref().is_some_and(|c| same(c, m))).cloned().collect(),
        None => all_rows.to_vec(),
    };
    let rows = &scoped[..];
    let all: Vec<&TrendRow> = rows.iter().collect();
    let high: Vec<&TrendRow> = rows.iter().filter(|r| r.rating >= threshold).collect();

    let checkpoints = group_by(&all, threshold, |r| {
        vec![r.checkpoint.clone().unwrap_or_else(|| "（不明）".into())]
    });
    let samplers = group_by(&all, threshold, |r| match (&r.sampler, &r.scheduler) {
        (Some(s), Some(k)) => vec![format!("{s} / {k}")],
        (Some(s), None) => vec![s.clone()],
        _ => Vec::new(),
    });
    let sizes = group_by(&all, threshold, |r| {
        if r.width > 0 {
            vec![format!("{}×{}", r.width, r.height)]
        } else {
            Vec::new()
        }
    });
    let loras = group_by(&all, threshold, |r| r.loras.clone());

    let liked_tags = if high.len() as u32 >= MIN_HIGH {
        let mut all_count: HashMap<String, u32> = HashMap::new();
        let mut high_count: HashMap<String, u32> = HashMap::new();
        for r in &all {
            let is_high = r.rating >= threshold;
            for t in tags_of(r) {
                if is_high {
                    *high_count.entry(t.clone()).or_default() += 1;
                }
                *all_count.entry(t).or_default() += 1;
            }
        }
        let (h_total, a_total) = (high.len() as f32, all.len() as f32);
        let mut lifts: Vec<TagLift> = high_count
            .into_iter()
            .filter(|&(_, h)| h >= 2)
            .map(|(tag, h)| {
                let a = all_count[&tag];
                TagLift {
                    lift: (h as f32 / h_total) / (a as f32 / a_total),
                    tag,
                    high: h,
                    all: a,
                }
            })
            // 全部の画像に入っているタグ（lift = 1）は傾向として意味がない
            .filter(|t| t.lift > 1.05)
            .collect();
        lifts.sort_by(|a, b| {
            b.lift
                .total_cmp(&a.lift)
                .then(b.high.cmp(&a.high))
                .then(a.tag.cmp(&b.tag))
        });
        lifts.truncate(MAX_TAGS);
        lifts
    } else {
        Vec::new()
    };

    let suggestion = (high.len() as u32 >= MIN_HIGH).then(|| {
        fn most<T: Clone + Eq + std::hash::Hash + Ord>(
            items: impl Iterator<Item = T>,
        ) -> Option<T> {
            let mut m: HashMap<T, u32> = HashMap::new();
            for i in items {
                *m.entry(i).or_default() += 1;
            }
            // 同数なら値の小さい方（並びを安定させる）
            m.into_iter()
                .max_by(|a, b| a.1.cmp(&b.1).then(b.0.cmp(&a.0)))
                .map(|(k, _)| k)
        }
        let steps: Vec<f32> = high
            .iter()
            .filter_map(|r| r.steps.map(|s| s as f32))
            .collect();
        let cfg: Vec<f32> = high.iter().filter_map(|r| r.cfg).collect();
        Suggestion {
            checkpoint: most(high.iter().filter_map(|r| r.checkpoint.clone())),
            sampler: most(high.iter().filter_map(|r| r.sampler.clone())),
            scheduler: most(high.iter().filter_map(|r| r.scheduler.clone())),
            steps: median(steps).map(|s| s.round() as u32),
            // CFG は 0.5 刻みに丸める
            cfg: median(cfg).map(|c| (c * 2.0).round() / 2.0),
            size: most(
                high.iter()
                    .filter(|r| r.width > 0)
                    .map(|r| (r.width, r.height)),
            ),
        }
    });

    let step_groups = group_bins(&all, threshold, |r| r.steps.map(steps_bin));
    let cfg_groups = group_bins(&all, threshold, |r| r.cfg.map(cfg_bin));

    Trends {
        threshold,
        model: model.map(String::from),
        models,
        total: rows.len() as u32,
        kept: rows.iter().filter(|r| r.verdict == "fired").count() as u32,
        rated: rows.iter().filter(|r| r.rating > 0).count() as u32,
        high: high.len() as u32,
        unseen: 0,
        step_groups,
        cfg_groups,
        insight: crate::insight::analyze(rows, threshold, tz_offset_min, model.is_none()),
        steps: num_stat(&all, &high, |r| r.steps.map(|s| s as f32)),
        cfg: num_stat(&all, &high, |r| r.cfg),
        checkpoints,
        samplers,
        sizes,
        loras,
        liked_tags,
        suggestion,
        compat: crate::compat::analyze(rows),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn row(ckpt: &str, rating: u8, steps: u32, cfg: f32, prompt: &str) -> TrendRow {
        TrendRow {
            verdict: "fired".into(),
            rating,
            checkpoint: Some(ckpt.into()),
            sampler: Some("euler".into()),
            scheduler: Some("normal".into()),
            steps: Some(steps),
            cfg: Some(cfg),
            width: 832,
            height: 1216,
            positive: prompt.into(),
            loras: Vec::new(),
            ..Default::default()
        }
    }

    #[test]
    fn groups_by_checkpoint_with_high_counts() {
        let rows = vec![
            row("a", 5, 28, 6.0, "1girl, rain"),
            row("a", 4, 30, 5.0, "1girl, rain"),
            row("b", 2, 20, 7.0, "1girl"),
            TrendRow {
                verdict: "cracked".into(),
                ..row("b", 0, 20, 7.0, "1girl")
            },
        ];
        let t = analyze(&rows, 4);
        assert_eq!((t.total, t.rated, t.high), (4, 3, 2));
        assert_eq!(t.checkpoints[0].key, "a");
        assert_eq!((t.checkpoints[0].high, t.checkpoints[0].count), (2, 2));
        assert_eq!(t.checkpoints[1].fired, 1);
        assert_eq!(
            t.checkpoints[1].avg_rating,
            Some(2.0),
            "★なしは平均に含めない"
        );
        assert_eq!(t.steps.high_median, Some(29.0));
        assert_eq!(t.steps.all_median, Some(24.0));
        assert!(t.suggestion.is_none(), "★の高い画像が3枚未満なら提案しない");
        assert!(t.liked_tags.is_empty());
    }

    #[test]
    fn finds_tags_and_settings_common_in_liked_images() {
        let mut rows = vec![
            row("a", 5, 28, 6.0, "1girl, rain, umbrella"),
            row("a", 5, 30, 5.5, "1girl, rain, umbrella"),
            row("b", 4, 26, 6.5, "1girl, umbrella, night"),
        ];
        for _ in 0..5 {
            rows.push(row("b", 1, 20, 8.0, "1girl, sunny"));
        }
        let t = analyze(&rows, 4);
        let umbrella = t.liked_tags.iter().find(|x| x.tag == "umbrella").unwrap();
        assert_eq!((umbrella.high, umbrella.all), (3, 3));
        assert!((umbrella.lift - 8.0 / 3.0).abs() < 1e-4);
        assert!(
            t.liked_tags.iter().all(|x| x.tag != "1girl"),
            "全部に入るタグは傾向に出さない"
        );
        assert!(
            t.liked_tags.iter().all(|x| x.tag != "night"),
            "1回しか出ないタグは出さない"
        );

        let s = t.suggestion.unwrap();
        assert_eq!(s.checkpoint.as_deref(), Some("a"));
        assert_eq!(s.steps, Some(28));
        assert_eq!(s.cfg, Some(6.0));
        assert_eq!(s.size, Some((832, 1216)));
        assert_eq!(t.samplers[0].key, "euler / normal");
    }

    #[test]
    fn handles_empty_and_unknown_values() {
        let t = analyze(&[], 9);
        assert_eq!(t.threshold, 5);
        assert_eq!(t.total, 0);
        assert!(t.checkpoints.is_empty());
        let rows = vec![TrendRow {
            rating: 3,
            loras: vec!["x".into(), "y".into()],
            ..Default::default()
        }];
        let t = analyze(&rows, 3);
        assert_eq!(t.checkpoints[0].key, "（不明）");
        assert_eq!(t.loras.len(), 2);
        assert!(t.sizes.is_empty() && t.samplers.is_empty());
        assert_eq!(t.cfg, NumStat::default());
    }
}
