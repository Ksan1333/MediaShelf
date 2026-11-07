//! バックアップと復元。
//!
//! バックアップは1つのフォルダ（`kiln-backup-日時`）にまとめる。
//! - `kiln.db`: 設定・レシピ帳・判定の記録など（API トークンは OS の資格情報ストアにあり、含まれない）
//! - `images/`: 焼いた画像（任意。量が多いと大きくなる）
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

#[derive(Debug, Error)]
pub enum BackupError {
    #[error(transparent)]
    Store(#[from] StoreError),
    #[error("ファイルを読み書きできません: {0}")]
    Io(#[from] std::io::Error),
    #[error("Kiln のバックアップではありません（{0}）")]
    NotBackup(String),
    #[error(
        "新しい版の Kiln で作ったバックアップです（形式 {0}）。Kiln を更新してから復元してください"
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
            bytes += std::fs::copy(entry.path(), &to)?;
            files += 1;
        }
    }
    Ok((files, bytes))
}

/// `src` の中身を `dst` へ移す（サブフォルダも）。同じドライブなら名前の付け替え、違えば写してから消す。
/// `dst` に同じ名前があるものは移さずに残し、その一覧を返す。空になったフォルダは消す。
pub fn move_tree(src: &Path, dst: &Path) -> std::io::Result<(u32, Vec<PathBuf>)> {
    let mut moved = 0;
    let mut skipped = Vec::new();
    if !src.is_dir() {
        return Ok((0, skipped));
    }
    std::fs::create_dir_all(dst)?;
    for entry in std::fs::read_dir(src)? {
        let entry = entry?;
        let kind = entry.file_type()?;
        let to = dst.join(entry.file_name());
        if kind.is_dir() {
            let (m, s) = move_tree(&entry.path(), &to)?;
            moved += m;
            skipped.extend(s);
        } else if kind.is_file() {
            if to.exists() {
                skipped.push(entry.path());
                continue;
            }
            if std::fs::rename(entry.path(), &to).is_err() {
                std::fs::copy(entry.path(), &to)?;
                std::fs::remove_file(entry.path())?;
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

/// 既定のバックアップ置き場。
pub fn default_root(data_dir: &Path) -> PathBuf {
    data_dir.join("backups")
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
            })
            .unwrap()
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

        for d in [a, b] {
            std::fs::remove_dir_all(d).unwrap();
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
    fn rejects_folders_that_are_not_backups() {
        let d = temp("bad");
        assert!(matches!(inspect(&d), Err(BackupError::NotBackup(_))));
        std::fs::write(d.join(MANIFEST), r#"{"app":"kiln","schemaVersion":999,"createdAt":0,"imagesDir":"","includesImages":false,"imageCount":0,"imageFiles":0,"bytes":0}"#).unwrap();
        std::fs::write(d.join(DB_FILE), b"").unwrap();
        assert!(matches!(inspect(&d), Err(BackupError::TooNew(999))));
        std::fs::remove_dir_all(d).unwrap();
    }
}
