//! ComfyUI のポータブル版を、公式の配布元（Comfy-Org/ComfyUI。旧 comfyanonymous/ComfyUI の GitHub Releases）から取って入れる。
//! - 取るのは NVIDIA 用のポータブル版（ComfyUI_windows_portable_nvidia.7z）。NVIDIA の GPU がない PC では、同じものを CPU で動かす（起動の引数に --cpu）
//! - 7z の展開には、7-Zip 公式（ip7z/7zip の GitHub Releases）の 7zr.exe を使う。どちらも SHA-256 を確かめてから使う
//! - 入れる場所は <データの場所>\ComfyUI（[`crate::data_dir`]。中身はポータブル版のフォルダ）。できあがるまで本来の場所には置かない
//! - その場所にすでに何かあれば、取らずに止める（モデルが入っていることがあるので、退けたり上書きしたりしない）

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};

use serde::Serialize;
use crate::host::{AppHandle, command};

use crate::tool_install::{self as tools, Asset, Progress};

/// 入れる版（リポジトリの comfyui.lock）。勝手に新しくしない
const LOCK: &str = include_str!("../comfyui.lock");

#[derive(serde::Deserialize)]
struct Lock {
    version: String,
    archive: Asset,
    extractor: Asset,
}

fn lock() -> Lock {
    serde_json::from_str(LOCK).expect("comfyui.lock が読めません")
}

const FOLDER: &str = "ComfyUI";
/// 更新で入れ替えた、前の版（次の更新で消す。設定から 1 回だけ戻せる）
const PREVIOUS: &str = "ComfyUI.前の版";
/// 入れる途中のもの
const TEMP: &str = "ComfyUI.tmp";
/// 入れ替えの途中だけある記録。残っていれば、途中で止まっている
const JOURNAL: &str = "ComfyUI.入れ替え中.json";
/// 入れ替えるとき、名前を変えて持ち越すもの（大きい。どちらか片方のフォルダにだけある）
const MOVED: [&str; 3] = ["models", "input", "output"];

pub(crate) static BUSY: AtomicBool = AtomicBool::new(false);
static CANCEL: AtomicBool = AtomicBool::new(false);

fn install_root() -> Result<PathBuf, String> {
    crate::data_dir()
}

fn already_there(dest: &Path) -> String {
    format!("{} にすでにフォルダがあります。中を確かめて、ComfyUI ならインストール先にその場所を入れてください（MediaShelf は消したり上書きしたりしません）", dest.display())
}

