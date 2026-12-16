//! 同じデータを使うエンジンを 1 つだけにする（起動のときの片付けと予約の見張りが、二重に動かないように）。

use std::path::Path;

use sha2::{Digest, Sha256};

/// 権利を取る。取れたら、このプロセスが終わるまで持ち続ける。
pub fn take(data_dir: &Path) -> Result<(), String> {
    let key = std::fs::canonicalize(data_dir).unwrap_or_else(|_| data_dir.to_path_buf()).to_string_lossy().to_lowercase();
    let hash: String = Sha256::digest(key.as_bytes()).iter().take(12).map(|b| format!("{b:02x}")).collect();
    lock(&format!("Local\\MediaShelf.Engine.{hash}"))
}

#[cfg(windows)]
fn lock(name: &str) -> Result<(), String> {
    use windows::{
        Win32::{
            Foundation::{CloseHandle, ERROR_ALREADY_EXISTS, GetLastError},
            System::Threading::CreateMutexW,
        },
        core::HSTRING,
    };
    // SAFETY: 名前は 0 で終わる UTF-16。返ったハンドルは、終わるまで持つためにわざと閉じない
    unsafe {
        let h = CreateMutexW(None, false, &HSTRING::from(name)).map_err(|e| e.to_string())?;
        if GetLastError() == ERROR_ALREADY_EXISTS {
            let _ = CloseHandle(h);
            return Err("生成エンジンは、もう動いています".into());
        }
    }
    Ok(())
}

#[cfg(not(windows))]
fn lock(_: &str) -> Result<(), String> {
    Ok(())
}

#[cfg(all(test, windows))]
mod tests {
    #[test]
    fn second_one_is_refused() {
        let d = tempfile::tempdir().unwrap();
        super::take(d.path()).unwrap();
        assert!(super::take(d.path()).is_err());
        assert!(super::take(tempfile::tempdir().unwrap().path()).is_ok(), "別のデータなら動かせる");
    }
}
