//! ひび割れ（破綻）の判定材料を作る。
//!
//! 1. 破綻タグ: タガーが「bad hands」「extra digits」のような破綻を示すタグを出したら、それだけでひび割れにする
//! 2. 破綻スコア: 推定タグを特徴量にしたロジスティック回帰。窯出しで利用者が付けた最終判定（焼き上がり / ひび割れ）から学習する
//!
//! どちらも画像そのものではなくタグを見るため、手の指の本数のような細かな破綻は見逃すことがある。
//! 完璧な判定ではなく「怪しいものを先に落とす」ための仕組み。

use serde::{Deserialize, Serialize};
use thiserror::Error;

use crate::prompt::normalize_tag;

/// 破綻を示す Danbooru タグ（タガーの語彙に含まれていれば推定される）。
pub const DEFAULT_DEFECT_TAGS: &[&str] = &[
    "bad anatomy",
    "bad hands",
    "bad feet",
    "bad proportions",
    "extra digits",
    "fewer digits",
    "extra fingers",
    "missing fingers",
    "fused fingers",
    "extra arms",
    "extra legs",
    "extra hands",
    "extra limbs",
    "missing limb",
    "deformed",
    "malformed",
    "mutation",
];

/// 推定タグのうち、破綻を示すものを返す。
pub fn defect_tags_found(tags: &[String], defect_list: &[String]) -> Vec<String> {
    let list: Vec<String> = defect_list.iter().map(|t| normalize_tag(t)).collect();
    let mut found: Vec<String> = Vec::new();
    for t in tags {
        let n = normalize_tag(t);
        if list.contains(&n) && !found.contains(&n) {
            found.push(n);
        }
    }
    found
}

#[derive(Debug, Error, PartialEq)]
pub enum TrainError {
    #[error(
        "学習には、焼き上がりとひび割れがそれぞれ {need} 件以上必要です（今は焼き上がり {fired} 件、ひび割れ {cracked} 件）"
    )]
    NotEnough {
        need: usize,
        fired: usize,
        cracked: usize,
    },
}

/// タグから破綻のしやすさ（0〜1）を出すモデル。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CrackModel {
    pub vocab: Vec<String>,
    pub weights: Vec<f32>,
    pub bias: f32,
    pub trained_on: usize,
    /// 学習に使わなかった分で測った正解率（0〜1）
    pub holdout_accuracy: f32,
    /// 正解率を測った件数
    pub holdout_size: usize,
}

/// 学習の結果の要約（画面表示用）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct TrainSummary {
    pub samples: usize,
    pub fired: usize,
    pub cracked: usize,
    pub vocab: usize,
    pub holdout_accuracy: f32,
    pub holdout_size: usize,
    /// 破綻と結びつきの強いタグ（重みの大きい順に最大10件）
    pub top_risky_tags: Vec<String>,
}

pub const MIN_PER_CLASS: usize = 20;

fn sigmoid(x: f32) -> f32 {
    1.0 / (1.0 + (-x).exp())
}

impl CrackModel {
    fn features(&self, tags: &[String]) -> Vec<usize> {
        let mut idx: Vec<usize> = tags
            .iter()
            .filter_map(|t| {
                let n = normalize_tag(t);
                self.vocab.binary_search(&n).ok()
            })
            .collect();
        idx.sort_unstable();
        idx.dedup();
        idx
    }

    /// 破綻スコア（0〜1、高いほど破綻しやすい）。
    pub fn score(&self, tags: &[String]) -> f32 {
        let z: f32 = self.bias
            + self
                .features(tags)
                .iter()
                .map(|&i| self.weights[i])
                .sum::<f32>();
        sigmoid(z)
    }

