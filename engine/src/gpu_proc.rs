//! GPU のメモリを、プロセスごとに見る（Windows のパフォーマンス カウンター「GPU Process Memory」。タスク マネージャーと同じ値）。
//!
//! - NVML は、ふつうの Windows（WDDM）ではプロセスごとの量を返さない（nvidia-smi でも N/A）ので、こちらを使う
//! - 焼き始める前の GPU のメモリの判断で、ComfyUI 自身が持っている分を見分けるのに使う（`runner::vram_wait`）
//! - Windows 以外では何も返さない（前の数え方に戻る）

use std::collections::HashMap;

/// 1 つのプロセスが 1 つの GPU で使っている専用 GPU メモリ。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProcVram {
    pub pid: u32,
    /// GPU（アダプター）の LUID。カウンターのインスタンス名のまま（例: 0x00000000_0x0000DE0D）
    pub luid: String,
    pub bytes: u64,
}

/// インスタンス名（pid_11672_luid_0x00000000_0x0000DE0D_phys_0）から、プロセスと GPU を読む。
fn parse_instance(name: &str) -> Option<(u32, String)> {
    let rest = name.strip_prefix("pid_")?;
    let (pid, rest) = rest.split_once("_luid_")?;
    let luid = rest.split("_phys_").next()?;
    Some((pid.parse().ok()?, luid.to_string()))
}

/// 同じプロセス・同じ GPU の値（phys ごと）を足す。
fn group(samples: impl IntoIterator<Item = (String, u64)>) -> Vec<ProcVram> {
    let mut map: HashMap<(u32, String), u64> = HashMap::new();
    for (name, bytes) in samples {
        if let Some((pid, luid)) = parse_instance(&name) {
            *map.entry((pid, luid)).or_default() += bytes;
        }
    }
    map.into_iter()
        .map(|((pid, luid), bytes)| ProcVram { pid, luid, bytes })
        .collect()
}

/// ComfyUI のプロセスの持ち分と、同じ GPU を使っているほかのプロセス。
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ComfyShare {
    /// ComfyUI のプロセスがいま持っている VRAM（いちばん多く使っている GPU での量）
    pub own: u64,
    /// 同じ GPU を使っているほかのプロセス（pid と量。多い順）
    pub others: Vec<(u32, u64)>,
}

/// プロセスごとの量から、ComfyUI（`comfy_pid`）の持ち分を取り出す。ComfyUI が GPU を使っていなければ None。
pub fn share_of(procs: &[ProcVram], comfy_pid: u32) -> Option<ComfyShare> {
    let mine = procs
        .iter()
        .filter(|p| p.pid == comfy_pid)
        .max_by_key(|p| p.bytes)?;
    let mut others: Vec<(u32, u64)> = procs
        .iter()
        .filter(|p| p.pid != comfy_pid && p.luid == mine.luid && p.bytes > 0)
        .map(|p| (p.pid, p.bytes))
        .collect();
    others.sort_by(|a, b| b.1.cmp(&a.1));
    Some(ComfyShare {
        own: mine.bytes,
        others,
    })
}

/// 待つ理由に名前を出さない Windows 自身のプロセス。dwm.exe（画面の合成）は、実際には VRAM に載っていない量まで
/// 数えられることがある（この PC では 6.7GB と出て、ドライバーが見た全体の使用は 0.7GB だった）
pub fn is_system_process(name: &str) -> bool {
    ["dwm.exe", "csrss.exe", "system", "registry", "secure system"]
        .iter()
        .any(|s| name.eq_ignore_ascii_case(s))
}

/// すべてのプロセスの専用 GPU メモリ。読めなければ空。
pub fn per_process() -> Vec<ProcVram> {
    #[cfg(windows)]
    {
        group(win::dedicated_usage().unwrap_or_default())
    }
    #[cfg(not(windows))]
    {
        group(Vec::new())
    }
}

/// この PC でそのポートを待ち受けているプロセス（IPv4・IPv6）。
pub fn listener_pid(port: u16) -> Option<u32> {
    #[cfg(windows)]
    {
        win::listener_pid(port)
    }
    #[cfg(not(windows))]
    {
        let _ = port;
        None
    }
}

/// プロセスの実行ファイルの名前（ollama.exe など）。
pub fn process_name(pid: u32) -> Option<String> {
    #[cfg(windows)]
    {
        win::process_name(pid)
    }
    #[cfg(not(windows))]
    {
        let _ = pid;
        None
    }
}

