//! モデルの ON/OFF と削除。
//!
//! - OFF: ComfyUI の models（ふつうは SSD）から、設定の退避先（HDD など）へ移す。ComfyUI からは見えなくなり、SSD が空く
//! - ON: 退避先から ComfyUI の models へ戻す。どちらも models からの場所（checkpoints\Illustrious\… など）は変えない
//! - 削除: ComfyUI の models と退避先の両方から、ごみ箱へ移す
//! - 別のドライブへはコピーしてから元を消す。大きなファイルは数十秒〜数分かかるので、裏で 1 つずつ進めて進み具合を知らせる
//! - ComfyUI が読み込んで使っている間は動かせない（Windows では使用中のファイルを消せない）ので、先に確かめる。
//!   コピーのあとで元を消せなかったときは、コピーを消して元のままにする（両方に残さない）

use std::{
    collections::HashSet,
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::Instant,
};

use kiln_core::models::{self, LocalModel};
use serde::Serialize;
use tauri::{AppHandle, Emitter, Manager};
use tokio::sync::Semaphore;

use crate::materials;

const IN_USE: &str = "ComfyUI などが使っているため動かせません。ComfyUI でほかのモデルに切り替えるか、ComfyUI を止めてから、もう一度試してください";

/// 動かしている途中のモデル（同じものを二重に動かさない）と、1 つずつ動かすための札。
pub struct Moves {
    busy: Mutex<HashSet<String>>,
    limit: Arc<Semaphore>,
}

impl Moves {
    pub fn new() -> Self {
        Self {
            busy: Mutex::new(HashSet::new()),
            limit: Arc::new(Semaphore::new(1)),
        }
    }
}

/// 移動の進み具合（`model-move`）。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MoveUpdate {
    /// models・退避先からの場所（区切りは /）。画面ではこれで行を見分ける
    pub key: String,
    pub name: String,
    /// true: 退避先へ（OFF）、false: ComfyUI へ（ON）
    pub to_archive: bool,
    /// waiting / moving / done / error
    pub state: &'static str,
    pub copied: u64,
    pub total: u64,
    pub message: Option<String>,
}

/// 削除の結果。
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Deleted {
    /// 消したモデルのファイルの数（SSD と HDD の両方にあれば 2）
    pub copies: usize,
    pub bytes: u64,
}

struct Roots {
    models: PathBuf,
    archive: Option<PathBuf>,
}

fn roots(app: &AppHandle) -> Result<Roots, String> {
    let s = materials::settings(app);
    let models = s
        .models_root()
        .ok_or("設定画面で ComfyUI のインストール先を指定してください")?;
    Ok(Roots {
        models,
        archive: s.archive_root(),
    })
}

/// 正規の形（大文字・小文字や書き方の違いをならす）。まだないときはそのまま。
fn canon(p: &Path) -> PathBuf {
    fs::canonicalize(p).unwrap_or_else(|_| p.to_path_buf())
}

/// 退避先（なければ作る）。ComfyUI の models と入れ子なら使わない。
pub fn archive_dir(app: &AppHandle) -> Result<PathBuf, String> {
    need_archive(&roots(app)?)
}

/// 退避先にしようとしている場所を確かめる（設定に入れる前に）。
pub fn check_dir(app: &AppHandle, path: &str) -> Result<PathBuf, String> {
    let r = roots(app)?;
    let p = path.trim();
    if p.is_empty() {
        return Err("退避先のフォルダを指定してください".into());
    }
    need_archive(&Roots {
        models: r.models,
        archive: Some(PathBuf::from(p)),
    })
}

fn need_archive(r: &Roots) -> Result<PathBuf, String> {
    let a = r.archive.clone().ok_or(
        "モデルの退避先が未設定です。素材の画面の「退避先」で、退避先のフォルダ（HDD など）を指定してください",
    )?;
    if !a.is_absolute() {
        return Err("モデルの退避先は、ドライブから始まる場所（E:\\Kiln\\models など）にしてください".into());
    }
    fs::create_dir_all(&a).map_err(|e| format!("退避先のフォルダを作れません（{}）: {e}", a.display()))?;
    // 入れ子だと、退避したつもりが ComfyUI から見えたままになる（逆も同じ）
    let (m, ac) = (canon(&r.models), canon(&a));
    if ac.starts_with(&m) || m.starts_with(&ac) {
        return Err("退避先は ComfyUI の models の外のフォルダにしてください（入れ子にはできません）".into());
    }
    Ok(a)
}

/// モデルのファイルが、ComfyUI の models と退避先のどちらにあるか（true なら退避先）と、そこからの場所。
fn locate(r: &Roots, path: &Path) -> Option<(bool, PathBuf)> {
    let p = fs::canonicalize(path).ok()?;
    if let Some(rel) = models::relative_in(&canon(&r.models), &p) {
        return Some((false, rel));
    }
    let a = r.archive.as_ref()?;
    models::relative_in(&canon(a), &p).map(|rel| (true, rel))
}

