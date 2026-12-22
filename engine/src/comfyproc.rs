//! Kiln から起動した ComfyUI のプロセス管理。起動・停止・出力の保持と、落ちたときの通知。
//!
//! Kiln の外で起動された ComfyUI には手を出さない（止めることもしない）。

use std::{
    io::{Read, Seek, SeekFrom},
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    thread,
    time::Duration,
};

use kiln_core::launch::{self, LaunchPlan, LogBuffer};
use serde::Serialize;
use crate::host::AppHandle;

#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(rename_all = "snake_case", tag = "state")]
pub enum ProcState {
    /// Kiln は起動していない（外で起動されている可能性はある）
    Stopped,
    /// 起動したが、まだ受け付け開始の表示が出ていない
    Starting,
    Running,
    /// 止める操作をした
    Stopping,
    /// 自分で落ちた（止める操作をしていない）
    Crashed {
        code: Option<i32>,
        reason: Option<String>,
    },
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProcStatus {
    #[serde(flatten)]
    pub state: ProcState,
    pub pid: Option<u32>,
    pub command: Option<String>,
    pub log: Vec<String>,
}

struct Inner {
    child: Option<Child>,
    state: ProcState,
    command: Option<String>,
    /// 何回目の起動か（前の回の出力読み・見張りが、新しいプロセスのようすを書き換えないように）
    turn: u64,
}

#[derive(Clone)]
pub struct ComfyProcess {
    inner: Arc<Mutex<Inner>>,
    log: Arc<Mutex<LogBuffer>>,
    /// 必要になったときの自動の起動（[`crate::comfy_demand`]）を止めている。
    /// Kiln から起動した ComfyUI が落ちた・利用者が止めたときに立て、利用者が生成・予約・起動を頼んだときに下ろす
    auto_blocked: Arc<AtomicBool>,
}

/// ComfyUI が受け付けを始めたときに出す行。
const READY_MARKERS: [&str; 2] = ["To see the GUI go to", "Starting server"];

/// 出力のファイル（comfyui.log）の大きさの上限。超えたら空にして書き続けさせる（直近の行は画面用に覚えている）。
/// ComfyUI を何日も動かしたままにすると、進み具合の行などで数百 MB になることがあるため
pub const LOG_CAP: u64 = 8 * 1024 * 1024;

impl ComfyProcess {
    pub fn new() -> Self {
        Self {
            inner: Arc::new(Mutex::new(Inner {
                child: None,
                state: ProcState::Stopped,
                command: None,
                turn: 0,
            })),
            log: Arc::new(Mutex::new(LogBuffer::new(400))),
            auto_blocked: Arc::new(AtomicBool::new(false)),
        }
    }

    /// 必要になったときに自動で起動してよいか（落ちた・止めたあとは false）。
    pub fn auto_blocked(&self) -> bool {
        self.auto_blocked.load(Ordering::SeqCst)
    }

    /// 自動の起動をまた許す（利用者が、起動や、ComfyUI の要ることを頼んだとき）。
    pub fn allow_auto(&self) {
        self.auto_blocked.store(false, Ordering::SeqCst);
    }

    pub fn status(&self) -> ProcStatus {
        let inner = self.inner.lock().unwrap();
        ProcStatus {
            state: inner.state.clone(),
            pid: inner.child.as_ref().map(Child::id),
            command: inner.command.clone(),
            log: self.log.lock().unwrap().lines(),
        }
    }

    pub fn is_ours_alive(&self) -> bool {
        matches!(
            self.inner.lock().unwrap().state,
            ProcState::Starting | ProcState::Running
        )
    }

    /// 起動したプロセスが、まだ終わっていないか（止めている途中も含む）。
    pub fn has_child(&self) -> bool {
        self.inner.lock().unwrap().child.is_some()
    }

