//! NVIDIA GPU の温度と負荷の取得（NVML）。
//! NVIDIA 以外の環境やドライバーがない環境では、何も返さないだけで動き続ける。

use nvml_wrapper::{
    Nvml,
    enum_wrappers::device::{TemperatureSensor, TemperatureThreshold},
};
use serde::Serialize;

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct GpuReading {
    pub name: String,
    pub temp_c: f32,
    pub utilization: u32,
    pub vram_used: u64,
    pub vram_total: u64,
    pub power_w: Option<f32>,
    /// GPU 自身が減速を始める温度（取れない機種もある）
    pub slowdown_c: Option<f32>,
}

pub struct GpuMonitor {
    nvml: Option<Nvml>,
}

impl GpuMonitor {
    pub fn new() -> Self {
        Self {
            nvml: Nvml::init().ok(),
        }
    }

    pub fn available(&self) -> bool {
        self.nvml.is_some()
    }

    /// 1枚目の GPU の現在値。取れなければ None。
    pub fn read(&self) -> Option<GpuReading> {
        let dev = self.nvml.as_ref()?.device_by_index(0).ok()?;
        let mem = dev.memory_info().ok()?;
        Some(GpuReading {
            name: dev.name().unwrap_or_default(),
            temp_c: dev.temperature(TemperatureSensor::Gpu).ok()? as f32,
            utilization: dev.utilization_rates().map(|u| u.gpu).unwrap_or(0),
            vram_used: mem.used,
            vram_total: mem.total,
            power_w: dev.power_usage().ok().map(|mw| mw as f32 / 1000.0),
            slowdown_c: dev
                .temperature_threshold(TemperatureThreshold::Slowdown)
                .ok()
                .map(|t| t as f32),
        })
    }
}
