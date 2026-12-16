//! ろくろの記録（`rokuro_jobs`・`clips` の表）。
//!
//! - `rokuro_jobs`: キューから始めたろくろの仕事 1 つ（画像いくつかと本数）。状態は running・done・gave_up・cancelled・error
//! - `clips`: 挽いた動画 1 本。判定は shaped（挽き上がり）・slumped（へたり）・failed（失敗。メモリ不足など）

use rusqlite::{OptionalExtension, params};
use serde::{Deserialize, Serialize};

use crate::store::{Result, Store};

/// 挽き上がり
pub const SHAPED: &str = "shaped";
/// へたり
pub const SLUMPED: &str = "slumped";
/// 失敗（メモリ不足など。動画はない）
pub const FAILED: &str = "failed";

/// 足す動画 1 本。
#[derive(Debug, Clone, Default, PartialEq)]
pub struct NewClip {
    pub job_id: Option<i64>,
    /// image（窯出しの画像）・ref（作例）・file（手持ちのファイル）・clip（続き）・join（つないだもの）
    pub source_kind: String,
    pub source_id: Option<i64>,
    pub source_path: Option<String>,
    pub parent_clip_id: Option<i64>,
    pub path: String,
    pub thumb_path: Option<String>,
    pub last_frame_path: Option<String>,
    pub width: u32,
    pub height: u32,
    pub frames: u32,
    pub fps: u32,
    pub tier: String,
    pub model: Option<String>,
    pub motion: String,
    pub negative: Option<String>,
    pub seed: Option<u64>,
    pub steps: Option<u32>,
    pub cfg: Option<f32>,
    pub fast: bool,
    /// つないだ本数（ふつうは 1。続きをつなぐと前の本数＋1）
    pub segments: u32,
    pub verdict: String,
    pub reasons: Vec<String>,
    /// 判定の数値（JSON）
    pub metrics: Option<String>,
    pub elapsed_ms: Option<i64>,
    pub created_at: i64,
}

/// 記録された動画 1 本（画面に渡す）。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Clip {
    pub id: i64,
    pub job_id: Option<i64>,
    pub source_kind: String,
    pub source_id: Option<i64>,
    pub source_path: Option<String>,
    pub parent_clip_id: Option<i64>,
    pub path: String,
    pub thumb_path: Option<String>,
    pub last_frame_path: Option<String>,
    pub width: u32,
    pub height: u32,
    pub frames: u32,
    pub fps: u32,
    pub tier: String,
    pub model: Option<String>,
    pub motion: String,
    pub negative: Option<String>,
    pub seed: Option<i64>,
    pub steps: Option<u32>,
    pub cfg: Option<f64>,
    pub fast: bool,
    pub segments: u32,
    pub verdict: String,
    pub reasons: Vec<String>,
    pub metrics: Option<String>,
    /// 最初の判定（手で直す前）
    pub gate_verdict: String,
    pub adopted: bool,
    pub rating: u8,
    pub elapsed_ms: Option<i64>,
    pub created_at: i64,
}

/// ろくろの仕事 1 つ。
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct RokuroJob {
    pub id: i64,
    pub label: String,
    pub status: String,
    pub shaped: u32,
    pub slumped: u32,
    pub failed: u32,
    pub message: Option<String>,
    pub created_at: i64,
    pub finished_at: Option<i64>,
}

/// 動画の一覧の絞り込み。
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub struct ClipFilter {
    /// shaped・slumped・failed・adopted（採用だけ）。None ならへたり・失敗以外
    pub verdict: Option<String>,
    /// この画像（source_kind = image）から挽いたものだけ
    pub image_id: Option<i64>,
    pub job_id: Option<i64>,
    pub limit: Option<u32>,
}

const CLIP_COLS: &str = "id, job_id, source_kind, source_id, source_path, parent_clip_id, path, thumb_path, last_frame_path,
    width, height, frames, fps, tier, model, motion, negative, seed, steps, cfg, fast, segments,
    verdict, reasons, metrics, gate_verdict, adopted, rating, elapsed_ms, created_at";