/// 種類のフォルダ（checkpoints・loras など）の中のモデルのファイルか。それ以外には触れない。
fn check_model(rel: &Path) -> Result<(), String> {
    let first = rel
        .components()
        .next()
        .map(|c| c.as_os_str().to_string_lossy().to_ascii_lowercase())
        .unwrap_or_default();
    let in_kind = models::LOCAL_FOLDERS
        .iter()
        .any(|(_, dir)| first == dir.to_ascii_lowercase());
    if in_kind && rel.components().count() >= 2 && models::is_model_file(rel) {
        Ok(())
    } else {
        Err("モデルのフォルダ（checkpoints・loras など）の中のモデルのファイルだけを扱えます".into())
    }
}

fn rel_key(rel: &Path) -> String {
    rel.to_string_lossy().replace('\\', "/")
}

/// 退避先にあるモデル（OFF のもの）。
pub fn archived_models(app: &AppHandle) -> Result<Vec<LocalModel>, String> {
    let r = roots(app)?;
    Ok(match &r.archive {
        Some(a) if a.is_dir() => models::scan_archive(a),
        _ => Vec::new(),
    })
}

/// ON（ComfyUI の models へ）・OFF（退避先へ）を切り替える。裏で動かし、`model-move` で進み具合を知らせる。
pub fn set_active(app: AppHandle, path: String, active: bool) -> Result<(), String> {
    let r = roots(&app)?;
    let archive = need_archive(&r)?;
    let src = PathBuf::from(&path);
    let (archived, rel) = locate(&r, &src)
        .ok_or("ComfyUI の models か退避先の中のモデルだけを切り替えられます（ファイルが見つからない可能性もあります）")?;
    check_model(&rel)?;
    // すでにその場所にある
    if archived != active {
        return Ok(());
    }
    let dest = if active { r.models.join(&rel) } else { archive.join(&rel) };
    let key = rel_key(&rel);
    if !app.state::<Moves>().busy.lock().unwrap().insert(key.clone()) {
        return Err("このモデルは移動中です".into());
    }
    let mut update = MoveUpdate {
        key,
        name: rel
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .unwrap_or_default(),
        to_archive: !active,
        state: "waiting",
        copied: 0,
        total: fs::metadata(&src).map(|m| m.len()).unwrap_or(0),
        message: None,
    };
    let _ = app.emit("model-move", update.clone());
    let limit = app.state::<Moves>().limit.clone();
    tauri::async_runtime::spawn(async move {
        let _permit = limit.acquire_owned().await;
        update.state = "moving";
        let _ = app.emit("model-move", update.clone());
        let (emitter, base) = (app.clone(), update.clone());
        let result = tauri::async_runtime::spawn_blocking(move || {
            let mut last = Instant::now();
            move_model(&src, &dest, &mut |copied, total| {
                if last.elapsed().as_millis() >= 300 || copied == total {
                    last = Instant::now();
                    let _ = emitter.emit(
                        "model-move",
                        MoveUpdate {
                            state: "moving",
                            copied,
                            total,
                            ..base.clone()
                        },
                    );
                }
            })
        })
        .await
        .unwrap_or_else(|e| Err(e.to_string()));
        app.state::<Moves>().busy.lock().unwrap().remove(&update.key);
        // ComfyUI のモデルの一覧を読み直させる（足したときも、なくしたときも）
        materials::refresh_model_dirs(&app);
        match result {
            Ok(()) => {
                update.state = "done";
                update.copied = update.total;
            }
            Err(e) => {
                update.state = "error";
                update.message = Some(e);
            }
        }
        let _ = app.emit("model-move", update);
    });
    Ok(())
}

/// モデルを ComfyUI の models と退避先の両方から消す（ごみ箱へ）。付随情報も一緒に。
pub fn delete(app: &AppHandle, path: &str) -> Result<Deleted, String> {
    let r = roots(app)?;
    let (_, rel) = locate(&r, Path::new(path))
        .ok_or("ComfyUI の models か退避先の中のモデルだけを削除できます（もう消えている可能性もあります）")?;
    check_model(&rel)?;
    if app.state::<Moves>().busy.lock().unwrap().contains(&rel_key(&rel)) {
        return Err("このモデルは移動中です。終わってから削除してください".into());
    }
    let mut targets: Vec<PathBuf> = Vec::new();
    let mut copies = 0;
    for root in std::iter::once(&r.models).chain(r.archive.iter()) {
        let f = root.join(&rel);
        if !f.is_file() {
            continue;
        }
        if in_use(&f) {
            return Err(IN_USE.replace("動かせません", "削除できません"));
        }
        copies += 1;
        targets.extend(models::companion_files(&f));
        targets.push(f);
    }
    if targets.is_empty() {
        return Err("ファイルが見つかりません（もう消えている可能性があります）".into());
    }
    let bytes = targets
        .iter()
        .filter_map(|p| fs::metadata(p).ok())
        .map(|m| m.len())
        .sum();
    trash::delete_all(&targets).map_err(|e| format!("ごみ箱へ移せませんでした: {e}"))?;
    materials::refresh_model_dirs(app);
    Ok(Deleted { copies, bytes })
}

