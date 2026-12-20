//! バックアップと復元。
//!
//! バックアップは1つのフォルダ（`kiln-backup-日時`）にまとめる。
//! - `kiln.db`: 設定・レシピ帳・判定の記録など（API トークンは OS の資格情報ストアにあり、含まれない）
//! - `images/`: 焼いた画像（任意。量が多いと大きくなる）
//! - `videos/`: ろくろの動画（任意。「動画も含める」。動画は大きい）
//! - `manifest.json`: 作った日時、形式、元の画像フォルダの場所
//!
//! 復元では、先に今のデータを自動でバックアップしてから置き換える。

use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};
use thiserror::Error;

use crate::store::{Store, StoreError};

pub const MANIFEST: &str = "manifest.json";
pub const DB_FILE: &str = "kiln.db";
pub const IMAGES_DIR: &str = "images";
pub const VIDEOS_DIR: &str = "videos";

#[derive(Debug, Error)]
pub enum BackupError {
    #[error(transparent)]
    Store(#[from] StoreError),
    #[error("ファイルを読み書きできません: {0}")]
    Io(#[from] std::io::Error),
    #[error("生成の記録のバックアップではありません（{0}）")]
    NotBackup(String),
    #[error(
        "新しい版の生成エンジン で作ったバックアップです（形式 {0}）。MediaShelf を更新してから復元してください"
    )]
    TooNew(i64),
    #[error("すでに同じ名前のバックアップがあります: {0}")]
    Exists(String),
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Manifest {
    pub app: String,
    pub schema_version: i64,
    pub created_at: i64,
    /// バックアップを取った PC での画像フォルダ（復元先でパスを付け替えるため）
    pub images_dir: String,
    pub includes_images: bool,
    pub image_count: u32,
    pub image_files: u32,
    pub bytes: u64,
    /// バックアップを取った PC での動画のフォルダ（ろくろ。前の版のバックアップにはない）
    #[serde(default)]
    pub videos_dir: String,
    #[serde(default)]
    pub includes_videos: bool,
    #[serde(default)]
    pub video_files: u32,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BackupEntry {
    pub dir: String,
    pub manifest: Manifest,
}

/// `src` の中身を `dst` へ写す（サブフォルダも）。`overwrite` が false なら、すでにあるファイルは残す。
/// 写したファイル数とバイト数を返す。
pub fn copy_tree(src: &Path, dst: &Path, overwrite: bool) -> std::io::Result<(u32, u64)> {
    let mut files = 0;
    let mut bytes = 0;
    if !src.is_dir() {
        return Ok((0, 0));
    }
    std::fs::create_dir_all(dst)?;
    for entry in std::fs::read_dir(src)? {
        let entry = entry?;
        let kind = entry.file_type()?;
        let to = dst.join(entry.file_name());
        // シンボリックリンクはたどらない（画像フォルダの外を写さないため）
        if kind.is_dir() {
            let (f, b) = copy_tree(&entry.path(), &to, overwrite)?;
            files += f;
            bytes += b;
        } else if kind.is_file() && (overwrite || !to.exists()) {
            bytes += copy_whole(&entry.path(), &to)?;
            files += 1;
        }
    }
    Ok((files, bytes))
}

/// ファイルを写す。書き終えてから本来の名前にするので、途中で止まっても書きかけが本物の名前で残らない。
fn copy_whole(from: &Path, to: &Path) -> std::io::Result<u64> {
    let mut name = to.as_os_str().to_os_string();
    name.push(".kiln-part");
    let part = PathBuf::from(name);
    std::fs::copy(from, &part)
        .and_then(|n| std::fs::rename(&part, to).map(|_| n))
        .inspect_err(|_| {
            let _ = std::fs::remove_file(&part);
        })
}

/// `src` の中身を `dst` へ移す（サブフォルダも）。同じドライブなら名前の付け替え、違えば写してから消す。
/// `dst` に同じ名前があるもの・移せなかったもの（空きが足りないなど）は元に残し、その一覧を返す（移せた分の
/// 記録を呼ぶ側が直せるように、途中では止めない）。空になったフォルダは消す。
pub fn move_tree(src: &Path, dst: &Path) -> std::io::Result<(u32, Vec<PathBuf>)> {
    let mut moved = 0;
    let mut skipped = Vec::new();
    if !src.is_dir() {
        return Ok((0, skipped));
    }
    std::fs::create_dir_all(dst)?;
    for entry in std::fs::read_dir(src)?.flatten() {
        let Ok(kind) = entry.file_type() else {
            skipped.push(entry.path());
            continue;
        };
        let to = dst.join(entry.file_name());
        if kind.is_dir() {
            match move_tree(&entry.path(), &to) {
                Ok((m, s)) => {
                    moved += m;
                    skipped.extend(s);
                }
                Err(_) => skipped.push(entry.path()),
            }
        } else if kind.is_file() {
            if to.exists() {
                skipped.push(entry.path());
                continue;
            }
            if std::fs::rename(entry.path(), &to).is_err() {
                if copy_whole(&entry.path(), &to).is_err() {
                    skipped.push(entry.path());
                    continue;
                }
                // 元を消せなくても、写したほうを使う（元は余りとして残る）
                let _ = std::fs::remove_file(entry.path());
            }
            moved += 1;
        }
    }
    // 空になっていれば消す（残したものがあれば消えない）
    let _ = std::fs::remove_dir(src);
    Ok((moved, skipped))
}

/// バックアップを `root` の下に作る。`stamp` はフォルダ名に付ける日時（例: 20261107-143000）。
pub fn create(
    store: &Store,
    images_dir: &Path,
    root: &Path,
    include_images: bool,
    now: i64,
    stamp: &str,
) -> Result<BackupEntry, BackupError> {
    std::fs::create_dir_all(root)?;
    let dir = root.join(format!("kiln-backup-{stamp}"));
    if dir.exists() {
        return Err(BackupError::Exists(dir.display().to_string()));
    }
    std::fs::create_dir_all(&dir)?;
    let result = (|| {
        store.backup_to(&dir.join(DB_FILE))?;
        let mut bytes = std::fs::metadata(dir.join(DB_FILE))?.len();
        let mut image_files = 0;
        if include_images {
            let (f, b) = copy_tree(images_dir, &dir.join(IMAGES_DIR), true)?;
            image_files = f;
            bytes += b;
        }
        let manifest = Manifest {
            app: "kiln".into(),
            schema_version: Store::schema_version(),
            created_at: now,
            images_dir: images_dir.display().to_string(),
            includes_images: include_images,
            image_count: store.image_count()?,
            image_files,
            bytes,
            videos_dir: String::new(),
            includes_videos: false,
            video_files: 0,
        };
        std::fs::write(
            dir.join(MANIFEST),
            serde_json::to_string_pretty(&manifest).unwrap_or_default(),
        )?;
        Ok(BackupEntry {
            dir: dir.display().to_string(),
            manifest,
        })
    })();
    // 途中で失敗したら、作りかけのフォルダは残さない
    if result.is_err() {
        let _ = std::fs::remove_dir_all(&dir);
    }
    result
}

/// 作ったバックアップに、画像を写し足す。目録を書き直して返す。大きいので、呼ぶ側は DB を持たずに動かす。
pub fn add_images(backup_dir: &Path, images_dir: &Path) -> Result<Manifest, BackupError> {
    let mut m = inspect(backup_dir)?;
    let (f, b) = copy_tree(images_dir, &backup_dir.join(IMAGES_DIR), true)?;
    m.includes_images = true;
    m.image_files = f;
    m.bytes += b;
    std::fs::write(backup_dir.join(MANIFEST), serde_json::to_string_pretty(&m).unwrap_or_default())?;
    Ok(m)
}

/// 作ったバックアップに、ろくろの動画のフォルダの場所を書き、`include` なら動画も写す。目録を書き直して返す。
pub fn add_videos(backup_dir: &Path, videos_dir: &Path, include: bool) -> Result<Manifest, BackupError> {
    let mut m = inspect(backup_dir)?;
    m.videos_dir = videos_dir.display().to_string();
    if include && videos_dir.is_dir() {
        let (f, b) = copy_tree(videos_dir, &backup_dir.join(VIDEOS_DIR), true)?;
        m.includes_videos = true;
        m.video_files = f;
        m.bytes += b;
    }
    std::fs::write(backup_dir.join(MANIFEST), serde_json::to_string_pretty(&m).unwrap_or_default())?;
    Ok(m)
}

/// 復元した DB の動画のパスを、今の動画のフォルダに付け替える。バックアップに動画があれば
/// `videos/restored-日時` に写す（今の動画と混ざらないように）。返すのは写した数。
pub fn restore_videos(store: &Store, from: &Path, videos_dir: &Path, stamp: &str) -> Result<u32, BackupError> {
    let m = inspect(from)?;
    if m.videos_dir.is_empty() {
        return Ok(0);
    }
    let target = if m.includes_videos {
        videos_dir.join(format!("restored-{stamp}"))
    } else {
        videos_dir.to_path_buf()
    };
    store.rebase_clip_paths(&m.videos_dir, &target.display().to_string())?;
    if m.includes_videos {
        Ok(copy_tree(&from.join(VIDEOS_DIR), &target, false)?.0)
    } else {
        Ok(0)
    }
}

/// フォルダが Kiln のバックアップか確かめ、目録を返す。
pub fn inspect(dir: &Path) -> Result<Manifest, BackupError> {
    let raw = std::fs::read_to_string(dir.join(MANIFEST))
        .map_err(|_| BackupError::NotBackup("manifest.json がありません".into()))?;
    let m: Manifest =
        serde_json::from_str(&raw).map_err(|e| BackupError::NotBackup(e.to_string()))?;
    if m.app != "kiln" {
        return Err(BackupError::NotBackup(format!("app = {}", m.app)));
    }
    if !dir.join(DB_FILE).is_file() {
        return Err(BackupError::NotBackup("kiln.db がありません".into()));
    }
    if m.schema_version > Store::schema_version() {
        return Err(BackupError::TooNew(m.schema_version));
    }
    Ok(m)
}

/// `root` の下にあるバックアップ（新しい順）。壊れたものは除く。
pub fn list(root: &Path) -> Vec<BackupEntry> {
    let Ok(rd) = std::fs::read_dir(root) else {
        return Vec::new();
    };
    let mut out: Vec<BackupEntry> = rd
        .filter_map(Result::ok)
        .filter(|e| e.file_type().map(|t| t.is_dir()).unwrap_or(false))
        .filter_map(|e| {
            inspect(&e.path()).ok().map(|m| BackupEntry {
                dir: e.path().display().to_string(),
                manifest: m,
            })
        })
        .collect();
    out.sort_by(|a, b| {
        b.manifest
            .created_at
            .cmp(&a.manifest.created_at)
            .then(b.dir.cmp(&a.dir))
    });
    out
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RestoreResult {
    /// 復元の前に自動で取った、今のデータのバックアップ
    pub safety_backup: String,
    pub images_copied: u32,
    pub paths_rebased: usize,
}

/// バックアップから復元する。先に今のデータを `root` へ自動でバックアップする（画像は含めない）。
/// 画像は今の画像フォルダにないものだけ写し、DB の画像パスを今の画像フォルダに付け替える。
pub fn restore(
    store: &mut Store,
    images_dir: &Path,
    root: &Path,
    from: &Path,
    now: i64,
    stamp: &str,
) -> Result<RestoreResult, BackupError> {
    let manifest = inspect(from)?;
    let safety = create(
        store,
        images_dir,
        root,
        false,
        now,
        &format!("{stamp}-before-restore"),
    )?;
    store.restore_from(&from.join(DB_FILE))?;
    // 画像は、今の画像と混ざらないよう専用のフォルダ（images/restored-日時）に戻す。
    // 今の画像フォルダにも同じ番号の焼成（run-3 など）があり得るため、同じ場所に戻すと別の画像を指してしまう
    let target = if manifest.includes_images {
        images_dir.join(format!("restored-{stamp}"))
    } else {
        images_dir.to_path_buf()
    };
    let paths_rebased =
        store.rebase_image_paths(&manifest.images_dir, &target.display().to_string())?;
    let (images_copied, _) = if manifest.includes_images {
        copy_tree(&from.join(IMAGES_DIR), &target, false)?
    } else {
        (0, 0)
    };
    Ok(RestoreResult {
        safety_backup: safety.dir,
        images_copied,
        paths_rebased,
    })
}

/// 前の既定のバックアップ置き場（作業フォルダの backups）。今は [`ksanhub_app_root`] に移す。
pub fn default_root(data_dir: &Path) -> PathBuf {
    data_dir.join("backups")
}

/// KsanHub のバックアップの保存先。KsanHub の設定（`<ksan_home>\KsanHub\settings.json` の `backupDir`）、
/// なければ KsanHub の既定の `<ksan_home>\KsanHub\backups`。`ksan_home` はデータをまとめる場所（既定 `%USERPROFILE%\.ksanhub`）。
pub fn ksanhub_root(ksan_home: &Path) -> PathBuf {
    let hub = ksan_home.join("KsanHub");
    let configured = std::fs::read_to_string(hub.join("settings.json"))
        .ok()
        .and_then(|t| serde_json::from_str::<serde_json::Value>(t.trim_start_matches('\u{feff}')).ok())
        .and_then(|v| v.get("backupDir").and_then(|d| d.as_str()).map(|d| d.trim().to_string()))
        .filter(|d| !d.is_empty());
    match configured {
        Some(d) => PathBuf::from(d),
        None => hub.join("backups"),
    }
}

/// 置き場を指定していないときの置き場: KsanHub のバックアップの保存先の `kiln\app-backups`
/// （KsanHub の世代と一緒に保存先のドライブへ置かれ、KsanHub で保存先を変えると一緒に移る）。
pub fn ksanhub_app_root(ksan_home: &Path) -> PathBuf {
    ksanhub_root(ksan_home).join("kiln").join("app-backups")
}

/// 前の既定の置き場（`legacy`）にバックアップがあれば、`root` へ移す（同じ名前がすでにあるものは残す）。
/// 別のドライブなら写してから消す。すべて移せたら前の置き場を消す。
/// 新しい置き場を作れない（KsanHub の保存先のドライブがないなど）ときは、今回は前の置き場を返し、次にまた試す。
pub fn move_legacy_root(legacy: &Path, root: &Path) -> PathBuf {
    let Ok(entries) = std::fs::read_dir(legacy) else {
        return root.to_path_buf();
    };
    if std::fs::create_dir_all(root).is_err() {
        return legacy.to_path_buf();
    }
    for entry in entries.flatten() {
        let to = root.join(entry.file_name());
        if to.exists() {
            continue;
        }
        if std::fs::rename(entry.path(), &to).is_ok() {
            continue;
        }
        // 別のドライブ: 写せたら元を消す（写せなければ写しかけを消して元を残す）
        let from = entry.path();
        let copied = if from.is_dir() {
            copy_tree(&from, &to, true).is_ok()
        } else {
            std::fs::copy(&from, &to).is_ok()
        };
        if copied {
            let _ = if from.is_dir() { std::fs::remove_dir_all(&from) } else { std::fs::remove_file(&from) };
        } else {
            let _ = if to.is_dir() { std::fs::remove_dir_all(&to) } else { std::fs::remove_file(&to) };
        }
    }
    // 空になったら前の置き場を消す（中身が残っていれば消えない）
    let _ = std::fs::remove_dir(legacy);
    root.to_path_buf()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::store::NewImage;

    fn temp(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("kiln-backup-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn ksanhub_root_reads_backup_dir() {
        let home = temp("hubroot").join(".ksanhub");
        // 設定がなければ KsanHub の既定の場所
        assert_eq!(ksanhub_root(&home), home.join("KsanHub").join("backups"));
        let hub = home.join("KsanHub");
        std::fs::create_dir_all(&hub).unwrap();
        // PowerShell 時代の KsanHub が書いた BOM つきの設定も読む
        std::fs::write(hub.join("settings.json"), "\u{feff}{\"backupDir\": \"D:\\\\KsanBackup\"}").unwrap();
        assert_eq!(ksanhub_root(&home), PathBuf::from(r"D:\KsanBackup"));
        // 区切りは join に任せる（CI の Linux では「\」が区切りにならない）
        assert_eq!(ksanhub_app_root(&home), PathBuf::from(r"D:\KsanBackup").join("kiln").join("app-backups"));
        std::fs::write(hub.join("settings.json"), "{\"backupDir\": null}").unwrap();
        assert_eq!(ksanhub_root(&home), hub.join("backups"));
    }

    #[test]
    fn move_legacy_root_moves_backups() {
        let dir = temp("legacy");
        let legacy = dir.join("work").join("backups");
        let root = dir.join("hub").join("kiln").join("app-backups");
        std::fs::create_dir_all(legacy.join("kiln-backup-1")).unwrap();
        std::fs::write(legacy.join("kiln-backup-1").join(MANIFEST), "{}").unwrap();
        // 新しい置き場に同じ名前があれば、そちらを残す
        std::fs::create_dir_all(legacy.join("kiln-backup-2")).unwrap();
        std::fs::write(legacy.join("kiln-backup-2").join(MANIFEST), "old").unwrap();
        std::fs::create_dir_all(root.join("kiln-backup-2")).unwrap();
        std::fs::write(root.join("kiln-backup-2").join(MANIFEST), "new").unwrap();

        assert_eq!(move_legacy_root(&legacy, &root), root);
        assert!(root.join("kiln-backup-1").join(MANIFEST).is_file());
        assert_eq!(std::fs::read_to_string(root.join("kiln-backup-2").join(MANIFEST)).unwrap(), "new");
        assert!(!legacy.join("kiln-backup-1").exists());
        // 移せなかったもの（同じ名前）が残るので、前の置き場は消さない
        assert!(legacy.join("kiln-backup-2").exists());

        // 前の置き場がなければ、新しい置き場をそのまま使う
        let none = dir.join("none");
        assert_eq!(move_legacy_root(&none, &root), root);
    }

    fn add(store: &Store, path: &str) -> i64 {
        store
            .add_image(&NewImage {
                run_id: None,
                path,
                verdict: "fired",
                reasons: &[],
                seed: Some(1),
                positive: "1girl",
                negative: "",
                checkpoint: None,
                width: 8,
                height: 8,
                created_at: 1,
                tags: None,
                steps: None,
                cfg: None,
                sampler: None,
                scheduler: None,
                loras: &[],
                init_image: None,
            })
            .unwrap()
    }

    #[test]
    fn backs_up_and_restores_videos() {
        let a = temp("va");
        let videos_a = a.join("videos");
        std::fs::create_dir_all(videos_a.join("job-1")).unwrap();
        let clip_path = videos_a.join("job-1").join("1.mp4");
        std::fs::write(&clip_path, b"mp4!").unwrap();
        let store_a = Store::open(&a.join("kiln.db")).unwrap();
        store_a
            .add_clip(&crate::clips::NewClip {
                source_kind: "file".into(),
                path: clip_path.display().to_string(),
                tier: "trial".into(),
                verdict: crate::clips::SHAPED.into(),
                segments: 1,
                ..Default::default()
            })
            .unwrap();
        let backup = create(&store_a, &a.join("images"), &a.join("backups"), false, 1, "20261118-100000").unwrap();
        let m = add_videos(Path::new(&backup.dir), &videos_a, true).unwrap();
        assert!(m.includes_videos);
        assert_eq!(m.video_files, 1);
        assert_eq!(inspect(Path::new(&backup.dir)).unwrap().video_files, 1, "目録も書き直す");

        let b = temp("vb");
        let videos_b = b.join("videos");
        let mut store_b = Store::open(&b.join("kiln.db")).unwrap();
        restore(&mut store_b, &b.join("images"), &b.join("backups"), Path::new(&backup.dir), 2, "20261118-110000").unwrap();
        assert_eq!(restore_videos(&store_b, Path::new(&backup.dir), &videos_b, "20261118-110000").unwrap(), 1);
        let clips = store_b.clips(&crate::clips::ClipFilter::default()).unwrap();
        let expect = videos_b.join("restored-20261118-110000").join("job-1").join("1.mp4");
        assert_eq!(clips[0].path, expect.display().to_string());
        assert!(expect.is_file());
    }

    #[test]
    fn backs_up_and_restores_to_another_folder() {
        // 元の PC
        let a = temp("a");
        let images_a = a.join("images");
        std::fs::create_dir_all(images_a.join("run-1")).unwrap();
        std::fs::write(images_a.join("run-1").join("0001-fired.png"), b"png!").unwrap();
        let store_a = Store::open(&a.join("kiln.db")).unwrap();
        let mut s = store_a.settings().unwrap();
        s.default_target = 9;
        store_a.save_settings(&s).unwrap();
        let path = images_a
            .join("run-1")
            .join("0001-fired.png")
            .display()
            .to_string();
        add(&store_a, &path);

        let backup = create(
            &store_a,
            &images_a,
            &a.join("backups"),
            true,
            100,
            "20261107-140000",
        )
        .unwrap();
        assert_eq!(
            (backup.manifest.image_count, backup.manifest.image_files),
            (1, 1)
        );
        assert!(matches!(
            create(
                &store_a,
                &images_a,
                &a.join("backups"),
                true,
                100,
                "20261107-140000"
            ),
            Err(BackupError::Exists(_))
        ));
        assert_eq!(list(&a.join("backups")).len(), 1);

        // 別の PC（別のフォルダ）に復元する
        let b = temp("b");
        let images_b = b.join("images");
        std::fs::create_dir_all(&images_b).unwrap();
        let mut store_b = Store::open(&b.join("kiln.db")).unwrap();
        let before = add(&store_b, "/old/only-on-b.png");
        let r = restore(
            &mut store_b,
            &images_b,
            &b.join("backups"),
            Path::new(&backup.dir),
            200,
            "20261107-150000",
        )
        .unwrap();
        assert_eq!(r.images_copied, 1);
        assert_eq!(r.paths_rebased, 1);
        assert_eq!(store_b.settings().unwrap().default_target, 9, "設定も戻る");
        let img = store_b
            .list_images(crate::store::ImageFilter::All, 10, 0)
            .unwrap();
        assert_eq!(img.len(), 1, "復元前の画像の記録は置き換わる");
        assert_eq!(
            img[0].path,
            images_b
                .join("restored-20261107-150000")
                .join("run-1")
                .join("0001-fired.png")
                .display()
                .to_string()
        );
        assert!(std::path::Path::new(&img[0].path).is_file());
        // 復元前の状態は自動バックアップに残っている
        let safety = inspect(Path::new(&r.safety_backup)).unwrap();
        assert_eq!((safety.image_count, safety.includes_images), (1, false));
        assert!(before > 0);

        // 後片付け（Windows では開いたままの DB を消せないので、消せなくても失敗にしない）
        for d in [a, b] {
            let _ = std::fs::remove_dir_all(d);
        }
    }

    #[test]
    fn moves_trees_without_overwriting() {
        let d = temp("move");
        let src = d.join("old");
        let dst = d.join("new");
        std::fs::create_dir_all(src.join("run-1")).unwrap();
        std::fs::create_dir_all(dst.join("run-1")).unwrap();
        std::fs::write(src.join("run-1").join("a.png"), b"a").unwrap();
        std::fs::write(src.join("run-1").join("b.png"), b"old b").unwrap();
        std::fs::write(dst.join("run-1").join("b.png"), b"new b").unwrap();
        let (moved, skipped) = move_tree(&src, &dst).unwrap();
        assert_eq!(moved, 1);
        assert_eq!(skipped, vec![src.join("run-1").join("b.png")]);
        assert_eq!(
            std::fs::read(dst.join("run-1").join("b.png")).unwrap(),
            b"new b",
            "上書きしない"
        );
        assert!(dst.join("run-1").join("a.png").is_file());
        assert!(
            src.join("run-1").join("b.png").is_file(),
            "移せなかったものは元に残る"
        );
        std::fs::remove_dir_all(d).unwrap();
    }

    #[test]
    fn a_copy_that_fails_leaves_no_half_written_file() {
        let d = temp("half");
        std::fs::create_dir_all(d.join("dst")).unwrap();
        let to = d.join("dst").join("a.png");
        assert!(copy_whole(&d.join("ない.png"), &to).is_err());
        assert_eq!(std::fs::read_dir(d.join("dst")).unwrap().count(), 0);
        std::fs::write(d.join("a.png"), b"abc").unwrap();
        assert_eq!(copy_whole(&d.join("a.png"), &to).unwrap(), 3);
        assert_eq!(std::fs::read_dir(d.join("dst")).unwrap().count(), 1, "仮の名前は残らない");
        std::fs::remove_dir_all(d).unwrap();
    }

    #[test]
    fn rejects_folders_that_are_not_backups() {
        let d = temp("bad");
        assert!(matches!(inspect(&d), Err(BackupError::NotBackup(_))));
        std::fs::write(d.join(MANIFEST), r#"{"app":"kiln","schemaVersion":999,"createdAt":0,"imagesDir":"","includesImages":false,"imageCount":0,"imageFiles":0,"bytes":0}"#).unwrap();
        std::fs::write(d.join(DB_FILE), b"").unwrap();
        assert!(matches!(inspect(&d), Err(BackupError::TooNew(999))));
        std::fs::remove_dir_all(d).unwrap();
    }
}
