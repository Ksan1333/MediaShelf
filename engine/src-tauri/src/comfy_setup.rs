//! ComfyUI のポータブル版を、公式の配布元（Comfy-Org/ComfyUI。旧 comfyanonymous/ComfyUI の GitHub Releases）から取って入れる。
//! - 取るのは NVIDIA 用のポータブル版（ComfyUI_windows_portable_nvidia.7z）。NVIDIA の GPU がない PC では、同じものを CPU で動かす（起動の引数に --cpu）
//! - 7z の展開には、7-Zip 公式（ip7z/7zip の GitHub Releases）の 7zr.exe を使う。どちらも SHA-256 を確かめてから使う
//! - 入れる場所は <KSANHUB_HOME か %USERPROFILE%\.ksanhub>\Kiln\ComfyUI（中身はポータブル版のフォルダ）。できあがるまで本来の場所には置かない
//! - その場所にすでに何かあれば、取らずに止める（モデルが入っていることがあるので、退けたり上書きしたりしない）

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

use serde::Serialize;
use tauri::{AppHandle, Emitter, Manager};

use crate::tool_install::{self as tools, Asset, Latest, Progress};

const COMFY_API: &str = "https://api.github.com/repos/Comfy-Org/ComfyUI/releases/latest";
const COMFY_PREFIX: &str = "https://github.com/Comfy-Org/ComfyUI/releases/download/";
const COMFY_ASSET: &str = "ComfyUI_windows_portable_nvidia.7z";
const SEVEN_API: &str = "https://api.github.com/repos/ip7z/7zip/releases/latest";
const SEVEN_PREFIX: &str = "https://github.com/ip7z/7zip/releases/download/";
const FOLDER: &str = "ComfyUI";

static BUSY: AtomicBool = AtomicBool::new(false);
static CANCEL: AtomicBool = AtomicBool::new(false);

/// Kiln のデータの場所（KsanHub の決まり）
fn install_root(app: &AppHandle) -> Result<PathBuf, String> {
    Ok(crate::ksan_home(&app.path().home_dir().map_err(|e| e.to_string())?).join("Kiln"))
}

fn already_there(dest: &Path) -> String {
    format!("{} にすでにフォルダがあります。中を確かめて、ComfyUI ならインストール先にその場所を入れてください（Kiln は消したり上書きしたりしません）", dest.display())
}

/// NVIDIA の GPU が使えるか（ドライバーの NVML が読めるか）
pub fn has_nvidia() -> bool {
    nvml_wrapper::Nvml::init().is_ok_and(|n| n.device_count().is_ok_and(|c| c > 0))
}

fn comfy_release(agent: &ureq::Agent) -> Result<(String, Asset), String> {
    let v = tools::fetch_release(agent, COMFY_API, "ComfyUI")?;
    tools::pick_asset(&v, COMFY_PREFIX, "ComfyUI", &|n| n == COMFY_ASSET)
}

fn seven_release(agent: &ureq::Agent) -> Result<(String, Asset), String> {
    let v = tools::fetch_release(agent, SEVEN_API, "7-Zip")?;
    tools::pick_asset(&v, SEVEN_PREFIX, "7-Zip", &|n| n == "7zr.exe")
}

/// 展開したフォルダの中に、ポータブル版の形（python_embeded と ComfyUI/main.py）があるか。あればそのフォルダ
pub fn portable_root(dir: &Path) -> Option<PathBuf> {
    let ok = |d: &Path| d.join("python_embeded").join("python.exe").is_file() && d.join("ComfyUI").join("main.py").is_file();
    if ok(dir) {
        return Some(dir.to_path_buf());
    }
    fs::read_dir(dir).ok()?.flatten().map(|e| e.path()).find(|p| p.is_dir() && ok(p))
}