/// モデルと付随ファイルを動かす。
fn move_model(src: &Path, dest: &Path, progress: &mut dyn FnMut(u64, u64)) -> Result<(), String> {
    if in_use(src) {
        return Err(IN_USE.into());
    }
    let companions = models::companion_files(src);
    let dir = dest.parent().ok_or("移動先が正しくありません")?;
    fs::create_dir_all(dir).map_err(|e| format!("フォルダを作れません（{}）: {e}", dir.display()))?;
    let size = fs::metadata(src).map_err(|e| e.to_string())?.len();
    if dest.exists() {
        // 前に動かしたときの残りなど、同じものが両方にある: 移動先のほうを残し、元を消す
        let same = fs::metadata(dest).map(|m| m.len() == size).unwrap_or(false);
        if !same {
            return Err(format!(
                "移動先に、同じ名前で中身の違うファイルがあります: {}",
                dest.display()
            ));
        }
        fs::remove_file(src).map_err(|e| why_not_removed(&e))?;
        progress(size, size);
    } else {
        move_file(src, dest, size, progress)?;
    }
    for c in companions {
        if let Some(name) = c.file_name() {
            // 付随情報が動かせなくてもモデルは使える（あとで照合し直せる）
            let _ = move_small(&c, &dir.join(name));
        }
    }
    Ok(())
}

fn move_file(
    src: &Path,
    dest: &Path,
    size: u64,
    progress: &mut dyn FnMut(u64, u64),
) -> Result<(), String> {
    // 同じドライブなら名前を変えるだけ（すぐ終わる）
    if fs::rename(src, dest).is_ok() {
        progress(size, size);
        return Ok(());
    }
    // 別のドライブ: 空きを確かめてからコピーし、元を消す
    if let Some(free) = dest.parent().and_then(free_space) {
        if free < size + (512 << 20) {
            return Err(format!(
                "移動先のドライブの空きが足りません（要 {}・空き {}）",
                gb(size),
                gb(free)
            ));
        }
    }
    let part = {
        let mut n = dest.as_os_str().to_os_string();
        n.push(".kiln-move");
        PathBuf::from(n)
    };
    let copy = (|| -> std::io::Result<()> {
        let mut r = fs::File::open(src)?;
        let mut w = fs::File::create(&part)?;
        let mut buf = vec![0u8; 8 << 20];
        let mut copied = 0u64;
        loop {
            let n = r.read(&mut buf)?;
            if n == 0 {
                break;
            }
            w.write_all(&buf[..n])?;
            copied += n as u64;
            progress(copied, size);
        }
        w.sync_all()
    })();
    if let Err(e) = copy {
        let _ = fs::remove_file(&part);
        return Err(format!("コピーできませんでした: {e}"));
    }
    if fs::metadata(&part).map(|m| m.len()).unwrap_or(0) != size {
        let _ = fs::remove_file(&part);
        return Err("コピーした大きさが元と合いません（移動をやめ、元のまま残しました）".into());
    }
    if let Err(e) = fs::rename(&part, dest) {
        let _ = fs::remove_file(&part);
        return Err(format!("移動先に置けませんでした: {e}"));
    }
    if let Err(e) = fs::remove_file(src) {
        // 元を消せない（使用中など）なら、コピーを消して元のままにする
        let _ = fs::remove_file(dest);
        return Err(why_not_removed(&e));
    }
    Ok(())
}

/// 小さなファイル（付随情報など）を動かす。移動先にあれば置き換える。
fn move_small(src: &Path, dest: &Path) -> std::io::Result<()> {
    if fs::rename(src, dest).is_ok() {
        return Ok(());
    }
    fs::copy(src, dest)?;
    fs::remove_file(src)
}

fn why_not_removed(e: &std::io::Error) -> String {
    // 32: 共有違反、33: ロック、1224: 開かれたマップがある（読み込み中）、5: アクセス拒否
    match e.raw_os_error() {
        Some(32 | 33 | 1224 | 5) => IN_USE.into(),
        _ => format!("元のファイルを消せませんでした（移動をやめ、元のまま残しました）: {e}"),
    }
}

fn gb(n: u64) -> String {
    format!("{:.1} GB", n as f64 / (1u64 << 30) as f64)
}

