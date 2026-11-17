//! 目標枚数モード。「焼き上がり」が目標枚数そろったら終了する。
//!
//! 生成と判定の実行自体は呼び出し側が行い、ここでは数の管理と
//! 「次を投入してよいか」の判断、シードの払い出しだけを受け持つ。

use serde::{Deserialize, Serialize};

use crate::gate::{Reason, Verdict};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RunStatus {
    Running,
    /// 目標枚数を達成
    Done,
    /// 試行の上限に達して打ち切り
    GaveUp,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct TargetRun {
    pub target: u32,
    pub max_attempts: u32,
    pub fired: u32,
    pub cracked: u32,
    pub bisque: u32,
    seed_state: u64,
    /// 棄却理由の集計（理由の種類 → 件数）
    pub reason_counts: Vec<(String, u32)>,
}

impl TargetRun {
    /// `max_attempts` が None なら目標枚数の5倍。
    pub fn new(target: u32, max_attempts: Option<u32>, seed: u64) -> Self {
        let target = target.max(1);
        Self {
            target,
            max_attempts: max_attempts.unwrap_or(target * 5).max(target),
            fired: 0,
            cracked: 0,
            bisque: 0,
            seed_state: seed,
            reason_counts: Vec::new(),
        }
    }

    pub fn attempts(&self) -> u32 {
        self.fired + self.cracked + self.bisque
    }

    pub fn status(&self) -> RunStatus {
        if self.fired >= self.target {
            RunStatus::Done
        } else if self.attempts() >= self.max_attempts {
            RunStatus::GaveUp
        } else {
            RunStatus::Running
        }
    }

    /// 判定済みの枚数に対する棄却の割合（0〜1）。
    pub fn reject_rate(&self) -> f32 {
        match self.attempts() {
            0 => 0.0,
            n => (self.cracked + self.bisque) as f32 / n as f32,
        }
    }

    /// 生成中の枚数 `in_flight` を考えて、もう1枚投入してよいか。
    pub fn should_enqueue(&self, in_flight: u32) -> bool {
        self.status() == RunStatus::Running
            && self.fired + in_flight < self.target
            && self.attempts() + in_flight < self.max_attempts
    }

    /// 次の生成に使うシード（splitmix64。再現できるよう開始値から決まる）。
    pub fn next_seed(&mut self) -> u64 {
        self.seed_state = self.seed_state.wrapping_add(0x9E37_79B9_7F4A_7C15);
        let mut z = self.seed_state;
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        // ComfyUI のシードは 0〜2^53 程度が扱いやすい
        (z ^ (z >> 31)) & ((1 << 53) - 1)
    }

    /// 次の生成に使うシード。シード固定（`fixed`）なら、1 枚目はそのシード、2 枚目からは 1 ずつ足したもの
    /// （A1111 の Batch count と同じ）。同じシードでは同じ画像になり、ComfyUI もキャッシュから同じ画像を返すため、
    /// 固定のまま枚数を増やしても同じ画像が並ばないようにする。判定が出るまで（失敗してやり直すとき）は同じシード。
    /// 固定でなければ `next_seed`。
    pub fn seed_for(&mut self, fixed: Option<u64>) -> u64 {
        match fixed {
            Some(s) => s.wrapping_add(u64::from(self.attempts())),
            None => self.next_seed(),
        }
    }

    pub fn record(&mut self, v: &Verdict) {
        let reasons: &[Reason] = match v {
            Verdict::Fired { .. } => {
                self.fired += 1;
                &[]
            }
            Verdict::Cracked { reasons } => {
                self.cracked += 1;
                reasons
            }
            Verdict::Bisque { reasons } => {
                self.bisque += 1;
                reasons
            }
        };
        for r in reasons {
            let key = reason_key(r).to_string();
            match self.reason_counts.iter_mut().find(|(k, _)| *k == key) {
                Some((_, n)) => *n += 1,
                None => self.reason_counts.push((key, 1)),
            }
        }
        self.reason_counts.sort_by(|a, b| b.1.cmp(&a.1));
    }
}

fn reason_key(r: &Reason) -> &'static str {
    match r {
        Reason::Blank { .. } => "真っ黒・単色",
        Reason::BrokenScore { .. } => "破綻スコア超過",
        Reason::PartCheck { .. } => "部位チェック不合格",
        Reason::KeyTagMissing { .. } => "重要タグの欠落",
        Reason::LowMatch { .. } => "タグ一致率不足",
        Reason::Failed { .. } => "生成の失敗",
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fired() -> Verdict {
        Verdict::Fired {
            match_rate: Some(0.9),
        }
    }
    fn cracked() -> Verdict {
        Verdict::Cracked {
            reasons: vec![Reason::BrokenScore {
                score: 0.6,
                max: 0.4,
            }],
        }
    }
    fn bisque() -> Verdict {
        Verdict::Bisque {
            reasons: vec![Reason::LowMatch {
                rate: 0.4,
                min: 0.6,
            }],
        }
    }

    #[test]
    fn finishes_when_target_is_reached() {
        let mut run = TargetRun::new(2, None, 1);
        assert_eq!(run.max_attempts, 10);
        run.record(&cracked());
        run.record(&fired());
        assert_eq!(run.status(), RunStatus::Running);
        run.record(&fired());
        assert_eq!(run.status(), RunStatus::Done);
        assert!(!run.should_enqueue(0));
    }

    #[test]
    fn gives_up_at_attempt_limit() {
        let mut run = TargetRun::new(3, Some(4), 1);
        for _ in 0..4 {
            run.record(&bisque());
        }
        assert_eq!(run.status(), RunStatus::GaveUp);
        assert_eq!(run.reject_rate(), 1.0);
        assert_eq!(run.reason_counts, vec![("タグ一致率不足".to_string(), 4)]);
    }

    #[test]
    fn lookahead_does_not_overshoot() {
        let mut run = TargetRun::new(3, None, 1);
        run.record(&fired());
        run.record(&fired());
        // 残り1枚。1枚生成中ならもう投入しない
        assert!(run.should_enqueue(0));
        assert!(!run.should_enqueue(1));
    }

    #[test]
    fn max_attempts_is_at_least_target() {
        assert_eq!(TargetRun::new(10, Some(3), 1).max_attempts, 10);
        assert_eq!(TargetRun::new(0, None, 1).target, 1);
    }

    #[test]
    fn fixed_seed_steps_by_one_after_the_first_image() {
        let mut run = TargetRun::new(3, None, 42);
        let fixed = Some(3_715_658_302);
        assert_eq!(run.seed_for(fixed), 3_715_658_302);
        // 判定が出る前に失敗してやり直すときは、同じシードのまま
        assert_eq!(run.seed_for(fixed), 3_715_658_302);
        run.record(&Verdict::Fired { match_rate: None });
        assert_eq!(run.seed_for(fixed), 3_715_658_303);
        run.record(&Verdict::Cracked { reasons: Vec::new() });
        assert_eq!(run.seed_for(fixed), 3_715_658_304);
        // 上限で折り返す
        let mut edge = TargetRun::new(2, None, 1);
        edge.record(&Verdict::Fired { match_rate: None });
        assert_eq!(edge.seed_for(Some(u64::MAX)), 0);
        // 固定でなければ、開始値から決まる別々のシード
        let mut a = TargetRun::new(2, None, 42);
        let mut b = TargetRun::new(2, None, 42);
        assert_eq!(a.seed_for(None), b.next_seed());
        assert_ne!(a.seed_for(None), a.seed_for(None));
    }

    #[test]
    fn seeds_are_reproducible_and_distinct() {
        let mut a = TargetRun::new(1, None, 42);
        let mut b = TargetRun::new(1, None, 42);
        let sa: Vec<u64> = (0..5).map(|_| a.next_seed()).collect();
        let sb: Vec<u64> = (0..5).map(|_| b.next_seed()).collect();
        assert_eq!(sa, sb);
        let mut uniq = sa.clone();
        uniq.dedup();
        assert_eq!(uniq.len(), 5);
        assert!(sa.iter().all(|s| *s < (1 << 53)));
    }

    #[test]
    fn reasons_are_sorted_by_count() {
        let mut run = TargetRun::new(10, None, 1);
        run.record(&bisque());
        run.record(&cracked());
        run.record(&cracked());
        assert_eq!(run.reason_counts[0], ("破綻スコア超過".to_string(), 2));
    }
}
