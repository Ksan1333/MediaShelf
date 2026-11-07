//! アプリの設定。DB に JSON 1件として保存する。

use serde::{Deserialize, Serialize};

use crate::{gate::GateConfig, llm::LlmConfig, thermal::ThermalConfig};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize, Default)]
#[serde(rename_all = "snake_case")]
pub enum Theme {
    #[default]
    Dark,
    Light,
    System,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Settings {
    pub comfy_url: String,
    pub theme: Theme,
    pub llm: LlmConfig,
    /// None のときは GPU の減速温度から自動で決める
    pub thermal: Option<ThermalConfig>,
    pub gate: GateConfig,
    pub default_target: u32,
    /// 試行の上限 = 目標枚数 × この値
    pub attempts_factor: u32,
}

impl Default for Settings {
    fn default() -> Self {
        Self {
            comfy_url: "http://127.0.0.1:8188".into(),
            theme: Theme::Dark,
            llm: LlmConfig::default(),
            thermal: None,
            gate: GateConfig::default(),
            default_target: 4,
            attempts_factor: 5,
        }
    }
}

impl Settings {
    /// 保存前の確認。問題があれば利用者向けの文言を返す。
    pub fn validate(&self) -> Result<(), String> {
        for (name, url) in [("ComfyUI", &self.comfy_url), ("LLM", &self.llm.base_url)] {
            if !(url.starts_with("http://") || url.starts_with("https://")) {
                return Err(format!("{name} の接続先は http:// か https:// で始めてください"));
            }
        }
        if let Some(t) = &self.thermal {
            t.validate().map_err(|e| e.to_string())?;
        }
        let g = &self.gate;
        if !(0.0..=1.0).contains(&g.min_match_rate) || !(0.0..=1.0).contains(&g.max_broken_score) || !(0.0..=1.0).contains(&g.tag_confidence) {
            return Err("品質ゲートの基準値は 0〜1 の範囲で指定してください".into());
        }
        if self.default_target == 0 || self.attempts_factor == 0 {
            return Err("目標枚数と試行の倍率は 1 以上にしてください".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn defaults_are_valid_and_partial_json_fills_defaults() {
        assert!(Settings::default().validate().is_ok());
        let s: Settings = serde_json::from_str(r#"{"theme": "light", "llm": {"model": "qwen3:8b"}}"#).unwrap();
        assert_eq!(s.theme, Theme::Light);
        assert_eq!(s.llm.model, "qwen3:8b");
        assert_eq!(s.llm.base_url, "http://127.0.0.1:11434");
        assert_eq!(s.comfy_url, "http://127.0.0.1:8188");
    }

    #[test]
    fn rejects_bad_values() {
        let bad_url = Settings { comfy_url: "127.0.0.1:8188".into(), ..Default::default() };
        assert!(bad_url.validate().unwrap_err().contains("ComfyUI"));
        let bad_thermal = Settings {
            thermal: Some(ThermalConfig { resume_c: 95.0, ..Default::default() }),
            ..Default::default()
        };
        assert!(bad_thermal.validate().is_err());
        let bad_gate = Settings { gate: GateConfig { min_match_rate: 1.5, ..Default::default() }, ..Default::default() };
        assert!(bad_gate.validate().is_err());
    }
}
