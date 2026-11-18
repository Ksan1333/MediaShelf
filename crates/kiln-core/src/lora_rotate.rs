//! 焼成の途中で LoRA を入れ替える（たとえば 100 枚焼く間に、10 枚ごとに別の LoRA にする）。
//!
//! 候補（pool）から、焼いた枚数 `every` 枚ごとに `count` 個を選び直す。
//! - 順番に: 候補の並びのとおりに、前の続きから `count` 個ずつ（最後まで行ったら最初へ）
//! - ランダム・重複なし: 候補をすべて使い切るまで、同じ LoRA を選ばない（使い切ったら混ぜ直す）
//! - ランダム・重複あり: 毎回、候補全体から選ぶ（前と同じ LoRA が続くこともある）
//!
//! 1 回に選ぶ `count` 個の中では、同じ LoRA を 2 回使わない。

use serde::{Deserialize, Serialize};

/// 入れ替える LoRA の候補
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RotLora {
    /// ComfyUI の loras フォルダからの相対パス
    pub name: String,
    pub strength: f32,
    /// 使っている間だけ本文の先頭に足すトリガー語（なければ足さない）
    #[serde(default)]
    pub trigger: Option<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "lowercase")]
pub enum RotOrder {
    /// 候補の並びのとおり
    #[default]
    Sequential,
    Random,
}

/// LoRA の入れ替えの設定
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LoraRotation {
    pub pool: Vec<RotLora>,
    /// 焼いた枚数（ひび割れ・素焼きも数える）がこの数に達するごとに入れ替える
    pub every: u32,
    /// 一度に使う数
    #[serde(default = "one")]
    pub count: u32,
    #[serde(default)]
    pub order: RotOrder,
    /// ランダムのとき、使い切る前に同じ LoRA をまた選んでもよい
    #[serde(default)]
    pub repeat: bool,
}

fn one() -> u32 {
    1
}

/// 選び方の状態
pub struct Rotator {
    cfg: LoraRotation,
    rng: u64,
    /// 順番に: 次に使う位置
    cursor: usize,
    /// ランダム・重複なし: まだ使っていない候補（後ろから取る）
    bag: Vec<usize>,
    /// 今の組（候補の位置）と、それを選んだ段（焼いた枚数 / every）
    current: Vec<usize>,
    stage: Option<u32>,
}

impl Rotator {
    /// 候補が空・every が 0 なら None（入れ替えない）
    pub fn new(cfg: LoraRotation, seed: u64) -> Option<Self> {
        if cfg.pool.is_empty() || cfg.every == 0 {
            return None;
        }
        Some(Self {
            cfg,
            rng: seed ^ 0x5DEE_CE66_D1CE_4E5B,
            cursor: 0,
            bag: Vec::new(),
            current: Vec::new(),
            stage: None,
        })
    }

    fn next_u64(&mut self) -> u64 {
        // splitmix64
        self.rng = self.rng.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.rng;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^ (z >> 31)
    }

    fn below(&mut self, n: usize) -> usize {
        (self.next_u64() % n as u64) as usize
    }

    fn shuffled(&mut self) -> Vec<usize> {
        let mut v: Vec<usize> = (0..self.cfg.pool.len()).collect();
        for i in (1..v.len()).rev() {
            let j = self.below(i + 1);
            v.swap(i, j);
        }
        v
    }

    fn pick(&mut self) -> Vec<usize> {
        let n = self.cfg.pool.len();
        let k = (self.cfg.count.max(1) as usize).min(n);
        let mut out: Vec<usize> = Vec::with_capacity(k);
        match (self.cfg.order, self.cfg.repeat) {
            (RotOrder::Sequential, _) => {
                for _ in 0..k {
                    out.push(self.cursor % n);
                    self.cursor = (self.cursor + 1) % n;
                }
            }
            (RotOrder::Random, true) => {
                let all = self.shuffled();
                out.extend(all.into_iter().take(k));
            }
            (RotOrder::Random, false) => {
                while out.len() < k {
                    if self.bag.is_empty() {
                        // 使い切ったら混ぜ直す。この組にもう入っているものは除く
                        let fresh: Vec<usize> = self.shuffled().into_iter().filter(|i| !out.contains(i)).collect();
                        self.bag = fresh;
                    }
                    match self.bag.pop() {
                        Some(i) => out.push(i),
                        None => break,
                    }
                }
            }
        }
        out
    }