#[cfg(windows)]
mod win {
    use windows::Win32::Foundation::CloseHandle;
    use windows::Win32::NetworkManagement::IpHelper::{
        GetExtendedTcpTable, MIB_TCP6TABLE_OWNER_PID, MIB_TCPTABLE_OWNER_PID, TCP_TABLE_OWNER_PID_LISTENER,
    };
    use windows::Win32::System::Performance::{
        PDH_CSTATUS_NEW_DATA, PDH_CSTATUS_VALID_DATA, PDH_FMT_COUNTERVALUE_ITEM_W, PDH_FMT_LARGE, PDH_HCOUNTER,
        PDH_HQUERY, PDH_MORE_DATA, PdhAddEnglishCounterW, PdhCloseQuery, PdhCollectQueryData,
        PdhGetFormattedCounterArrayW, PdhOpenQueryW,
    };
    use windows::Win32::System::Threading::{
        OpenProcess, PROCESS_NAME_WIN32, PROCESS_QUERY_LIMITED_INFORMATION, QueryFullProcessImageNameW,
    };
    use windows::core::{PCWSTR, PWSTR, w};

    const ERROR_SUCCESS: u32 = 0;
    const ERROR_INSUFFICIENT_BUFFER: u32 = 122;
    /// AF_INET・AF_INET6（WinSock の値）
    const AF_INET: u32 = 2;
    const AF_INET6: u32 = 23;

    /// すべてのプロセスの「GPU Process Memory\Dedicated Usage」（インスタンス名と値）。
    pub fn dedicated_usage() -> Option<Vec<(String, u64)>> {
        let mut query = PDH_HQUERY::default();
        if unsafe { PdhOpenQueryW(PCWSTR::null(), 0, &mut query) } != ERROR_SUCCESS {
            return None;
        }
        let out = collect(query);
        unsafe { PdhCloseQuery(query) };
        out
    }

    fn collect(query: PDH_HQUERY) -> Option<Vec<(String, u64)>> {
        let mut counter = PDH_HCOUNTER::default();
        // 英語の名前で指定する（日本語の Windows でも通る）
        let path = w!("\\GPU Process Memory(*)\\Dedicated Usage");
        if unsafe { PdhAddEnglishCounterW(query, path, 0, &mut counter) } != ERROR_SUCCESS {
            return None;
        }
        // そのときの値を読むカウンターなので、1 回集めれば読める
        if unsafe { PdhCollectQueryData(query) } != ERROR_SUCCESS {
            return None;
        }
        let mut size = 0u32;
        let mut count = 0u32;
        let first = unsafe { PdhGetFormattedCounterArrayW(counter, PDH_FMT_LARGE, &mut size, &mut count, None) };
        if first == ERROR_SUCCESS && count == 0 {
            return Some(Vec::new());
        }
        if first != PDH_MORE_DATA || size == 0 {
            return None;
        }
        // 項目（i64 を含む）と名前の文字列が続けて入る。8 バイトにそろえた領域で受ける
        let mut buf = vec![0u64; (size as usize).div_ceil(8)];
        let items = buf.as_mut_ptr().cast::<PDH_FMT_COUNTERVALUE_ITEM_W>();
        if unsafe { PdhGetFormattedCounterArrayW(counter, PDH_FMT_LARGE, &mut size, &mut count, Some(items)) }
            != ERROR_SUCCESS
        {
            return None;
        }
        let items = unsafe { std::slice::from_raw_parts(items, count as usize) };
        Some(
            items
                .iter()
                .filter_map(|it| {
                    // 終わったばかりのプロセスなど、値が読めないものは飛ばす
                    let status = it.FmtValue.CStatus;
                    if status != PDH_CSTATUS_VALID_DATA && status != PDH_CSTATUS_NEW_DATA {
                        return None;
                    }
                    let name = unsafe { it.szName.to_string() }.ok()?;
                    let value = unsafe { it.FmtValue.Anonymous.largeValue };
                    Some((name, value.max(0) as u64))
                })
                .collect(),
        )
    }

    /// TCP の待ち受けの一覧を、8 バイトにそろえた領域に読む（GetExtendedTcpTable）。
    fn tcp_table(af: u32) -> Option<Vec<u64>> {
        let mut size = 0u32;
        for _ in 0..4 {
            let mut buf = vec![0u64; (size as usize).div_ceil(8).max(1)];
            size = (buf.len() * 8) as u32;
            let r = unsafe {
                GetExtendedTcpTable(Some(buf.as_mut_ptr().cast()), &mut size, false, af, TCP_TABLE_OWNER_PID_LISTENER, 0)
            };
            match r {
                ERROR_SUCCESS => return Some(buf),
                // 足りなければ、言われた大きさで読み直す（その間に増えることもある）
                ERROR_INSUFFICIENT_BUFFER => continue,
                _ => return None,
            }
        }
        None
    }

    /// 表のポートは、下位 16 ビットにネットワークの並び（ビッグエンディアン）で入っている。
    fn port_of(raw: u32) -> u16 {
        u16::from_be((raw & 0xFFFF) as u16)
    }