/// NVIDIA の GPU が使えるか（ドライバーの NVML が読めるか）
pub fn has_nvidia() -> bool {
    nvml_wrapper::Nvml::init().is_ok_and(|n| n.device_count().is_ok_and(|c| c > 0))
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

/// 置いてある ComfyUI の版（`comfyui_version.py`。動いていなくても分かる）。読めなければ None
pub fn version_at(inner: &Path) -> Option<String> {
    let text = fs::read_to_string(inner.join("comfyui_version.py")).ok()?;
    let line = text.lines().find(|l| l.trim_start().starts_with("__version__"))?;
    Some(line.split('=').nth(1)?.trim().trim_matches(['"', '\'']).to_string()).filter(|v| !v.is_empty())
}

fn portable_version(portable: &Path) -> Option<String> {
    version_at(&portable.join("ComfyUI"))
}

/// いっしょに配る版（comfyui.lock）
pub fn bundled_version() -> String {
    lock().version
}

/// 設定の ComfyUI が、MediaShelf が入れたものか（違えば、更新も入れ替えもしない）
pub fn is_owned(comfy_dir: &str) -> bool {
    let same = |a: &Path, b: &Path| matches!((fs::canonicalize(a), fs::canonicalize(b)), (Ok(a), Ok(b)) if a == b);
    let Ok(dest) = install_root().map(|r| r.join(FOLDER)) else { return false };
    let dir = Path::new(comfy_dir.trim());
    !comfy_dir.trim().is_empty() && portable_root(&dest).as_deref() == Some(dest.as_path()) && (same(dir, &dest) || same(dir, &dest.join("ComfyUI")))
}

#[derive(Serialize, serde::Deserialize)]
struct Journal {
    incoming: String,
    outgoing: String,
}

/// `dest` の ComfyUI を `incoming` に替え、前のものを `outgoing` に残す。モデル・入力・出力は名前を変えて持ち越す（写さない）。
/// 途中で失敗したら元に戻す。途中で止まったら、次に [`recover`] が元に戻す。
fn exchange(root: &Path, incoming: &str, outgoing: &str) -> Result<(), String> {
    let (dest, inc, out) = (root.join(FOLDER), root.join(incoming), root.join(outgoing));
    if portable_root(&inc).as_deref() != Some(inc.as_path()) || out.exists() {
        return Err("ComfyUI を入れ替える準備ができていません".into());
    }
    // 持ち越すものは、入れるほうには置かない（どちらにあるかで、途中のようすが分かる）
    for name in MOVED {
        let fresh = inc.join("ComfyUI").join(name);
        if fresh.exists() {
            fs::remove_dir_all(&fresh).map_err(tools::disk_error)?;
        }
    }
    let journal = root.join(JOURNAL);
    let text = serde_json::to_string(&Journal { incoming: incoming.into(), outgoing: outgoing.into() }).map_err(|e| e.to_string())?;
    fs::write(&journal, text).map_err(tools::disk_error)?;
    let moved = (|| {
        fs::rename(&dest, &out)?;
        fs::rename(&inc, &dest)?;
        for name in MOVED {
            let from = out.join("ComfyUI").join(name);
            if from.exists() {
                fs::rename(from, dest.join("ComfyUI").join(name))?;
            }
        }
        std::io::Result::Ok(())
    })();
    if let Err(e) = moved {
        recover(root)?;
        return Err(format!("ComfyUI を入れ替えられませんでした。元のままです。ComfyUI のフォルダーを開いているものを閉じて、もう一度試してください（{e}）"));
    }
    fs::remove_file(&journal).map_err(tools::disk_error)
}

/// 入れ替えの途中で止まっていたら、入れ替える前に戻す。
pub fn recover(root: &Path) -> Result<(), String> {
    let journal = root.join(JOURNAL);
    let Ok(text) = fs::read_to_string(&journal) else {
        return Ok(());
    };
    let stuck = |e: std::io::Error| format!("ComfyUI の入れ替えが途中で止まっています。MediaShelf を開き直してください（{e}）");
    let j: Journal = serde_json::from_str(&text).map_err(|e| format!("ComfyUI の入れ替えの記録を読めません: {e}"))?;
    let (dest, inc, out) = (root.join(FOLDER), root.join(&j.incoming), root.join(&j.outgoing));
    if out.exists() {
        if dest.exists() {
            for name in MOVED {
                let (now, back) = (dest.join("ComfyUI").join(name), out.join("ComfyUI").join(name));
                if now.exists() && !back.exists() {
                    fs::rename(now, back).map_err(stuck)?;
                }
            }
            fs::rename(&dest, &inc).map_err(stuck)?;
        }
        fs::rename(&out, &dest).map_err(stuck)?;
    }
    fs::remove_file(&journal).map_err(stuck)
}

fn copy_tree(from: &Path, to: &Path) -> std::io::Result<()> {
    fs::create_dir_all(to)?;
    for e in fs::read_dir(from)? {
        let e = e?;
        let dest = to.join(e.file_name());
        if e.file_type()?.is_dir() {
            copy_tree(&e.path(), &dest)?;
        } else {
            fs::copy(e.path(), dest)?;
        }
    }
    Ok(())
}

/// 前の版の設定（user）・拡張ノード・モデルの場所の設定を、新しい版に写す。写した拡張ノードのフォルダ名を返す。
fn carry_settings(old: &Path, new: &Path) -> std::io::Result<Vec<String>> {
    let (old, new) = (old.join("ComfyUI"), new.join("ComfyUI"));
    if old.join("user").is_dir() {
        copy_tree(&old.join("user"), &new.join("user"))?;
    }
    if old.join("extra_model_paths.yaml").is_file() {
        fs::copy(old.join("extra_model_paths.yaml"), new.join("extra_model_paths.yaml"))?;
    }
    let mut nodes = Vec::new();
    for e in fs::read_dir(old.join("custom_nodes")).into_iter().flatten().flatten() {
        let name = e.file_name().to_string_lossy().into_owned();
        let dest = new.join("custom_nodes").join(&name);
        if name == "__pycache__" || name.ends_with(".old") || dest.exists() {
            continue;
        }
        if e.path().is_dir() {
            copy_tree(&e.path(), &dest)?;
            nodes.push(name);
        } else {
            fs::create_dir_all(new.join("custom_nodes"))?;
            fs::copy(e.path(), dest)?;
        }
    }
    Ok(nodes)
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ComfyStatus {
    /// 入っている版
    pub version: Option<String>,
    /// いっしょに配る版
    pub bundled: String,
    /// 更新できる（MediaShelf が入れたもので、いっしょに配る版より古い）
    pub updatable: bool,
    /// 戻せる前の版
    pub previous: Option<String>,
    /// Kiln が入れた ComfyUI の場所（入っていなければ None）
    pub installed: Option<String>,
    pub installing: bool,
    pub nvidia: bool,
}

#[command]
pub async fn comfy_setup_status(app: AppHandle) -> Result<ComfyStatus, String> {
    let root = install_root()?;
    let settings = app.state::<crate::AppState>().store.lock().unwrap().settings().unwrap_or_default();
    crate::host::async_runtime::spawn_blocking(move || {
        let dest = root.join(FOLDER);
        let version = settings.models_root().and_then(|m| version_at(m.parent()?));
        let (bundled, owned) = (bundled_version(), is_owned(&settings.comfy_dir));
        Ok(ComfyStatus {
            updatable: owned && kiln_core::parts::too_old(version.as_deref(), Some(&bundled)),
            previous: Some(root.join(PREVIOUS)).filter(|p| owned && portable_root(p).as_ref() == Some(p)).map(|p| portable_version(&p).unwrap_or_default()),
            version,
            bundled,
            installed: portable_root(&dest).filter(|p| p == &dest).map(|p| p.to_string_lossy().into_owned()),
            installing: BUSY.load(Ordering::Relaxed),
            nvidia: has_nvidia(),
        })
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
#[command]
pub async fn comfy_setup_install(app: AppHandle) -> Result<ComfyInstalled, String> {
    let busy = tools::claim(&BUSY, &CANCEL)?;
    let root = install_root()?;
    crate::host::async_runtime::spawn_blocking(move || {
        let _busy = busy;
        let agent = tools::web_agent();
        let Lock { version, archive: comfy, extractor: seven } = lock();
        let dest = root.join(FOLDER);
        // 2GB を取る前に確かめる
        if dest.exists() {
            return Err(already_there(&dest));
        }
        let temp = fetch_and_extract(&app, &agent, &root, &seven, &comfy)?;
        place(&temp, &dest)?;
        let _ = fs::remove_dir_all(tools::work_dir("comfyui"));
        Ok(ComfyInstalled { dir: dest.to_string_lossy().into_owned(), cpu: !has_nvidia(), version })
    })
    .await
    .map_err(|e| e.to_string())?
}

/// 公式のアーカイブを取って確かめ、`ComfyUI.tmp` に展開する。展開した場所を返す
fn fetch_and_extract(app: &AppHandle, agent: &ureq::Agent, root: &Path, seven: &Asset, comfy: &Asset) -> Result<PathBuf, String> {
    let work = tools::work_dir("comfyui");
    let mut emit = |stage, done, total| {
        let _ = app.emit("comfy-setup", Progress { stage, done, total });
    };
    let seven_exe = tools::fetch_verified(agent, seven, &work, &CANCEL, &mut emit)?;
    let archive = tools::fetch_verified(agent, comfy, &work, &CANCEL, &mut emit)?;
    emit("extract", 0, 0);
    fs::create_dir_all(root).map_err(tools::disk_error)?;
    let temp = root.join(TEMP);
    if temp.exists() {
        fs::remove_dir_all(&temp).map_err(tools::disk_error)?;
    }
    let out_arg = format!("-o{}", temp.display());
    let status = tools::run_hidden(&seven_exe, &["x", &archive.to_string_lossy(), &out_arg, "-y", "-bso0", "-bsp0"], Some(&work))
        .map_err(|e| format!("展開のための 7zr.exe を起動できませんでした: {e}"))?;
    if !status.success() {
        let _ = fs::remove_dir_all(&temp);
        return Err(format!("ComfyUI を展開できませんでした（7zr の終了コード {}）。空き容量（約 6GB 必要）を確かめてください", status.code().unwrap_or(-1)));
    }
    Ok(temp)
}

/// 入れ替える間、生成・動画・アップスケールを始めさせない（落とすと、また始められる）
struct Kiln(AppHandle);
impl Drop for Kiln {
    fn drop(&mut self) {
        let state = self.0.state::<crate::AppState>();
        // 入れ替えのために止めただけなので、次に要るときはまた自動で起動する
        state.comfy.allow_auto();
        state.running.store(false, Ordering::SeqCst);
        crate::queue::wake(&self.0);
    }
}

/// 生成していないことを確かめて窯を取り、MediaShelf が起動した ComfyUI を止める。
async fn hold_still(app: &AppHandle) -> Result<Kiln, String> {
    let state = app.state::<crate::AppState>();
    if app.state::<crate::upqueue::UpscaleQueue>().busy() || state.running.swap(true, Ordering::SeqCst) {
        return Err("生成かアップスケールが動いています。終わってから、もう一度押してください".into());
    }
    let kiln = Kiln(app.clone());
    if state.comfy.is_ours_alive() {
        state.comfy.stop()?;
    }
    let url = state.store.lock().unwrap().settings().map(|s| s.comfy_url).unwrap_or_default();
    let client = kiln_core::comfy::ComfyClient::new(url, "kiln");
    for _ in 0..20 {
        if client.system_stats().await.is_err() && !state.comfy.is_ours_alive() {
            return Ok(kiln);
        }
        tokio::time::sleep(std::time::Duration::from_millis(500)).await;
    }
    Err("ComfyUI が動いたままです。自分で起動した ComfyUI を閉じてから、もう一度押してください".into())
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ComfyUpdated {
    pub version: String,
    /// 要るもの（Python の部品）を自分で入れ直す必要がある拡張ノード（MediaShelf が入れたもの以外）
    pub own_nodes: Vec<String>,
}

/// MediaShelf が入れた ComfyUI を、いっしょに配る版に入れ替える。モデル・入力・出力・設定・拡張ノードは引き継ぎ、前の版を 1 つ残す。
/// 取る・展開するところまでは今の ComfyUI に触らない。進み具合は comfy-setup で知らせる
#[command]
pub async fn comfy_update(app: AppHandle) -> Result<ComfyUpdated, String> {
    let busy = tools::claim(&BUSY, &CANCEL)?;
    let root = install_root()?;
    let settings = app.state::<crate::AppState>().store.lock().unwrap().settings().unwrap_or_default();
    if !is_owned(&settings.comfy_dir) {
        return Err("自分で用意した ComfyUI は、MediaShelf からは更新しません。ComfyUI の手順で更新してください".into());
    }
    let (handle, base) = (app.clone(), root.clone());
    let (version, own_nodes) = crate::host::async_runtime::spawn_blocking(move || {
        recover(&base)?;
        let Lock { version, archive, extractor } = lock();
        let dest = base.join(FOLDER);
        if !kiln_core::parts::too_old(portable_version(&dest).as_deref(), Some(&version)) {
            return Err("ComfyUI は、もう新しい版です".to_string());
        }
        let temp = fetch_and_extract(&handle, &tools::web_agent(), &base, &extractor, &archive)?;
        // 展開したものはフォルダが 1 つ深い。入れ替えに使う形にそろえる
        let inner = portable_root(&temp).ok_or("展開した中身が ComfyUI のポータブル版ではありませんでした")?;
        let ready = base.join(format!("{TEMP}.ready"));
        if ready.exists() {
            fs::remove_dir_all(&ready).map_err(tools::disk_error)?;
        }
        fs::rename(&inner, &ready).map_err(tools::disk_error)?;
        let _ = fs::remove_dir_all(&temp);
        let _ = handle.emit("comfy-setup", Progress { stage: "install", done: 0, total: 0 });
        let nodes = carry_settings(&dest, &ready).map_err(tools::disk_error)?;
        // MediaShelf が入れた拡張ノードの部品は、新しい Python に入れ直す（入れ替える前に。だめなら今の版のまま）
        let gguf = kiln_core::rokuro::comfyui_gguf().folder;
        if nodes.contains(&gguf) {
            crate::rokuro_setup::install_requirements(&ready.join("python_embeded").join("python.exe"), &ready.join("ComfyUI").join("custom_nodes").join(&gguf))?;
        }
        Ok((version, nodes.into_iter().filter(|n| *n != gguf).collect::<Vec<_>>()))
    })
    .await
    .map_err(|e| e.to_string())??;
    if CANCEL.load(Ordering::Relaxed) {
        return Err(tools::CANCELLED.into());
    }
    let kiln = hold_still(&app).await?;
    crate::host::async_runtime::spawn_blocking(move || {
        let (_busy, _kiln) = (busy, kiln);
        let previous = root.join(PREVIOUS);
        // 前の前の版を消す（モデルは今の版にあり、ここにはない）
        if previous.exists() {
            if MOVED.iter().any(|m| has_files(&previous.join("ComfyUI").join(m))) {
                return Err(format!("{} にモデルか画像が残っています。中を確かめて、別の場所へ移してください", previous.display()));
            }
            fs::remove_dir_all(&previous).map_err(tools::disk_error)?;
        }
        exchange(&root, &format!("{TEMP}.ready"), PREVIOUS)?;
        let _ = fs::remove_dir_all(tools::work_dir("comfyui"));
        Ok(ComfyUpdated { version, own_nodes })
    })
    .await
    .map_err(|e| e.to_string())?
}

/// 中にファイルが 1 つでもあるか
fn has_files(dir: &Path) -> bool {
    fs::read_dir(dir).into_iter().flatten().flatten().any(|e| !e.path().is_dir() || has_files(&e.path()))
}

/// 更新で残した前の版に戻す（1 回だけ）。戻した版を返す
#[command]
pub async fn comfy_revert(app: AppHandle) -> Result<String, String> {
    let busy = tools::claim(&BUSY, &CANCEL)?;
    let root = install_root()?;
    let settings = app.state::<crate::AppState>().store.lock().unwrap().settings().unwrap_or_default();
    if !is_owned(&settings.comfy_dir) || portable_root(&root.join(PREVIOUS)) != Some(root.join(PREVIOUS)) {
        return Err("戻せる前の版がありません".into());
    }
    let kiln = hold_still(&app).await?;
    crate::host::async_runtime::spawn_blocking(move || {
        let (_busy, _kiln) = (busy, kiln);
        recover(&root)?;
        let newer = root.join(TEMP);
        if newer.exists() {
            fs::remove_dir_all(&newer).map_err(tools::disk_error)?;
        }
        exchange(&root, PREVIOUS, TEMP)?;
        // 新しいほうは残さない（モデルは戻した版へ移してある）
        let _ = fs::remove_dir_all(&newer);
        Ok(portable_version(&root.join(FOLDER)).unwrap_or_default())
    })
    .await
    .map_err(|e| e.to_string())?
}

#[command]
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

    fn portable(dir: &Path, version: &str) {
        make_portable(dir);
        fs::write(dir.join("ComfyUI").join("comfyui_version.py"), format!("# auto\n__version__ = \"{version}\"\n")).unwrap();
        for m in MOVED {
            fs::create_dir_all(dir.join("ComfyUI").join(m)).unwrap();
            fs::write(dir.join("ComfyUI").join(m).join("put_here"), b"").unwrap();
        }
    }

    const READY: &str = "ComfyUI.tmp.ready";

    /// 今の版（モデルと画像入り）と、入れる版
    fn two_versions() -> tempfile::TempDir {
        let d = tempfile::tempdir().unwrap();
        portable(&d.path().join(FOLDER), "0.34.0");
        fs::create_dir_all(d.path().join(FOLDER).join("ComfyUI/models/checkpoints")).unwrap();
        fs::write(d.path().join(FOLDER).join("ComfyUI/models/checkpoints/my.safetensors"), b"m").unwrap();
        fs::write(d.path().join(FOLDER).join("ComfyUI/output/a.png"), b"p").unwrap();
        portable(&d.path().join(READY), "0.49.0");
        d
    }

    fn holds(root: &Path, version: &str) {
        let now = root.join(FOLDER);
        assert_eq!(portable_version(&now).as_deref(), Some(version));
        assert_eq!(fs::read(now.join("ComfyUI/models/checkpoints/my.safetensors")).unwrap(), b"m");
        assert_eq!(fs::read(now.join("ComfyUI/output/a.png")).unwrap(), b"p");
        assert!(!root.join(JOURNAL).exists());
    }

    #[test]
    fn 更新するとモデルと画像を持ち越し_前の版に戻せる() {
        let d = two_versions();
        let root = d.path();
        exchange(root, READY, PREVIOUS).unwrap();
        holds(root, "0.49.0");
        let previous = root.join(PREVIOUS);
        assert_eq!(portable_version(&previous).as_deref(), Some("0.34.0"));
        assert!(!has_files(&previous.join("ComfyUI/models")));
        exchange(root, PREVIOUS, TEMP).unwrap();
        holds(root, "0.34.0");
        assert!(!previous.exists() && !has_files(&root.join(TEMP).join("ComfyUI/models")));
    }

    #[test]
    fn 入れ替えの途中で止まっても_元に戻る() {
        // どこで止まっても（0 は始める前、5 は最後の 1 つを移したあと）
        for stopped_after in 0..=5 {
            let d = two_versions();
            let root = d.path();
            let (dest, ready, prev) = (root.join(FOLDER), root.join(READY), root.join(PREVIOUS));
            for m in MOVED {
                fs::remove_dir_all(ready.join("ComfyUI").join(m)).unwrap();
            }
            fs::write(root.join(JOURNAL), format!("{{\"incoming\":\"{READY}\",\"outgoing\":\"{PREVIOUS}\"}}")).unwrap();
            let mut steps: Vec<(PathBuf, PathBuf)> = vec![(dest.clone(), prev.clone()), (ready, dest.clone())];
            steps.extend(MOVED.map(|m| (prev.join("ComfyUI").join(m), dest.join("ComfyUI").join(m))));
            for (from, to) in steps.into_iter().take(stopped_after) {
                fs::rename(from, to).unwrap();
            }
            recover(root).unwrap();
            holds(root, "0.34.0");
            assert!(!prev.exists(), "{stopped_after}");
        }
        // 止まっていなければ、何もしない
        let d = two_versions();
        recover(d.path()).unwrap();
        holds(d.path(), "0.34.0");
    }

    #[test]
    fn 入れ替えられなければ_元のまま() {
        let d = two_versions();
        fs::create_dir_all(d.path().join(PREVIOUS)).unwrap();
        assert!(exchange(d.path(), READY, PREVIOUS).is_err());
        holds(d.path(), "0.34.0");
        assert!(exchange(d.path(), "ない", "ComfyUI.x").is_err());
        holds(d.path(), "0.34.0");
    }

    #[test]
    fn 設定と拡張ノードは写す() {
        let d = two_versions();
        let (old, new) = (d.path().join(FOLDER), d.path().join(READY));
        for f in ["user/default/comfy.settings.json", "custom_nodes/ComfyUI-GGUF/nodes.py", "custom_nodes/__pycache__/x.pyc", "extra_model_paths.yaml"] {
            let f = old.join("ComfyUI").join(f);
            fs::create_dir_all(f.parent().unwrap()).unwrap();
            fs::write(f, b"old").unwrap();
        }
        assert_eq!(carry_settings(&old, &new).unwrap(), vec!["ComfyUI-GGUF".to_string()]);
        assert!(new.join("ComfyUI/user/default/comfy.settings.json").is_file() && new.join("ComfyUI/extra_model_paths.yaml").is_file());
        assert!(new.join("ComfyUI/custom_nodes/ComfyUI-GGUF/nodes.py").is_file() && !new.join("ComfyUI/custom_nodes/__pycache__").exists());
        assert!(old.join("ComfyUI/user/default/comfy.settings.json").is_file(), "前の版にも残す（戻したときに使う）");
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

    #[test]
    fn the_lock_file_points_to_the_official_place() {
        let l = lock();
        assert!(l.archive.url.starts_with("https://github.com/Comfy-Org/ComfyUI/releases/download/") && l.archive.url.contains(&l.version));
        assert!(l.extractor.url.starts_with("https://github.com/ip7z/7zip/releases/download/"));
        for a in [&l.archive, &l.extractor] {
            assert!(a.sha256.len() == 64 && a.bytes > 0 && a.url.ends_with(&a.name), "{}", a.name);
        }
    }
}