fn map_clip(r: &rusqlite::Row) -> rusqlite::Result<Clip> {
    let reasons: String = r.get(23)?;
    let rating: i64 = r.get(27)?;
    Ok(Clip {
        id: r.get(0)?,
        job_id: r.get(1)?,
        source_kind: r.get(2)?,
        source_id: r.get(3)?,
        source_path: r.get(4)?,
        parent_clip_id: r.get(5)?,
        path: r.get(6)?,
        thumb_path: r.get(7)?,
        last_frame_path: r.get(8)?,
        width: r.get(9)?,
        height: r.get(10)?,
        frames: r.get(11)?,
        fps: r.get(12)?,
        tier: r.get(13)?,
        model: r.get(14)?,
        motion: r.get(15)?,
        negative: r.get(16)?,
        seed: r.get(17)?,
        steps: r.get(18)?,
        cfg: r.get(19)?,
        fast: r.get::<_, i64>(20)? != 0,
        segments: r.get(21)?,
        verdict: r.get(22)?,
        reasons: serde_json::from_str(&reasons).unwrap_or_default(),
        metrics: r.get(24)?,
        gate_verdict: r.get(25)?,
        adopted: r.get::<_, i64>(26)? != 0,
        rating: rating.clamp(0, 5) as u8,
        elapsed_ms: r.get(28)?,
        created_at: r.get(29)?,
    })
}

impl Store {
    // ---- ろくろの仕事 ----

    pub fn create_rokuro_job(&self, label: &str, request: &str, now: i64) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO rokuro_jobs (label, request, created_at) VALUES (?1, ?2, ?3)",
            params![label, request, now],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    pub fn rokuro_job_status(&self, id: i64) -> Result<Option<String>> {
        Ok(self
            .conn
            .query_row("SELECT status FROM rokuro_jobs WHERE id = ?1", [id], |r| r.get(0))
            .optional()?)
    }

    /// 仕事を終える。数は clips から数え直す。
    pub fn finish_rokuro_job(&self, id: i64, status: &str, message: Option<&str>, now: i64) -> Result<()> {
        self.conn.execute(
            "UPDATE rokuro_jobs SET status = ?2, message = ?3, finished_at = ?4,
               shaped = (SELECT COUNT(*) FROM clips WHERE job_id = ?1 AND verdict = 'shaped' AND source_kind != 'join'),
               slumped = (SELECT COUNT(*) FROM clips WHERE job_id = ?1 AND verdict = 'slumped'),
               failed = (SELECT COUNT(*) FROM clips WHERE job_id = ?1 AND verdict = 'failed')
             WHERE id = ?1",
            params![id, status, message, now],
        )?;
        Ok(())
    }

    pub fn rokuro_job(&self, id: i64) -> Result<Option<RokuroJob>> {
        Ok(self
            .conn
            .query_row(
                "SELECT id, label, status, shaped, slumped, failed, message, created_at, finished_at FROM rokuro_jobs WHERE id = ?1",
                [id],
                |r| {
                    Ok(RokuroJob {
                        id: r.get(0)?,
                        label: r.get(1)?,
                        status: r.get(2)?,
                        shaped: r.get(3)?,
                        slumped: r.get(4)?,
                        failed: r.get(5)?,
                        message: r.get(6)?,
                        created_at: r.get(7)?,
                        finished_at: r.get(8)?,
                    })
                },
            )
            .optional()?)
    }

    /// 前回の終了時に挽いている途中のまま残った仕事を「中断」にする（起動時に呼ぶ）。
    pub fn close_stale_rokuro_jobs(&self, now: i64) -> Result<usize> {
        Ok(self.conn.execute(
            "UPDATE rokuro_jobs SET status = 'cancelled', message = 'Kiln の終了で中断しました', finished_at = ?1 WHERE status = 'running'",
            [now],
        )?)
    }