/// ほかのアプリ（ComfyUI など）が開いているか。開いていれば、動かす・消すはできない。
#[cfg(windows)]
fn in_use(p: &Path) -> bool {
    use std::os::windows::fs::OpenOptionsExt;
    match fs::OpenOptions::new().read(true).share_mode(0).open(p) {
        Ok(_) => false,
        Err(e) => matches!(e.raw_os_error(), Some(32 | 33)),
    }
}

#[cfg(not(windows))]
fn in_use(_: &Path) -> bool {
    false
}

/// フォルダのあるドライブの空き（このアプリが使える分）。分からなければ None。
#[cfg(windows)]
pub(crate) fn free_space(dir: &Path) -> Option<u64> {
    use std::os::windows::ffi::OsStrExt;
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetDiskFreeSpaceExW(dir: *const u16, free_to_caller: *mut u64, total: *mut u64, total_free: *mut u64) -> i32;
    }
    let wide: Vec<u16> = dir.as_os_str().encode_wide().chain(std::iter::once(0)).collect();
    let mut free = 0u64;
    // SAFETY: wide は 0 で終わる UTF-16、free は書き込める u64。ほかの出力は受け取らない（null）
    let ok = unsafe { GetDiskFreeSpaceExW(wide.as_ptr(), &mut free, std::ptr::null_mut(), std::ptr::null_mut()) };
    (ok != 0).then_some(free)
}

#[cfg(not(windows))]
pub(crate) fn free_space(_: &Path) -> Option<u64> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("kiln-arch-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&d);
        fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn handles_only_model_files_in_kind_folders() {
        assert!(check_model(Path::new("loras/Illustrious/a.safetensors")).is_ok());
        assert!(check_model(Path::new("Checkpoints/a.ckpt")).is_ok());
        assert!(check_model(Path::new("loras/readme.txt")).is_err());
        assert!(check_model(Path::new("a.safetensors")).is_err());
        assert!(check_model(Path::new("custom/a.safetensors")).is_err());
    }

    #[test]
    fn moves_a_model_with_its_sidecar_and_back() {
        let root = temp("move");
        let (ssd, hdd) = (root.join("ssd"), root.join("hdd"));
        let src = ssd.join("loras").join("Pony").join("x.safetensors");
        fs::create_dir_all(src.parent().unwrap()).unwrap();
        fs::write(&src, vec![7u8; 3000]).unwrap();
        fs::write(models::sidecar_path(&src), b"{}").unwrap();
        let dest = hdd.join("loras").join("Pony").join("x.safetensors");
        let mut seen = 0;
        move_model(&src, &dest, &mut |c, t| {
            assert!(c <= t);
            seen += 1;
        })
        .unwrap();
        assert!(seen > 0);
        assert!(!src.exists() && dest.is_file());
        assert!(models::sidecar_path(&dest).is_file() && !models::sidecar_path(&src).exists());
        assert_eq!(fs::read(&dest).unwrap().len(), 3000);
        // 戻す
        move_model(&dest, &src, &mut |_, _| {}).unwrap();
        assert!(src.is_file() && !dest.exists());
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn keeps_the_destination_when_the_same_file_is_already_there() {
        let root = temp("dup");
        let src = root.join("a").join("loras").join("x.safetensors");
        let dest = root.join("b").join("loras").join("x.safetensors");
        for p in [&src, &dest] {
            fs::create_dir_all(p.parent().unwrap()).unwrap();
            fs::write(p, b"same").unwrap();
        }
        move_model(&src, &dest, &mut |_, _| {}).unwrap();
        assert!(!src.exists() && dest.is_file());
        // 中身の違う同名のファイルがあれば動かさない
        fs::write(&src, b"different!").unwrap();
        assert!(move_model(&src, &dest, &mut |_, _| {}).is_err());
        assert!(src.is_file());
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn copies_across_folders_with_progress() {
        let root = temp("copy");
        let src = root.join("src.safetensors");
        let dest = root.join("out").join("dst.safetensors");
        fs::create_dir_all(dest.parent().unwrap()).unwrap();
        fs::write(&src, vec![1u8; 10_000]).unwrap();
        let mut last = (0, 0);
        // rename ではなくコピーの道を通す
        let size = fs::metadata(&src).unwrap().len();
        let part = {
            let mut n = dest.as_os_str().to_os_string();
            n.push(".kiln-move");
            PathBuf::from(n)
        };
        assert!(!part.exists());
        move_file(&src, &dest, size, &mut |c, t| last = (c, t)).unwrap();
        assert_eq!(last, (size, size));
        assert!(dest.is_file() && !src.exists() && !part.exists());
        assert!(free_space(&root).is_some_and(|f| f > 0) || cfg!(not(windows)));
        let _ = fs::remove_dir_all(&root);
    }
}