    /// 起動する。出力は `log_path` のファイルに書かせ、それを読んで保持する。
    /// パイプにしないのは、Kiln を閉じても止めない設定のとき、読み手のいなくなった ComfyUI が出力のたびに失敗しないようにするため。
    pub fn start(&self, app: &AppHandle, plan: &LaunchPlan, log_path: &Path) -> Result<(), String> {
        let mut inner = self.inner.lock().unwrap();
        if inner.child.is_some() {
            return Err("ComfyUI はすでに MediaShelf から起動しています".into());
        }
        // 前の出力を消してから、書き足すだけの開き方で渡す。書き足すだけなら、大きくなったときに Kiln が空にしても、
        // ComfyUI は空にしたあとの末尾から書き続ける（ファイルの途中の位置に書いて穴が空かない）
        let open = || {
            std::fs::File::create(log_path)?;
            std::fs::OpenOptions::new().append(true).open(log_path)
        };
        let log = open().map_err(|e| {
            format!(
                "ComfyUI の出力の保存先を作れません（{}）: {e}",
                log_path.display()
            )
        })?;
        let log_err = log.try_clone().map_err(|e| e.to_string())?;
        let mut cmd = Command::new(&plan.program);
        cmd.args(&plan.args)
            .stdin(Stdio::null())
            .stdout(Stdio::from(log))
            .stderr(Stdio::from(log_err))
            // 出力をためずにすぐ流し、文字化けを防ぐ
            .env("PYTHONUNBUFFERED", "1")
            .env("PYTHONIOENCODING", "utf-8");
        if !plan.workdir.as_os_str().is_empty() {
            cmd.current_dir(&plan.workdir);
        }
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            cmd.creation_flags(CREATE_NO_WINDOW);
        }
        let child = cmd
            .spawn()
            .map_err(|e| format!("ComfyUI を起動できません（{}）: {e}", plan.program))?;
        self.log.lock().unwrap().clear();
        inner.turn += 1;
        let turn = inner.turn;
        self.spawn_tail(app.clone(), log_path.to_path_buf(), turn);
        inner.command = Some(
            std::iter::once(plan.program.clone())
                .chain(plan.args.iter().cloned())
                .collect::<Vec<_>>()
                .join(" "),
        );
        inner.child = Some(child);
        inner.state = ProcState::Starting;
        drop(inner);
        let _ = app.emit("comfy-process", self.status_brief());
        self.spawn_watcher(app.clone(), turn);
        Ok(())
    }

    /// 出力のファイルを追いかけて1行ずつ読み、受け付け開始の行が出たら「起動中」から「動作中」にする。
    /// プロセスが終わり、残りを読み切ったら終える。
    fn spawn_tail(&self, app: AppHandle, path: PathBuf, turn: u64) {
        let this = self.clone();
        thread::spawn(move || {
            let Ok(mut file) = std::fs::File::open(&path) else {
                return;
            };
            let mut pending: Vec<u8> = Vec::new();
            let mut chunk = [0u8; 8192];
            loop {
                let n = file.read(&mut chunk).unwrap_or(0);
                if n == 0 {
                    // 新しい出力がない。プロセスが終わっていれば、最後の行を出して終える
                    let (ended, current) = {
                        let inner = this.inner.lock().unwrap();
                        (inner.child.is_none(), inner.turn == turn)
                    };
                    if ended || !current {
                        if current && !pending.is_empty() {
                            this.on_line(&app, &String::from_utf8_lossy(&pending));
                        }
                        break;
                    }
                    thread::sleep(Duration::from_millis(300));
                    continue;
                }
                pending.extend_from_slice(&chunk[..n]);
                while let Some(i) = pending.iter().position(|&b| b == b'\n') {
                    let line: Vec<u8> = pending.drain(..=i).collect();
                    let text = String::from_utf8_lossy(&line);
                    this.on_line(&app, text.trim_end_matches(['\n', '\r']));
                }
                // 読み終えたところで大きさを見る。上限を超えていたら空にして、頭から読み直す
                if cap_log(&mut file, &path, LOG_CAP) {
                    pending.clear();
                }
            }
        });
    }

    fn on_line(&self, app: &AppHandle, line: &str) {
        self.log.lock().unwrap().push(line);
        if READY_MARKERS.iter().any(|m| line.contains(m)) {
            let mut inner = self.inner.lock().unwrap();
            if inner.state == ProcState::Starting {
                inner.state = ProcState::Running;
                drop(inner);
                let _ = app.emit("comfy-process", self.status_brief());
                // ComfyUI を待っていた予約を始められるよう、キューの見張り役を起こす
                crate::queue::wake(app);
            }
        }
    }