    /// 焼成の焼き上がり（ファイルが残っているもの）: (id, ファイル, 正のプロンプト)。焼成の後に自動でろくろに掛けるときに使う。
    pub fn fired_images_of_run(&self, run_id: i64) -> Result<Vec<(i64, String, String)>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, path, positive FROM images WHERE run_id = ?1 AND verdict = 'fired' AND file_deleted = 0 ORDER BY id",
        )?;
        let rows = stmt.query_map([run_id], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)))?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 動画のパスの頭を付け替える（作業フォルダを移した・復元したとき）。
    pub fn rebase_clip_paths(&self, old_prefix: &str, new_prefix: &str) -> Result<usize> {
        if old_prefix.is_empty() || old_prefix == new_prefix {
            return Ok(0);
        }
        let mut n = 0;
        for column in ["path", "thumb_path", "last_frame_path", "source_path"] {
            n += self.conn.execute(
                &format!(
                    "UPDATE clips SET {column} = ?2 || substr({column}, length(?1) + 1)
                     WHERE {column} IS NOT NULL AND substr({column}, 1, length(?1)) = ?1"
                ),
                params![old_prefix, new_prefix],
            )?;
        }
        Ok(n)
    }

    // ---- 動画 ----

    pub fn add_clip(&self, c: &NewClip) -> Result<i64> {
        self.conn.execute(
            "INSERT INTO clips (job_id, source_kind, source_id, source_path, parent_clip_id, path, thumb_path, last_frame_path,
                width, height, frames, fps, tier, model, motion, negative, seed, steps, cfg, fast, segments,
                verdict, reasons, metrics, gate_verdict, elapsed_ms, created_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12, ?13, ?14, ?15, ?16, ?17, ?18, ?19, ?20, ?21, ?22, ?23, ?24, ?22, ?25, ?26)",
            params![
                c.job_id,
                c.source_kind,
                c.source_id,
                c.source_path,
                c.parent_clip_id,
                c.path,
                c.thumb_path,
                c.last_frame_path,
                c.width,
                c.height,
                c.frames,
                c.fps,
                c.tier,
                c.model,
                c.motion,
                c.negative,
                c.seed.map(|s| s as i64),
                c.steps,
                c.cfg.map(f64::from),
                c.fast as i64,
                c.segments.max(1),
                c.verdict,
                serde_json::to_string(&c.reasons).unwrap_or_else(|_| "[]".into()),
                c.metrics,
                c.elapsed_ms,
                c.created_at,
            ],
        )?;
        Ok(self.conn.last_insert_rowid())
    }

    pub fn clip(&self, id: i64) -> Result<Option<Clip>> {
        Ok(self
            .conn
            .query_row(&format!("SELECT {CLIP_COLS} FROM clips WHERE id = ?1"), [id], map_clip)
            .optional()?)
    }

    /// 新しい順。ファイルを消したもの・失敗（動画がない）は、失敗を選んだときだけ出す。
    pub fn clips(&self, f: &ClipFilter) -> Result<Vec<Clip>> {
        let mut sql = format!("SELECT {CLIP_COLS} FROM clips WHERE file_deleted = 0");
        let mut args: Vec<rusqlite::types::Value> = Vec::new();
        match f.verdict.as_deref() {
            Some("adopted") => sql.push_str(" AND adopted = 1"),
            Some(v) => {
                sql.push_str(" AND verdict = ?");
                args.push(v.to_string().into());
            }
            None => sql.push_str(" AND verdict = 'shaped'"),
        }
        if let Some(id) = f.image_id {
            sql.push_str(" AND source_kind = 'image' AND source_id = ?");
            args.push(id.into());
        }
        if let Some(id) = f.job_id {
            sql.push_str(" AND job_id = ?");
            args.push(id.into());
        }
        sql.push_str(" ORDER BY id DESC LIMIT ?");
        args.push(i64::from(f.limit.unwrap_or(500)).into());
        let mut stmt = self.conn.prepare(&sql)?;
        let rows = stmt.query_map(rusqlite::params_from_iter(args), map_clip)?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 数（挽き上がり・へたり・採用・失敗）。
    pub fn clip_counts(&self) -> Result<(u32, u32, u32, u32)> {
        Ok(self.conn.query_row(
            "SELECT COALESCE(SUM(verdict = 'shaped'), 0), COALESCE(SUM(verdict = 'slumped'), 0),
                    COALESCE(SUM(adopted = 1), 0), COALESCE(SUM(verdict = 'failed'), 0)
             FROM clips WHERE file_deleted = 0",
            [],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)),
        )?)
    }

    /// 画像ごとの動画の本数（失敗・消したものは数えない）。
    pub fn clip_counts_by_image(&self, ids: &[i64]) -> Result<Vec<(i64, u32)>> {
        let mut out = Vec::new();
        let mut stmt = self.conn.prepare(
            "SELECT COUNT(*) FROM clips WHERE source_kind = 'image' AND source_id = ?1 AND file_deleted = 0 AND verdict != 'failed'",
        )?;
        for &id in ids {
            let n: u32 = stmt.query_row([id], |r| r.get(0))?;
            if n > 0 {
                out.push((id, n));
            }
        }
        Ok(out)
    }

    /// 手で判定を変える（挽き上がり ⇔ へたり）。最初の判定（gate_verdict）は残す。外すと採用も外す。
    pub fn set_clip_verdict(&self, id: i64, verdict: &str) -> Result<()> {
        self.conn.execute(
            "UPDATE clips SET verdict = ?2, adopted = CASE WHEN ?2 = 'slumped' THEN 0 ELSE adopted END WHERE id = ?1 AND verdict != 'failed'",
            params![id, verdict],
        )?;
        Ok(())
    }

    /// 採用する・外す。採用したものはへたりでも挽き上がりにする。
    pub fn set_clip_adopted(&self, id: i64, adopted: bool) -> Result<()> {
        self.conn.execute(
            "UPDATE clips SET adopted = ?2, verdict = CASE WHEN ?2 = 1 THEN 'shaped' ELSE verdict END WHERE id = ?1 AND verdict != 'failed'",
            params![id, adopted as i64],
        )?;
        Ok(())
    }

    pub fn set_clip_rating(&self, id: i64, rating: u8) -> Result<()> {
        self.conn.execute(
            "UPDATE clips SET rating = ?2 WHERE id = ?1",
            params![id, rating.min(5)],
        )?;
        Ok(())
    }

    /// ファイルを消した印を付ける（判定の記録は、しきい値の見直しのために残す）。
    pub fn mark_clips_deleted(&self, ids: &[i64]) -> Result<usize> {
        let mut n = 0;
        for id in ids {
            n += self.conn.execute("UPDATE clips SET file_deleted = 1 WHERE id = ?1", [id])?;
        }
        Ok(n)
    }

    /// へたりの動画（ファイルが残っているもの）: (id, 動画, サムネイル, 最後のコマ)
    pub fn slumped_clip_files(&self) -> Result<Vec<(i64, String, Option<String>, Option<String>)>> {
        let mut stmt = self.conn.prepare(
            "SELECT id, path, thumb_path, last_frame_path FROM clips WHERE verdict = 'slumped' AND file_deleted = 0 AND adopted = 0 AND rating = 0",
        )?;
        let rows = stmt.query_map([], |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?)))?;
        Ok(rows.collect::<std::result::Result<_, _>>()?)
    }

    /// 1 本にかかった時間の目安（同じ段・大きさ・長さ・速く挽くの、新しい 5 本の平均。ミリ秒）。覚えていなければ None。
    pub fn clip_time_estimate(&self, tier: &str, width: u32, height: u32, frames: u32, fast: bool) -> Result<Option<i64>> {
        let v: Option<f64> = self.conn.query_row(
            "SELECT AVG(elapsed_ms) FROM (SELECT elapsed_ms FROM clips
               WHERE tier = ?1 AND width * height = ?2 * ?3 AND frames = ?4 AND fast = ?5 AND elapsed_ms IS NOT NULL
                 AND source_kind != 'join' AND verdict != 'failed'
               ORDER BY id DESC LIMIT 5)",
            params![tier, width, height, frames, fast as i64],
            |r| r.get(0),
        )?;
        Ok(v.map(|ms| ms.round() as i64))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn clip(job: i64, verdict: &str, image: Option<i64>, elapsed: i64) -> NewClip {
        NewClip {
            job_id: Some(job),
            source_kind: "image".into(),
            source_id: image,
            path: format!("videos/{job}/1.mp4"),
            width: 1280,
            height: 704,
            frames: 121,
            fps: 24,
            tier: "standard".into(),
            motion: "the camera pushes in".into(),
            verdict: verdict.into(),
            reasons: if verdict == SLUMPED { vec!["ほとんど動いていない".into()] } else { vec![] },
            elapsed_ms: Some(elapsed),
            segments: 1,
            created_at: 1,
            ..Default::default()
        }
    }

    #[test]
    fn records_jobs_and_clips() {
        let s = Store::open_in_memory().unwrap();
        let job = s.create_rokuro_job("ろくろ 1 枚", "{}", 10).unwrap();
        assert_eq!(s.rokuro_job_status(job).unwrap().as_deref(), Some("running"));
        let a = s.add_clip(&clip(job, SHAPED, Some(5), 60_000)).unwrap();
        let b = s.add_clip(&clip(job, SLUMPED, Some(5), 80_000)).unwrap();
        s.add_clip(&clip(job, FAILED, Some(6), 1_000)).unwrap();
        s.finish_rokuro_job(job, "done", None, 20).unwrap();
        let j = s.rokuro_job(job).unwrap().unwrap();
        assert_eq!((j.status.as_str(), j.shaped, j.slumped, j.failed), ("done", 1, 1, 1));

        // 既定の一覧は挽き上がりだけ
        let list = s.clips(&ClipFilter::default()).unwrap();
        assert_eq!(list.iter().map(|c| c.id).collect::<Vec<_>>(), vec![a]);
        assert_eq!(s.clips(&ClipFilter { verdict: Some(SLUMPED.into()), ..Default::default() }).unwrap()[0].reasons, vec!["ほとんど動いていない"]);
        assert_eq!(s.clip_counts_by_image(&[5, 6, 7]).unwrap(), vec![(5, 2)]);

        // 採用するとへたりも挽き上がりになり、最初の判定は残る
        s.set_clip_adopted(b, true).unwrap();
        let c = s.clip(b).unwrap().unwrap();
        assert!(c.adopted);
        assert_eq!((c.verdict.as_str(), c.gate_verdict.as_str()), (SHAPED, SLUMPED));
        assert_eq!(s.clips(&ClipFilter { verdict: Some("adopted".into()), ..Default::default() }).unwrap().len(), 1);
        // 外す（へたりにする）と採用も外れる
        s.set_clip_verdict(b, SLUMPED).unwrap();
        assert!(!s.clip(b).unwrap().unwrap().adopted);
        s.set_clip_rating(a, 9).unwrap();
        assert_eq!(s.clip(a).unwrap().unwrap().rating, 5);
        assert_eq!(s.clip_counts().unwrap(), (1, 1, 0, 1));

        // 時間の目安は、失敗を除いた平均
        assert_eq!(s.clip_time_estimate("standard", 1280, 704, 121, false).unwrap(), Some(70_000));
        assert_eq!(s.clip_time_estimate("standard", 704, 1280, 121, false).unwrap(), Some(70_000), "縦長も同じ面積");
        assert_eq!(s.clip_time_estimate("trial", 640, 352, 49, false).unwrap(), None);

        assert_eq!(s.slumped_clip_files().unwrap().len(), 1);
        s.mark_clips_deleted(&[b]).unwrap();
        assert!(s.slumped_clip_files().unwrap().is_empty());
    }

    #[test]
    fn queues_rokuro_jobs_with_their_kind() {
        let s = Store::open_in_memory().unwrap();
        let q = s.enqueue_kind("rokuro", "ろくろ", 1, "{}", None, 1).unwrap();
        let (id, _, kind) = s.next_due(5).unwrap().unwrap();
        assert_eq!((id, kind.as_str()), (q, "rokuro"));
        s.mark_queue_running(q, 3).unwrap();
        assert_eq!(s.queue_running().unwrap(), vec![(q, 3, "rokuro".to_string())]);
        assert_eq!(s.queue(5).unwrap()[0].kind, "rokuro");
        let job = s.create_rokuro_job("x", "{}", 1).unwrap();
        assert_eq!(s.close_stale_rokuro_jobs(2).unwrap(), 1);
        assert_eq!(s.rokuro_job_status(job).unwrap().as_deref(), Some("cancelled"));
    }
}
