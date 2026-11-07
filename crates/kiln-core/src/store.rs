//! 保存（SQLite 1ファイル）。画像そのものはファイルとして置き、DB にはパスと判定・設定を持つ。

use rusqlite::{Connection, OptionalExtension, params};
use serde::{Deserialize, Serialize};
use thiserror::Error;

#[derive(Debug, Error)]
pub enum StoreError {
    #[error("データベースの操作に失敗しました: {0}")]
    Sql(#[from] rusqlite::Error),
}

pub type Result<T> = std::result::Result<T, StoreError>;

const SCHEMA_VERSION: i64 = 1;

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ImageRecord {
    pub id: i64,
    pub run_id: Option<i64>,
    pub path: String,
    /// fired（焼き上がり）/ cracked（ひび割れ）/ bisque（素焼き）
    pub verdict: String,
    pub reasons: Vec<String>,
    pub seed: Option<u64>,
    pub positive: String,
    pub negative: String,
    pub checkpoint: Option<String>,
    pub width: u32,
    pub height: u32,
    pub rating: u8,
    pub created_at: i64,
}

#[derive(Debug, Clone, PartialEq)]
pub struct NewImage<'a> {
    pub run_id: Option<i64>,
    pub path: &'a str,
    pub verdict: &'a str,
    pub reasons: &'a [String],
    pub seed: Option<u64>,
    pub positive: &'a str,
    pub negative: &'a str,
    pub checkpoint: Option<&'a str>,
    pub width: u32,
    pub height: u32,
    pub created_at: i64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ImageFilter {
    All,
    Fired,
    Rejected,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Counts {
    pub fired: u32,
    pub cracked: u32,
    pub bisque: u32,
}

pub struct Store {
    conn: Connection,
}

impl Store {
    pub fn open(path: &std::path::Path) -> Result<Self> {
        let s = Self { conn: Connection::open(path)? };
        s.migrate()?;
        Ok(s)
    }

    pub fn open_in_memory() -> Result<Self> {
        let s = Self { conn: Connection::open_in_memory()? };
        s.migrate()?;
        Ok(s)
    }

    fn migrate(&self) -> Result<()> {
        let version: i64 = self.conn.query_row("PRAGMA user_version", [], |r| r.get(0))?;
        if version < 1 {
            self.conn.execute_batch(
                "BEGIN;
                 CREATE TABLE runs (
                   id INTEGER PRIMARY KEY,
                   prompt TEXT NOT NULL,
                   target INTEGER NOT NULL,
                   max_attempts INTEGER NOT NULL,
                   status TEXT NOT NULL DEFAULT 'running',
                   fired INTEGER NOT NULL DEFAULT 0,
                   cracked INTEGER NOT NULL DEFAULT 0,
                   bisque INTEGER NOT NULL DEFAULT 0,
                   created_at INTEGER NOT NULL,
                   finished_at INTEGER
                 );
                 CREATE TABLE images (
                   id INTEGER PRIMARY KEY,
                   run_id INTEGER REFERENCES runs(id),
                   path TEXT NOT NULL UNIQUE,
                   verdict TEXT NOT NULL,
                   reasons TEXT NOT NULL DEFAULT '[]',
                   seed INTEGER,
                   positive TEXT NOT NULL DEFAULT '',
                   negative TEXT NOT NULL DEFAULT '',
                   checkpoint TEXT,
                   width INTEGER NOT NULL DEFAULT 0,
                   height INTEGER NOT NULL DEFAULT 0,
                   rating INTEGER NOT NULL DEFAULT 0,
                   created_at INTEGER NOT NULL
                 );
                 CREATE INDEX images_verdict ON images(verdict, created_at);
                 COMMIT;",
            )?;
        }
        self.conn.pragma_update(None, "user_version", SCHEMA_VERSION)?;
        Ok(())
    }

    pub fn create_run(&self, prompt: &str, target: u32, max_attempts: u32, now: i64) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO runs (prompt, target, max_attempts, created_at) VALUES (?1, ?2, ?3, ?4)",
            params![prompt, target, max_attempts, now],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    pub fn finish_run(&self, id: i64, status: &str, c: Counts, now: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE runs SET status = ?2, fired = ?3, cracked = ?4, bisque = ?5, finished_at = ?6 WHERE id = ?1",
            params![id, status, c.fired, c.cracked, c.bisque, now],
        )?;
        Ok(())
    }

    pub fn add_image(&self, img: &NewImage) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO images (run_id, path, verdict, reasons, seed, positive, negative, checkpoint, width, height, created_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11)",
            params![
                img.run_id,
                img.path,
                img.verdict,
                serde_json::to_string(img.reasons).unwrap_or_else(|_| "[]".into()),
                img.seed.map(|s| s as i64),
                img.positive,
                img.negative,
                img.checkpoint,
                img.width,
                img.height,
                img.created_at
            ],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    pub fn list_images(&self, filter: ImageFilter, limit: u32, offset: u32) -> Result<Vec<ImageRecord>> {
        let cond = match filter {
            ImageFilter::All => "1",
            ImageFilter::Fired => "verdict = 'fired'",
            ImageFilter::Rejected => "verdict IN ('cracked', 'bisque')",
        };
        let sql = format!(
            "SELECT id, run_id, path, verdict, reasons, seed, positive, negative, checkpoint, width, height, rating, created_at
             FROM images WHERE {cond} ORDER BY created_at DESC, id DESC LIMIT ?1 OFFSET ?2"
        );
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map(params![limit, offset], |r| {
            let reasons: String = r.get(4)?;
            let seed: Option<i64> = r.get(5)?;
            Ok(ImageRecord {
                id: r.get(0)?,
                run_id: r.get(1)?,
                path: r.get(2)?,
                verdict: r.get(3)?,
                reasons: serde_json::from_str(&reasons).unwrap_or_default(),
                seed: seed.map(|s| s as u64),
                positive: r.get(6)?,
                negative: r.get(7)?,
                checkpoint: r.get(8)?,
                width: r.get(9)?,
                height: r.get(10)?,
                rating: r.get(11)?,
                created_at: r.get(12)?,
            })
        })?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    pub fn counts(&self) -> Result<Counts> {
        let count = |v: &str| -> Result<u32> {
            Ok(self.conn.query_row("SELECT COUNT(*) FROM images WHERE verdict = ?1", [v], |r| r.get(0))?)
        };
        Ok(Counts { fired: count("fired")?, cracked: count("cracked")?, bisque: count("bisque")? })
    }

    /// ★評価（0〜5）を付ける。存在しない画像なら false。
    pub fn set_rating(&self, id: i64, rating: u8) -> Result<bool> {
        Ok(self.conn.execute("UPDATE images SET rating = ?2 WHERE id = ?1", params![id, rating.min(5)])? == 1)
    }

    /// 棄却を採用に戻す（または逆）。誤判定の訂正は将来の学習データになる。
    pub fn set_verdict(&self, id: i64, verdict: &str) -> Result<bool> {
        Ok(self.conn.execute("UPDATE images SET verdict = ?2 WHERE id = ?1", params![id, verdict])? == 1)
    }

    pub fn run_status(&self, id: i64) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row("SELECT status FROM runs WHERE id = ?1", [id], |r| r.get(0))
            .optional()?)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn img<'a>(path: &'a str, verdict: &'a str, reasons: &'a [String], at: i64) -> NewImage<'a> {
        NewImage {
            run_id: None,
            path,
            verdict,
            reasons,
            seed: Some(9_007_199_254_740_000),
            positive: "1girl",
            negative: "lowres",
            checkpoint: Some("a.safetensors"),
            width: 832,
            height: 1216,
            created_at: at,
        }
    }

    #[test]
    fn stores_and_lists_images_by_verdict() {
        let s = Store::open_in_memory().unwrap();
        let none: Vec<String> = vec![];
        let why = vec!["破綻スコア 0.60（上限 0.40）".to_string()];
        s.add_image(&img("a.png", "fired", &none, 1)).unwrap();
        s.add_image(&img("b.png", "cracked", &why, 2)).unwrap();
        s.add_image(&img("c.png", "bisque", &none, 3)).unwrap();

        let fired = s.list_images(ImageFilter::Fired, 50, 0).unwrap();
        assert_eq!(fired.len(), 1);
        assert_eq!(fired[0].seed, Some(9_007_199_254_740_000));

        let rejected = s.list_images(ImageFilter::Rejected, 50, 0).unwrap();
        assert_eq!(rejected.iter().map(|r| r.path.as_str()).collect::<Vec<_>>(), vec!["c.png", "b.png"]);
        assert_eq!(rejected[1].reasons, why);

        assert_eq!(s.counts().unwrap(), Counts { fired: 1, cracked: 1, bisque: 1 });
        assert_eq!(s.list_images(ImageFilter::All, 2, 1).unwrap().len(), 2);
    }

    #[test]
    fn rating_and_verdict_can_be_corrected() {
        let s = Store::open_in_memory().unwrap();
        let id = s.add_image(&img("a.png", "bisque", &[], 1)).unwrap();
        assert!(s.set_rating(id, 9).unwrap());
        assert!(s.set_verdict(id, "fired").unwrap());
        let r = &s.list_images(ImageFilter::Fired, 10, 0).unwrap()[0];
        assert_eq!((r.rating, r.verdict.as_str()), (5, "fired"));
        assert!(!s.set_rating(999, 3).unwrap());
    }

    #[test]
    fn runs_are_recorded() {
        let s = Store::open_in_memory().unwrap();
        let id = s.create_run("1girl", 10, 50, 100).unwrap();
        assert_eq!(s.run_status(id).unwrap().as_deref(), Some("running"));
        s.finish_run(id, "done", Counts { fired: 10, cracked: 3, bisque: 2 }, 200).unwrap();
        assert_eq!(s.run_status(id).unwrap().as_deref(), Some("done"));
        assert_eq!(s.run_status(999).unwrap(), None);
    }

    #[test]
    fn duplicate_paths_are_rejected_and_reopen_keeps_data() {
        let dir = std::env::temp_dir().join(format!("kiln-store-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("kiln.db");
        {
            let s = Store::open(&path).unwrap();
            s.add_image(&img("a.png", "fired", &[], 1)).unwrap();
            assert!(s.add_image(&img("a.png", "fired", &[], 2)).is_err());
        }
        let s = Store::open(&path).unwrap();
        assert_eq!(s.counts().unwrap().fired, 1);
        std::fs::remove_dir_all(&dir).ok();
    }
}