    /// `samples` は (推定タグ, ひび割れか)。5件に1件を検証用に取り分けて正解率を測ったあと、全件で学習し直す。
    pub fn train(
        samples: &[(Vec<String>, bool)],
    ) -> Result<(CrackModel, TrainSummary), TrainError> {
        let cracked = samples.iter().filter(|(_, c)| *c).count();
        let fired = samples.len() - cracked;
        if cracked < MIN_PER_CLASS || fired < MIN_PER_CLASS {
            return Err(TrainError::NotEnough {
                need: MIN_PER_CLASS,
                fired,
                cracked,
            });
        }

        // 語彙: 3回以上出てきたタグ（多すぎると過学習するため最大 2000）
        let mut counts: std::collections::HashMap<String, usize> = std::collections::HashMap::new();
        for (tags, _) in samples {
            let mut seen: Vec<String> = tags.iter().map(|t| normalize_tag(t)).collect();
            seen.sort();
            seen.dedup();
            for t in seen {
                *counts.entry(t).or_default() += 1;
            }
        }
        let mut vocab: Vec<(String, usize)> = counts.into_iter().filter(|(_, n)| *n >= 3).collect();
        vocab.sort_by(|a, b| b.1.cmp(&a.1).then(a.0.cmp(&b.0)));
        vocab.truncate(2000);
        let mut vocab: Vec<String> = vocab.into_iter().map(|(t, _)| t).collect();
        vocab.sort();

        let fit = |rows: &[&(Vec<String>, bool)]| -> CrackModel {
            let mut m = CrackModel {
                vocab: vocab.clone(),
                weights: vec![0.0; vocab.len()],
                bias: 0.0,
                trained_on: rows.len(),
                holdout_accuracy: 0.0,
                holdout_size: 0,
            };
            let feats: Vec<(Vec<usize>, f32)> = rows
                .iter()
                .map(|(t, c)| (m.features(t), if *c { 1.0 } else { 0.0 }))
                .collect();
            // 件数の少ない側に重みを付けて、偏りを補う
            let pos = feats.iter().filter(|f| f.1 > 0.5).count().max(1) as f32;
            let neg = feats.iter().filter(|f| f.1 < 0.5).count().max(1) as f32;
            let (wp, wn) = (
                feats.len() as f32 / (2.0 * pos),
                feats.len() as f32 / (2.0 * neg),
            );
            let (lr, l2, epochs) = (0.1f32, 0.01f32, 200);
            for _ in 0..epochs {
                for (x, y) in &feats {
                    let z = m.bias + x.iter().map(|&i| m.weights[i]).sum::<f32>();
                    let w = if *y > 0.5 { wp } else { wn };
                    let g = (sigmoid(z) - y) * w;
                    m.bias -= lr * g;
                    for &i in x {
                        m.weights[i] -= lr * (g + l2 * m.weights[i]);
                    }
                }
            }
            m
        };

        let (train_rows, test_rows): (Vec<_>, Vec<_>) =
            samples.iter().enumerate().partition(|(i, _)| i % 5 != 4);
        let train_rows: Vec<&(Vec<String>, bool)> =
            train_rows.into_iter().map(|(_, s)| s).collect();
        let test_rows: Vec<&(Vec<String>, bool)> = test_rows.into_iter().map(|(_, s)| s).collect();
        let probe = fit(&train_rows);
        let correct = test_rows
            .iter()
            .filter(|(t, c)| (probe.score(t) >= 0.5) == *c)
            .count();
        let accuracy = if test_rows.is_empty() {
            0.0
        } else {
            correct as f32 / test_rows.len() as f32
        };

        let all: Vec<&(Vec<String>, bool)> = samples.iter().collect();
        let mut model = fit(&all);
        model.holdout_accuracy = accuracy;
        model.holdout_size = test_rows.len();

        let mut ranked: Vec<(usize, f32)> = model
            .weights
            .iter()
            .copied()
            .enumerate()
            .filter(|(_, w)| *w > 0.0)
            .collect();
        ranked.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
        let summary = TrainSummary {
            samples: samples.len(),
            fired,
            cracked,
            vocab: model.vocab.len(),
            holdout_accuracy: accuracy,
            holdout_size: test_rows.len(),
            top_risky_tags: ranked
                .into_iter()
                .take(10)
                .map(|(i, _)| model.vocab[i].clone())
                .collect(),
        };
        Ok((model, summary))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tags(s: &str) -> Vec<String> {
        s.split(',')
            .map(|t| t.trim().to_string())
            .filter(|t| !t.is_empty())
            .collect()
    }

    #[test]
    fn finds_defect_tags() {
        let list: Vec<String> = DEFAULT_DEFECT_TAGS.iter().map(|s| s.to_string()).collect();
        let found = defect_tags_found(
            &tags("1girl, extra_digits, Bad Hands, umbrella, bad hands"),
            &list,
        );
        assert_eq!(found, vec!["extra digits", "bad hands"]);
        assert!(defect_tags_found(&tags("1girl, umbrella"), &list).is_empty());
    }

    #[test]
    fn refuses_to_train_on_too_little_data() {
        let samples: Vec<(Vec<String>, bool)> =
            (0..10).map(|i| (tags("1girl"), i % 2 == 0)).collect();
        assert_eq!(
            CrackModel::train(&samples).unwrap_err(),
            TrainError::NotEnough {
                need: 20,
                fired: 5,
                cracked: 5
            }
        );
    }

    #[test]
    fn learns_which_tags_go_with_cracks() {
        // 「holding」「multiple views」があると破綻しやすい、という傾向を持つデータ
        let mut samples = Vec::new();
        for i in 0..120 {
            let cracked = i % 3 == 0;
            let base = if i % 2 == 0 {
                "1girl, solo, rain"
            } else {
                "1girl, solo, night"
            };
            let t = if cracked {
                format!("{base}, holding, multiple views")
            } else if i % 7 == 0 {
                format!("{base}, holding")
            } else {
                base.to_string()
            };
            samples.push((tags(&t), cracked));
        }
        let (model, summary) = CrackModel::train(&samples).unwrap();
        assert_eq!((summary.fired, summary.cracked), (80, 40));
        assert!(
            summary.holdout_accuracy >= 0.9,
            "正解率 {}",
            summary.holdout_accuracy
        );
        assert_eq!(summary.top_risky_tags[0], "multiple views");
        assert!(model.score(&tags("1girl, solo, holding, multiple views")) > 0.8);
        assert!(model.score(&tags("1girl, solo, rain")) < 0.3);
        // 語彙にないタグは無視される
        assert!((model.score(&tags("unknown tag")) - sigmoid(model.bias)).abs() < 1e-6);

        let json = serde_json::to_string(&model).unwrap();
        assert_eq!(serde_json::from_str::<CrackModel>(&json).unwrap(), model);
    }
}
