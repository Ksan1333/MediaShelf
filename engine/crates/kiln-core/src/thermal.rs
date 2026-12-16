//! 温度による一時停止・再開の判断（窯の温度）。
//!
//! 停止と再開の温度に差（ヒステリシス）を付け、冷却時間も待つことで、
//! 「止まる→すぐ再開→また止まる」の繰り返しを防ぐ。

use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ThermalConfig {
    pub warn_c: f32,
    pub pause_c: f32,
    pub resume_c: f32,
    pub cooldown_secs: u64,
    pub emergency_c: f32,
}

impl Default for ThermalConfig {
    fn default() -> Self {
        Self {
            warn_c: 83.0,
            pause_c: 87.0,
            resume_c: 75.0,
            cooldown_secs: 180,
            emergency_c: 92.0,
        }
    }
}

#[derive(Debug, Error, PartialEq)]
pub enum ThermalConfigError {
    #[error("温度は 再開 < 警告 ≦ 一時停止 < 緊急停止 の順にしてください")]
    BadOrder,
}

impl ThermalConfig {
    pub fn validate(&self) -> Result<(), ThermalConfigError> {
        if self.resume_c < self.warn_c
            && self.warn_c <= self.pause_c
            && self.pause_c < self.emergency_c
        {
            Ok(())
        } else {
            Err(ThermalConfigError::BadOrder)
        }
    }

    /// GPU の減速しきい値（NVML が返す値）から、それより低い既定値を作る。
    pub fn from_slowdown(slowdown_c: f32) -> Self {
        let pause = slowdown_c - 5.0;
        Self {
            warn_c: pause - 4.0,
            pause_c: pause,
            resume_c: pause - 12.0,
            cooldown_secs: 180,
            emergency_c: slowdown_c,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "snake_case")]
pub enum ThermalState {
    Normal,
    Warning,
    Paused { cool_since: Option<u64> },
    Emergency { cool_since: Option<u64> },
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ThermalAction {
    None,
    /// 警告の通知を出す
    Notify,
    /// 新しい生成の投入を止める（実行中の1枚は最後まで）
    PauseQueue,
    /// 実行中の生成も中断する
    Interrupt,
    /// 再開してよい
    Resume,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct ThermalGuard {
    cfg: ThermalConfig,
    state: ThermalState,
    /// 温度を読めないときの休憩中か（温度による判断とは別に止める）
    resting: bool,
}

/// 温度を読めない GPU のための休憩: `work_secs` 焼き続けたら `rest_secs` 休む。
/// 温度で守れないぶん、時間で区切って熱をためにくくする。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct RestSchedule {
    pub work_secs: u64,
    pub rest_secs: u64,
    /// 今の焼く時間（または休憩）が始まった時刻
    #[serde(skip)]
    since: u64,
    #[serde(skip)]
    resting: bool,
}

impl RestSchedule {
    pub fn new(work_secs: u64, rest_secs: u64) -> Self {
        Self {
            work_secs: work_secs.max(60),
            rest_secs,
            since: 0,
            resting: false,
        }
    }

    /// 経過時間（秒）を渡すと、今は休憩中かを返す。
    pub fn observe(&mut self, now: u64) -> bool {
        if self.rest_secs == 0 {
            return false;
        }
        let limit = if self.resting {
            self.rest_secs
        } else {
            self.work_secs
        };
        if now.saturating_sub(self.since) >= limit {
            self.resting = !self.resting;
            self.since = now;
        }
        self.resting
    }
}

impl ThermalGuard {
    pub fn new(cfg: ThermalConfig) -> Result<Self, ThermalConfigError> {
        cfg.validate()?;
        Ok(Self {
            cfg,
            state: ThermalState::Normal,
            resting: false,
        })
    }

    pub fn state(&self) -> ThermalState {
        self.state
    }

    /// 生成の投入を止めるべき状態か。
    pub fn is_blocked(&self) -> bool {
        self.resting
            || matches!(
                self.state,
                ThermalState::Paused { .. } | ThermalState::Emergency { .. }
            )
    }

    /// 温度を読めないときの休憩の状態を伝える。
    pub fn set_resting(&mut self, resting: bool) {
        self.resting = resting;
    }

    pub fn is_resting(&self) -> bool {
        self.resting
    }

    /// 止まっている理由（画面に出す）。
    pub fn blocked_message(&self) -> &'static str {
        if self.resting
            && !matches!(
                self.state,
                ThermalState::Paused { .. } | ThermalState::Emergency { .. }
            )
        {
            "GPU の温度を読めないため、決めた間隔で休憩しています"
        } else {
            "GPU が熱くなったため、冷めるのを待っています"
        }
    }