/// 展開したものを本来の場所に移す。本来の場所にすでに何かあれば触らずに止める
pub fn place(extracted: &Path, dest: &Path) -> Result<(), String> {
    let root = portable_root(extracted).ok_or("ComfyUI の中身が想定と違いました。入れるのをやめました")?;
    if dest.exists() {
        return Err(already_there(dest));
    }
    fs::rename(&root, dest).map_err(tools::disk_error)?;
    let _ = fs::remove_dir_all(extracted);
    Ok(())
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ComfyStatus {
    /// Kiln が入れた ComfyUI の場所（入っていなければ None）
    pub installed: Option<String>,
    pub installing: bool,
    pub nvidia: bool,
}

#[tauri::command]
pub async fn comfy_setup_status(app: AppHandle) -> Result<ComfyStatus, String> {
    let root = install_root(&app)?;
    tauri::async_runtime::spawn_blocking(move || {
        let dest = root.join(FOLDER);
        Ok(ComfyStatus {
            installed: portable_root(&dest).filter(|p| p == &dest).map(|p| p.to_string_lossy().into_owned()),
            installing: BUSY.load(Ordering::Relaxed),
            nvidia: has_nvidia(),
        })
    })
    .await
    .map_err(|e| e.to_string())?
}

/// 入れる前に見せる版と大きさ（7zr.exe の分も足す）
#[tauri::command]
pub async fn comfy_setup_latest() -> Result<Latest, String> {
    tauri::async_runtime::spawn_blocking(|| {
        let agent = tools::web_agent();
        let (version, comfy) = comfy_release(&agent)?;
        let (_, seven) = seven_release(&agent)?;
        Ok(Latest { version, bytes: comfy.bytes + seven.bytes })
    })
    .await
    .map_err(|e| e.to_string())?
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ComfyInstalled {
    /// 設定の「インストール先」に入れる場所
    pub dir: String,
    /// CPU で動かす（起動の引数に --cpu を足す）
    pub cpu: bool,
    pub version: String,
}

/// ComfyUI を取って入れる。進み具合は comfy-setup で知らせる
#[tauri::command]
pub async fn comfy_setup_install(app: AppHandle) -> Result<ComfyInstalled, String> {
    let busy = tools::claim(&BUSY, &CANCEL)?;
    let root = install_root(&app)?;
    tauri::async_runtime::spawn_blocking(move || {
        let _busy = busy;
        let agent = tools::web_agent();
        let (version, comfy) = comfy_release(&agent)?;
        let (_, seven) = seven_release(&agent)?;
        let dest = root.join(FOLDER);
        // 2GB を取る前に確かめる
        if dest.exists() {
            return Err(already_there(&dest));
        }
        let work = tools::work_dir("comfyui");
        let mut emit = |stage, done, total| {
            let _ = app.emit("comfy-setup", Progress { stage, done, total });
        };
        let seven_exe = tools::fetch_verified(&agent, &seven, &work, &CANCEL, &mut emit)?;
        let archive = tools::fetch_verified(&agent, &comfy, &work, &CANCEL, &mut emit)?;
        emit("extract", 0, 0);
        fs::create_dir_all(&root).map_err(tools::disk_error)?;
        let temp = root.join(format!("{FOLDER}.tmp"));
        let _ = fs::remove_dir_all(&temp);
        let out_arg = format!("-o{}", temp.display());
        let status = tools::run_hidden(&seven_exe, &["x", &archive.to_string_lossy(), &out_arg, "-y", "-bso0", "-bsp0"], Some(&work))
            .map_err(|e| format!("展開のための 7zr.exe を起動できませんでした: {e}"))?;
        if !status.success() {
            let _ = fs::remove_dir_all(&temp);
            return Err(format!("ComfyUI を展開できませんでした（7zr の終了コード {}）。空き容量（約 6GB 必要）を確かめてください", status.code().unwrap_or(-1)));
        }
        place(&temp, &dest)?;
        let _ = fs::remove_dir_all(&work);
        Ok(ComfyInstalled { dir: dest.to_string_lossy().into_owned(), cpu: !has_nvidia(), version })
    })
    .await
    .map_err(|e| e.to_string())?
}

#[tauri::command]
pub fn comfy_setup_cancel() {
    CANCEL.store(true, Ordering::SeqCst);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_portable(dir: &Path) {
        fs::create_dir_all(dir.join("python_embeded")).unwrap();
        fs::create_dir_all(dir.join("ComfyUI")).unwrap();
        fs::write(dir.join("python_embeded").join("python.exe"), b"x").unwrap();
        fs::write(dir.join("ComfyUI").join("main.py"), b"x").unwrap();
    }

    #[test]
    fn 展開したフォルダの中のポータブル版を見つけて置く() {
        let d = tempfile::tempdir().unwrap();
        let temp = d.path().join("tmp");
        assert!(portable_root(&temp).is_none());
        make_portable(&temp.join(FOLDER));
        let dest = d.path().join(FOLDER);
        place(&temp, &dest).unwrap();
        assert_eq!(portable_root(&dest), Some(dest.clone()));
        assert!(!temp.exists());
    }

    #[test]
    fn すでにあれば触らずに止める() {
        let d = tempfile::tempdir().unwrap();
        let dest = d.path().join(FOLDER);
        make_portable(&dest);
        fs::write(dest.join("ComfyUI").join("my-model.safetensors"), b"m").unwrap();
        let temp = d.path().join("tmp");
        make_portable(&temp);
        assert!(place(&temp, &dest).is_err());
        assert_eq!(fs::read(dest.join("ComfyUI").join("my-model.safetensors")).unwrap(), b"m");
        assert!(temp.exists());
    }

    #[test]
    fn 中身が違えば置かない() {
        let d = tempfile::tempdir().unwrap();
        let temp = d.path().join("tmp");
        fs::create_dir_all(temp.join("something")).unwrap();
        assert!(place(&temp, &d.path().join(FOLDER)).is_err());
        assert!(!d.path().join(FOLDER).exists());
    }

    /// 本物の配布元を読む（通信するので普段は動かさない）
    #[test]
    #[ignore]
    fn 本物の配布元からcomfyuiと7zrを選べる() {
        let agent = tools::web_agent();
        let (v, a) = comfy_release(&agent).unwrap();
        let (sv, s) = seven_release(&agent).unwrap();
        println!("ComfyUI {v} {} {} / 7-Zip {sv} {} {}", a.name, a.bytes, s.name, s.bytes);
    }
}