    pub fn listener_pid(port: u16) -> Option<u32> {
        if let Some(buf) = tcp_table(AF_INET) {
            let table = buf.as_ptr().cast::<MIB_TCPTABLE_OWNER_PID>();
            let n = unsafe { (*table).dwNumEntries } as usize;
            let rows = unsafe { std::ptr::addr_of!((*table).table).cast::<windows::Win32::NetworkManagement::IpHelper::MIB_TCPROW_OWNER_PID>() };
            for i in 0..n {
                let row = unsafe { *rows.add(i) };
                if port_of(row.dwLocalPort) == port {
                    return Some(row.dwOwningPid);
                }
            }
        }
        if let Some(buf) = tcp_table(AF_INET6) {
            let table = buf.as_ptr().cast::<MIB_TCP6TABLE_OWNER_PID>();
            let n = unsafe { (*table).dwNumEntries } as usize;
            let rows = unsafe { std::ptr::addr_of!((*table).table).cast::<windows::Win32::NetworkManagement::IpHelper::MIB_TCP6ROW_OWNER_PID>() };
            for i in 0..n {
                let row = unsafe { *rows.add(i) };
                if port_of(row.dwLocalPort) == port {
                    return Some(row.dwOwningPid);
                }
            }
        }
        None
    }

    pub fn process_name(pid: u32) -> Option<String> {
        let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) }.ok()?;
        let mut buf = [0u16; 1024];
        let mut len = buf.len() as u32;
        let r = unsafe { QueryFullProcessImageNameW(handle, PROCESS_NAME_WIN32, PWSTR(buf.as_mut_ptr()), &mut len) };
        let _ = unsafe { CloseHandle(handle) };
        r.ok()?;
        let path = String::from_utf16_lossy(&buf[..len as usize]);
        path.rsplit(['\\', '/']).next().map(str::to_string)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_process_and_gpu_from_instance_names() {
        assert_eq!(
            parse_instance("pid_11672_luid_0x00000000_0x0000DE0D_phys_0"),
            Some((11672, "0x00000000_0x0000DE0D".to_string()))
        );
        assert_eq!(parse_instance("_Total"), None);
        assert_eq!(parse_instance("pid_x_luid_0x0_phys_0"), None);
    }

    #[test]
    fn takes_comfyui_share_on_its_gpu() {
        const GB: u64 = 1 << 30;
        let procs = group([
            // ComfyUI（pid 10）: NVIDIA に 7GB（phys が 2 つに分かれていても足す）、内蔵 GPU に少し
            ("pid_10_luid_0x00000000_0x0000DE0D_phys_0".to_string(), 6 * GB),
            ("pid_10_luid_0x00000000_0x0000DE0D_phys_1".to_string(), GB),
            ("pid_10_luid_0x00000000_0x0000F102_phys_0".to_string(), GB / 8),
            // ほかのアプリ: 同じ GPU の 2 つと、内蔵 GPU だけのもの
            ("pid_20_luid_0x00000000_0x0000DE0D_phys_0".to_string(), 5 * GB),
            ("pid_30_luid_0x00000000_0x0000DE0D_phys_0".to_string(), GB / 2),
            ("pid_40_luid_0x00000000_0x0000F102_phys_0".to_string(), 3 * GB),
            ("_Total".to_string(), 99 * GB),
        ]);
        let share = share_of(&procs, 10).unwrap();
        assert_eq!(share.own, 7 * GB);
        assert_eq!(share.others, [(20, 5 * GB), (30, GB / 2)]);
        // GPU を使っていなければ分からない
        assert_eq!(share_of(&procs, 99), None);
    }

    #[test]
    fn leaves_windows_own_processes_out_of_the_list() {
        assert!(is_system_process("dwm.exe"));
        assert!(is_system_process("DWM.EXE"));
        assert!(!is_system_process("ollama.exe"));
    }

    #[cfg(windows)]
    #[test]
    fn finds_the_process_listening_on_a_port() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let port = listener.local_addr().unwrap().port();
        assert_eq!(listener_pid(port), Some(std::process::id()));
        let name = process_name(std::process::id()).unwrap();
        assert!(name.to_ascii_lowercase().ends_with(".exe"), "{name}");
    }

    #[cfg(windows)]
    #[test]
    fn reads_the_gpu_counters_without_failing() {
        // GPU のない環境もあるので、読めること（落ちないこと）だけを確かめる
        for p in per_process() {
            assert!(p.pid > 0 && !p.luid.is_empty());
        }
    }

    /// 手で確かめる用: プロセスごとの専用 GPU メモリを多い順に出す
    /// （`cargo test -p kiln --lib prints_gpu_memory_by_process -- --ignored --nocapture`）
    #[test]
    #[ignore]
    fn prints_gpu_memory_by_process() {
        let mut procs = per_process();
        procs.sort_by(|a, b| b.bytes.cmp(&a.bytes));
        for p in procs.iter().take(15) {
            let name = process_name(p.pid).unwrap_or_else(|| format!("PID {}", p.pid));
            println!("{:>9.1} MB  {}  {} ({})", p.bytes as f64 / 1_048_576.0, p.luid, name, p.pid);
        }
    }
}
