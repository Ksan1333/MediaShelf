//! GPU のメモリが足りるまで焼き始めない判断。
//!
//! 同じ GPU をほかのアプリ（Basho のローカル AI など）と分け合うため、
//! 「ComfyUI が使える量」が設定の量に届かない間は焼かずに待つ。
//! ComfyUI が使える量 = GPU の空き + ComfyUI がすでに確保している量（読み込み済みのモデルを含む）。
//! ComfyUI 自身が持っているメモリで待ち続けないよう、確保済みの分は使える側に数える。

use crate::comfy::SystemStats;

const GIB: f64 = 1024.0 * 1024.0 * 1024.0;

/// ComfyUI が使える量（バイト）。GPU の情報がなければ None（確かめられないので待たない）
pub fn usable_bytes(stats: &SystemStats) -> Option<u64> {
    stats
        .devices
        .iter()
        .filter(|d| d.vram_total > 0)
        .map(|d| d.vram_free.saturating_add(d.torch_vram_total).min(d.vram_total))
        .max()
}

/// 焼き始めてよいか。足りなければ、画面に出す理由を返す。need_gb が 0 以下なら確かめない
pub fn wait_reason(usable: Option<u64>, need_gb: f32) -> Option<String> {
    if need_gb <= 0.0 {
        return None;
    }
    let usable = usable?;
    let need = (f64::from(need_gb) * GIB) as u64;
    if usable >= need {
        return None;
    }
    Some(format!(
        "GPU のメモリが足りないため待っています（いま使えるのは {:.1}GB・{:.1}GB 必要）。ほかのアプリ（ローカル AI など）が GPU を空けると再開します",
        usable as f64 / GIB,
        f64::from(need_gb)
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::comfy::GpuInfo;

    fn stats(free_gb: f64, torch_gb: f64) -> SystemStats {
        SystemStats {
            comfyui_version: None,
            devices: vec![GpuInfo {
                name: "cuda:0".into(),
                vram_total: (12.0 * GIB) as u64,
                vram_free: (free_gb * GIB) as u64,
                torch_vram_total: (torch_gb * GIB) as u64,
            }],
        }
    }

    #[test]
    fn comfyui_が持っている分は使える側に数える() {
        // 空き 2GB でも、ComfyUI がモデルで 7GB 持っていれば 9GB 使える
        assert!(wait_reason(usable_bytes(&stats(2.0, 7.0)), 6.0).is_none());
        // ほかのアプリが 8GB 使っていて、ComfyUI は何も持っていない → 4GB しかない
        let r = wait_reason(usable_bytes(&stats(4.0, 0.0)), 6.0).unwrap();
        assert!(r.contains("4.0GB") && r.contains("6.0GB 必要"), "{r}");
    }

    #[test]
    fn 確かめられない_または_0_なら待たない() {
        assert!(wait_reason(None, 6.0).is_none());
        assert!(wait_reason(usable_bytes(&stats(1.0, 0.0)), 0.0).is_none());
        let empty = SystemStats { comfyui_version: None, devices: vec![] };
        assert!(usable_bytes(&empty).is_none());
    }
}
