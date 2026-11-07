//! ディスクの使い方の集計。

use std::path::Path;

use serde::{Deserialize, Serialize};

/// ファイル数と合計の大きさ。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct Bucket {
    pub files: u64,
    pub bytes: u64,
}

impl Bucket {
    pub fn add_file(&mut self, path: &Path) {
        if let Ok(m) = std::fs::metadata(path) {
            if m.is_file() {
                self.files += 1;
                self.bytes += m.len();
            }
        }
    }
}

/// フォルダの中身（サブフォルダも）の合計。シンボリックリンクはたどらない。なければ 0。
pub fn dir_size(dir: &Path) -> Bucket {
    let mut b = Bucket::default();
    let Ok(rd) = std::fs::read_dir(dir) else {
        return b;
    };
    for entry in rd.flatten() {
        let Ok(kind) = entry.file_type() else {
            continue;
        };
        if kind.is_dir() {
            let sub = dir_size(&entry.path());
            b.files += sub.files;
            b.bytes += sub.bytes;
        } else if kind.is_file() {
            if let Ok(m) = entry.metadata() {
                b.files += 1;
                b.bytes += m.len();
            }
        }
    }
    b
}

/// `paths` のうち存在するファイルの合計。
pub fn files_size<'a>(paths: impl IntoIterator<Item = &'a str>) -> Bucket {
    let mut b = Bucket::default();
    for p in paths {
        b.add_file(Path::new(p));
    }
    b
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sums_files_and_folders() {
        let d = std::env::temp_dir().join(format!("kiln-disk-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(d.join("a").join("b")).unwrap();
        std::fs::write(d.join("x.png"), vec![0u8; 10]).unwrap();
        std::fs::write(d.join("a").join("b").join("y.png"), vec![0u8; 5]).unwrap();
        assert_eq!(
            dir_size(&d),
            Bucket {
                files: 2,
                bytes: 15
            }
        );
        assert_eq!(dir_size(&d.join("none")), Bucket::default());
        let x = d.join("x.png").display().to_string();
        assert_eq!(
            files_size([x.as_str(), "/no/such/file.png"]),
            Bucket {
                files: 1,
                bytes: 10
            }
        );
        std::fs::remove_dir_all(d).unwrap();
    }
}