    /// 焼いた枚数 `attempts`（これから焼く 1 枚の前までの数）のときに使う LoRA。
    /// 入れ替えた直後なら、2 つ目に true を返す
    pub fn at(&mut self, attempts: u32) -> (Vec<&RotLora>, bool) {
        let stage = attempts / self.cfg.every;
        let changed = self.stage != Some(stage);
        if changed {
            // 段を飛ばしたとき（試行の数え方が変わったなど）も、1 回だけ選び直す
            self.current = self.pick();
            self.stage = Some(stage);
        }
        (self.current.iter().map(|&i| &self.cfg.pool[i]).collect(), changed)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn cfg(n: usize, every: u32, count: u32, order: RotOrder, repeat: bool) -> LoraRotation {
        LoraRotation {
            pool: (0..n)
                .map(|i| RotLora { name: format!("l{i}"), strength: 0.8, trigger: None })
                .collect(),
            every,
            count,
            order,
            repeat,
        }
    }

    fn names(r: &mut Rotator, attempts: u32) -> Vec<String> {
        r.at(attempts).0.iter().map(|l| l.name.clone()).collect()
    }

    #[test]
    fn reads_the_screen_json() {
        let c: LoraRotation = serde_json::from_str(
            r#"{"pool":[{"name":"a.safetensors","strength":0.8,"trigger":"chara a"},{"name":"b","strength":0.6}],"every":10,"count":1,"order":"random","repeat":false}"#,
        )
        .unwrap();
        assert_eq!(c.order, RotOrder::Random);
        assert_eq!(c.pool[0].trigger.as_deref(), Some("chara a"));
        assert_eq!(c.pool[1].trigger, None);
    }

    #[test]
    fn sequential_walks_the_pool_every_n() {
        let mut r = Rotator::new(cfg(3, 10, 1, RotOrder::Sequential, false), 1).unwrap();
        assert_eq!(names(&mut r, 0), ["l0"]);
        assert!(!r.at(9).1);
        assert_eq!(names(&mut r, 9), ["l0"]);
        assert_eq!(names(&mut r, 10), ["l1"]);
        assert_eq!(names(&mut r, 20), ["l2"]);
        assert_eq!(names(&mut r, 30), ["l0"]);
        // 2 個ずつ
        let mut r = Rotator::new(cfg(3, 5, 2, RotOrder::Sequential, false), 1).unwrap();
        assert_eq!(names(&mut r, 0), ["l0", "l1"]);
        assert_eq!(names(&mut r, 5), ["l2", "l0"]);
    }

    #[test]
    fn random_without_repeat_uses_all_before_reusing() {
        let mut r = Rotator::new(cfg(5, 1, 1, RotOrder::Random, false), 42).unwrap();
        let mut seen: Vec<String> = (0..5).flat_map(|a| names(&mut r, a)).collect();
        seen.sort();
        assert_eq!(seen, ["l0", "l1", "l2", "l3", "l4"]);
        // 2 個ずつでも、組の中で重ならない・使い切るまで重ならない（5 個を 2 個ずつ → 2 回目まで 4 個が別）
        let mut r = Rotator::new(cfg(5, 1, 2, RotOrder::Random, false), 7).unwrap();
        for a in 0..20 {
            let s = names(&mut r, a);
            assert_eq!(s.len(), 2);
            assert_ne!(s[0], s[1]);
        }
        let mut r = Rotator::new(cfg(5, 1, 2, RotOrder::Random, false), 7).unwrap();
        let mut first4: Vec<String> = (0..2).flat_map(|a| names(&mut r, a)).collect();
        first4.sort();
        first4.dedup();
        assert_eq!(first4.len(), 4);
    }

    #[test]
    fn random_with_repeat_and_limits() {
        let mut r = Rotator::new(cfg(3, 1, 5, RotOrder::Random, true), 3).unwrap();
        // count は候補の数まで、組の中で重ならない
        let mut s = names(&mut r, 0);
        s.sort();
        assert_eq!(s, ["l0", "l1", "l2"]);
        assert!(Rotator::new(cfg(0, 1, 1, RotOrder::Random, true), 1).is_none());
        assert!(Rotator::new(cfg(2, 0, 1, RotOrder::Random, true), 1).is_none());
        // 重複ありは、いつか前と同じものが続く
        let mut r = Rotator::new(cfg(3, 1, 1, RotOrder::Random, true), 9).unwrap();
        let seq: Vec<String> = (0..60).map(|a| names(&mut r, a)[0].clone()).collect();
        assert!(seq.windows(2).any(|w| w[0] == w[1]));
    }
}