    /// 温度を1回観測する。`now_secs` は単調に増える秒数。
    pub fn observe(&mut self, temp_c: f32, now_secs: u64) -> ThermalAction {
        let c = &self.cfg;
        if temp_c >= c.emergency_c {
            let was_emergency = matches!(self.state, ThermalState::Emergency { .. });
            self.state = ThermalState::Emergency { cool_since: None };
            return if was_emergency {
                ThermalAction::None
            } else {
                ThermalAction::Interrupt
            };
        }
        match self.state {
            ThermalState::Paused { cool_since } | ThermalState::Emergency { cool_since } => {
                let emergency = matches!(self.state, ThermalState::Emergency { .. });
                let cool_since = if temp_c <= c.resume_c {
                    Some(cool_since.unwrap_or(now_secs))
                } else {
                    None
                };
                if let Some(since) = cool_since {
                    if now_secs.saturating_sub(since) >= c.cooldown_secs {
                        self.state = ThermalState::Normal;
                        return ThermalAction::Resume;
                    }
                }
                self.state = if emergency {
                    ThermalState::Emergency { cool_since }
                } else {
                    ThermalState::Paused { cool_since }
                };
                ThermalAction::None
            }
            ThermalState::Normal | ThermalState::Warning => {
                if temp_c >= c.pause_c {
                    self.state = ThermalState::Paused { cool_since: None };
                    ThermalAction::PauseQueue
                } else if temp_c >= c.warn_c {
                    let first = self.state == ThermalState::Normal;
                    self.state = ThermalState::Warning;
                    if first {
                        ThermalAction::Notify
                    } else {
                        ThermalAction::None
                    }
                } else {
                    self.state = ThermalState::Normal;
                    ThermalAction::None
                }
            }
        }
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn rests_on_a_schedule_when_temperature_is_unknown() {
        let mut r = super::RestSchedule::new(600, 120);
        assert!(!r.observe(0));
        assert!(!r.observe(599));
        assert!(r.observe(600), "10 分生成したら休む");
        assert!(r.observe(719));
        assert!(!r.observe(720), "2 分休んだら再開");
        assert!(!r.observe(1319));
        assert!(r.observe(1320));
        let mut off = super::RestSchedule::new(600, 0);
        assert!(!off.observe(10_000), "休憩 0 分なら止めない");

        let mut g = super::ThermalGuard::new(super::ThermalConfig::default()).unwrap();
        g.set_resting(true);
        assert!(g.is_blocked());
        assert!(g.blocked_message().contains("休憩"));
    }

    use super::*;

    fn guard() -> ThermalGuard {
        ThermalGuard::new(ThermalConfig::default()).unwrap()
    }

    #[test]
    fn warns_once_then_pauses() {
        let mut g = guard();
        assert_eq!(g.observe(70.0, 0), ThermalAction::None);
        assert_eq!(g.observe(83.0, 1), ThermalAction::Notify);
        assert_eq!(g.observe(84.0, 2), ThermalAction::None, "警告は1回だけ");
        assert_eq!(g.observe(88.0, 3), ThermalAction::PauseQueue);
        assert!(g.is_blocked());
    }

    #[test]
    fn resumes_only_after_cooldown_below_resume_temp() {
        let mut g = guard();
        g.observe(88.0, 0);
        assert_eq!(
            g.observe(80.0, 10),
            ThermalAction::None,
            "75°C より上では再開しない"
        );
        assert_eq!(g.observe(75.0, 20), ThermalAction::None);
        assert_eq!(
            g.observe(74.0, 100),
            ThermalAction::None,
            "冷却時間が足りない"
        );
        assert_eq!(g.observe(74.0, 200), ThermalAction::Resume);
        assert!(!g.is_blocked());
    }

    #[test]
    fn cooldown_resets_when_temperature_rises_again() {
        let mut g = guard();
        g.observe(88.0, 0);
        g.observe(74.0, 10);
        g.observe(78.0, 100); // 再び上がった
        assert_eq!(g.observe(74.0, 200), ThermalAction::None);
        assert_eq!(g.observe(74.0, 380), ThermalAction::Resume);
    }

    #[test]
    fn emergency_interrupts_once() {
        let mut g = guard();
        assert_eq!(g.observe(93.0, 0), ThermalAction::Interrupt);
        assert_eq!(g.observe(94.0, 1), ThermalAction::None);
        assert_eq!(
            g.observe(88.0, 2),
            ThermalAction::None,
            "緊急停止中は下がっても再開しない"
        );
        assert!(g.is_blocked());
        g.observe(70.0, 10);
        assert_eq!(g.observe(70.0, 190), ThermalAction::Resume);
    }

    #[test]
    fn validates_threshold_order() {
        let bad = ThermalConfig {
            resume_c: 90.0,
            ..Default::default()
        };
        assert_eq!(
            ThermalGuard::new(bad).unwrap_err(),
            ThermalConfigError::BadOrder
        );
        assert!(ThermalConfig::from_slowdown(92.0).validate().is_ok());
    }
}
