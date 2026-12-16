//! GPU のメモリが足りるまで焼き始めない判断。
//!
//! 同じ GPU をほかのアプリ（Basho のローカル AI など）と分け合うため、
//! 「ComfyUI が使える量」が設定の量に届かない間は焼かずに待つ。
//! ComfyUI 自身が持っているメモリで待ち続けないよう、ComfyUI が持っている分は使える側に数える。
//!
//! - ComfyUI のプロセスがいま持っている VRAM（Windows の「GPU Process Memory」の値）が分かれば、
//!   ComfyUI が使える量 = GPU の空き（CUDA）+ その量。
//!   DynamicVRAM（comfy-aimdo）では、読み込んだモデルが PyTorch の外にあって `torch_vram_total` に入らない。
//!   ComfyUI はほかのプロセスが VRAM を欲しがると自分で手放すので、使える側に数えてよい
//! - 分からなければ（別の PC の ComfyUI など）、GPU の空き + PyTorch がすでに確保している量

use crate::comfy::SystemStats;

const GIB: f64 = 1024.0 * 1024.0 * 1024.0;

/// ComfyUI が使える量（バイト）。GPU の情報がなければ None（確かめられないので待たない）。
///
/// `comfy_own` は、ComfyUI のプロセスがいま持っている VRAM（主な GPU = 一覧の先頭での量）。
pub fn usable_bytes(stats: &SystemStats, comfy_own: Option<u64>) -> Option<u64> {
    stats
        .devices
        .iter()
        .enumerate()
        .filter(|(_, d)| d.vram_total > 0)
        .map(|(i, d)| {
            let usable = match comfy_own {
                // vram_free は「CUDA の空き + PyTorch が確保して使っていない分」。後ろは ComfyUI の持ち分に入っている
                Some(own) if i == 0 => d.vram_free.saturating_sub(d.torch_vram_free).saturating_add(own),
                _ => d.vram_free.saturating_add(d.torch_vram_total),
            };
            usable.min(d.vram_total)
        })
        .max()
}

/// 焼き始めてよいか。足りなければ、画面に出す理由を返す。need_gb が 0 以下なら確かめない。
///
/// `heavy` は、同じ GPU で VRAM を多く使っているほかのプロセス（名前と量。多い順）。
pub fn wait_reason(usable: Option<u64>, need_gb: f32, heavy: &[(String, u64)]) -> Option<String> {
    if need_gb <= 0.0 {
        return None;
    }
    let usable = usable?;
    let need = (f64::from(need_gb) * GIB) as u64;
    if usable >= need {
        return None;
    }
    let resume = if heavy.is_empty() {
        "ほかのアプリ（ローカル AI など）が GPU を空けると再開します".to_string()
    } else {
        let list: Vec<String> = heavy
            .iter()
            .map(|(name, bytes)| format!("{name} {:.1}GB", *bytes as f64 / GIB))
            .collect();
        format!("ほかのアプリが GPU を空けると再開します（多く使っているもの: {}）", list.join("、"))
    };
    Some(format!(
        "GPU のメモリが足りないため待っています（いま使えるのは {:.1}GB・{:.1}GB 必要）。{resume}",
        usable as f64 / GIB,
        f64::from(need_gb)
    ))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::comfy::GpuInfo;

    fn gb(v: f64) -> u64 {
        (v * GIB) as u64
    }

    fn stats(free_gb: f64, torch_gb: f64, torch_free_gb: f64) -> SystemStats {
        SystemStats {
            comfyui_version: None,
            devices: vec![GpuInfo {
                name: "cuda:0".into(),
                vram_total: gb(12.0),
                vram_free: gb(free_gb),
                torch_vram_total: gb(torch_gb),
                torch_vram_free: gb(torch_free_gb),
            }],
        }
    }

    #[test]
    fn comfyui_が持っている分は使える側に数える() {
        // 空き 2GB でも、ComfyUI がモデルで 7GB 持っていれば 9GB 使える
        assert!(wait_reason(usable_bytes(&stats(2.0, 7.0, 0.0), None), 6.0, &[]).is_none());
        // ほかのアプリが 8GB 使っていて、ComfyUI は何も持っていない → 4GB しかない
        let r = wait_reason(usable_bytes(&stats(4.0, 0.0, 0.0), None), 6.0, &[]).unwrap();
        assert!(r.contains("4.0GB") && r.contains("6.0GB 必要"), "{r}");
    }

    #[test]
    fn dynamic_vram_のモデルもプロセスの持ち分で数える() {
        // 焼いたあと: DynamicVRAM のモデルは PyTorch の外なので、PyTorch の確保は 1GB だけ。
        // 空き（CUDA 2.5GB + PyTorch の未使用 0.5GB）は 3GB。前の数え方では 4GB しかなく、待ち続けていた
        let after_bake = stats(3.0, 1.0, 0.5);
        assert!(wait_reason(usable_bytes(&after_bake, None), 6.0, &[]).is_some());
        // ComfyUI のプロセスが 8GB 持っていると分かれば、2.5 + 8 = 10.5GB 使える
        assert_eq!(usable_bytes(&after_bake, Some(gb(8.0))), Some(gb(2.5) + gb(8.0)));
        assert!(wait_reason(usable_bytes(&after_bake, Some(gb(8.0))), 6.0, &[]).is_none());
        // 全体より多くはならない
        assert_eq!(usable_bytes(&after_bake, Some(gb(20.0))), Some(gb(12.0)));
    }

    #[test]
    fn ほかのアプリが使っているときは名前を出す() {
        // ComfyUI は 1GB だけ。ほかのアプリが使っていて、空きは 2GB
        let s = stats(2.0, 1.0, 0.0);
        let heavy = [("ollama.exe".to_string(), gb(7.5)), ("game.exe".to_string(), gb(1.0))];
        let r = wait_reason(usable_bytes(&s, Some(gb(1.0))), 6.0, &heavy).unwrap();
        assert!(r.contains("3.0GB") && r.contains("ollama.exe 7.5GB、game.exe 1.0GB"), "{r}");
    }

    #[test]
    fn 確かめられない_または_0_なら待たない() {
        assert!(wait_reason(None, 6.0, &[]).is_none());
        assert!(wait_reason(usable_bytes(&stats(1.0, 0.0, 0.0), None), 0.0, &[]).is_none());
        let empty = SystemStats { comfyui_version: None, devices: vec![] };
        assert!(usable_bytes(&empty, Some(gb(4.0))).is_none());
    }
}