    /// プロセスの終了を見張る。止める操作をしていないのに終わったら「落ちた」として知らせる。
    fn spawn_watcher(&self, app: AppHandle, turn: u64) {
        let this = self.clone();
        thread::spawn(move || {
            loop {
                thread::sleep(Duration::from_millis(500));
                let mut inner = this.inner.lock().unwrap();
                if inner.turn != turn {
                    break;
                }
                let Some(child) = inner.child.as_mut() else {
                    break;
                };
                match child.try_wait() {
                    Ok(None) => continue,
                    Ok(Some(status)) => {
                        inner.child = None;
                        let stopping = inner.state == ProcState::Stopping;
                        // 落ちた・止めたあとは、必要になっても勝手に起動し直さない（同じ理由で何度も落ちないよう）
                        this.auto_blocked.store(true, Ordering::SeqCst);
                        drop(inner);
                        let next = if stopping {
                            ProcState::Stopped
                        } else {
                            // 出力を読み切るのを少し待ってから理由を探す
                            thread::sleep(Duration::from_millis(900));
                            let reason = launch::diagnose(&this.log.lock().unwrap().lines());
                            ProcState::Crashed {
                                code: status.code(),
                                reason,
                            }
                        };
                        inner = this.inner.lock().unwrap();
                        // 待つ間に起動し直されていたら、新しいほうのようすを変えない
                        if inner.turn != turn {
                            break;
                        }
                        inner.state = next;
                    }
                    Err(e) => {
                        this.auto_blocked.store(true, Ordering::SeqCst);
                        inner.child = None;
                        inner.state = ProcState::Crashed {
                            code: None,
                            reason: Some(e.to_string()),
                        };
                    }
                }
                drop(inner);
                let _ = app.emit("comfy-process", this.status_brief());
                break;
            }
        });
    }

    /// Kiln が起動した ComfyUI を止める。
    pub fn stop(&self) -> Result<(), String> {
        let mut inner = self.inner.lock().unwrap();
        if inner.child.is_none() {
            return Err("MediaShelf から起動した ComfyUI はありません".into());
        }
        inner.state = ProcState::Stopping;
        let child = inner.child.as_mut().expect("直前に確かめた");
        let pid = child.id();
        // Windows ではバッチファイルの先で python が動いているので、子孫ごと止める
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            let ok = Command::new("taskkill")
                .args(["/PID", &pid.to_string(), "/T", "/F"])
                .creation_flags(0x0800_0000)
                .status()
                .map(|s| s.success())
                .unwrap_or(false);
            if !ok {
                child.kill().map_err(|e| e.to_string())?;
            }
        }
        #[cfg(not(windows))]
        {
            let _ = pid;
            child.kill().map_err(|e| e.to_string())?;
        }
        Ok(())
    }

    /// 通知用（ログを含めない）。
    fn status_brief(&self) -> ProcStatus {
        let mut s = self.status();
        s.log.clear();
        s
    }
}

/// 出力のファイルが `cap` を超えていたら空にし、読む位置を頭に戻す。空にしたら true。
/// ComfyUI には書き足すだけの開き方で渡しているので、空にしたあとは頭から書き続ける
fn cap_log(reader: &mut std::fs::File, path: &Path, cap: u64) -> bool {
    let Ok(len) = reader.metadata().map(|m| m.len()) else {
        return false;
    };
    if len <= cap {
        return false;
    }
    let cut = std::fs::OpenOptions::new()
        .write(true)
        .open(path)
        .and_then(|f| f.set_len(0));
    cut.is_ok() && reader.seek(SeekFrom::Start(0)).is_ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Write;

    #[test]
    fn empties_the_log_when_it_grows_too_big() {
        let dir = std::env::temp_dir().join(format!("kiln-caplog-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("comfyui.log");
        std::fs::File::create(&path).unwrap();
        // ComfyUI と同じく、書き足すだけの開き方で書く
        let mut writer = std::fs::OpenOptions::new().append(true).open(&path).unwrap();
        let mut reader = std::fs::File::open(&path).unwrap();
        writer.write_all(&[b'a'; 100]).unwrap();
        let mut buf = Vec::new();
        reader.read_to_end(&mut buf).unwrap();
        assert!(!cap_log(&mut reader, &path, 1000), "上限より小さいうちは残す");
        writer.write_all(&[b'b'; 1000]).unwrap();
        reader.read_to_end(&mut buf).unwrap();
        assert!(cap_log(&mut reader, &path, 1000));
        assert_eq!(std::fs::metadata(&path).unwrap().len(), 0);
        // 空にしたあとも、書き手は頭から書き続け、読み手は頭から読める
        writer.write_all(b"next line\n").unwrap();
        let mut rest = String::new();
        reader.read_to_string(&mut rest).unwrap();
        assert_eq!(rest, "next line\n");
        assert_eq!(std::fs::metadata(&path).unwrap().len(), 10);
        drop((writer, reader));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
