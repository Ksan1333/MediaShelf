//! クリップボードの文字を読む（右クリックの「貼り付け」で使う）。
//! WebView の navigator.clipboard.readText() は許可を求めることがあり、execCommand("paste") は効かないため、
//! Windows のクリップボードを直接読む。

/// クリップボードの文字（なければ空）。
#[cfg(windows)]
pub fn read_text() -> Result<String, String> {
    use windows::Win32::Foundation::{HANDLE, HGLOBAL};
    use windows::Win32::System::DataExchange::{CloseClipboard, GetClipboardData, IsClipboardFormatAvailable, OpenClipboard};
    use windows::Win32::System::Memory::{GlobalLock, GlobalUnlock};
    const CF_UNICODETEXT: u32 = 13;

    // ほかのアプリが開いていると失敗するので、少し待って何度か試す
    let mut opened = false;
    for _ in 0..10 {
        if unsafe { OpenClipboard(None) }.is_ok() {
            opened = true;
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    if !opened {
        return Err("クリップボードを開けません（ほかのアプリが使っています）".into());
    }
    let result = (|| {
        if unsafe { IsClipboardFormatAvailable(CF_UNICODETEXT) }.is_err() {
            return Ok(String::new());
        }
        let handle: HANDLE = unsafe { GetClipboardData(CF_UNICODETEXT) }.map_err(|e| e.to_string())?;
        let global = HGLOBAL(handle.0);
        let ptr = unsafe { GlobalLock(global) } as *const u16;
        if ptr.is_null() {
            return Ok(String::new());
        }
        let mut len = 0usize;
        // 終わりの 0 まで（念のため 16M 文字で打ち切る）
        while len < 16 * 1024 * 1024 && unsafe { *ptr.add(len) } != 0 {
            len += 1;
        }
        let text = String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(ptr, len) });
        let _ = unsafe { GlobalUnlock(global) };
        Ok(text)
    })();
    let _ = unsafe { CloseClipboard() };
    result
}

#[cfg(not(windows))]
pub fn read_text() -> Result<String, String> {
    Err("この OS では読めません".into())
}
