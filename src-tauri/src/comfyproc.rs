//! Kiln から起動した ComfyUI のプロセス管理。起動・停止・出力の保持と、落ちたときの通知。
//!
//! Kiln の外で起動された ComfyUI には手を出さない（止めることもしない）。

use std::{
    io::Read,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    sync::{Arc, Mutex},
    thread,
    time::Duration,
};

use kiln_core::launch::{self, LaunchPlan, LogBuffer};
use serde::Serialize;
use tauri::{AppHandle, Emitter};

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
}

#[derive(Clone)]
pub struct ComfyProcess {
    inner: Arc<Mutex<Inner>>,
    log: Arc<Mutex<LogBuffer>>,
}

/// ComfyUI が受け付けを始めたときに出す行。
const READY_MARKERS: [&str; 2] = ["To see the GUI go to", "Starting server"];

impl ComfyProcess {
    pub fn new() -> Self {
        Self {
            inner: Arc::new(Mutex::new(Inner {
                child: None,
                state: ProcState::Stopped,
                command: None,
            })),
            log: Arc::new(Mutex::new(LogBuffer::new(400))),
        }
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

    /// 起動する。出力は `log_path` のファイルに書かせ、それを読んで保持する。
    /// パイプにしないのは、Kiln を閉じても止めない設定のとき、読み手のいなくなった ComfyUI が出力のたびに失敗しないようにするため。
    pub fn start(&self, app: &AppHandle, plan: &LaunchPlan, log_path: &Path) -> Result<(), String> {
        let mut inner = self.inner.lock().unwrap();
        if inner.child.is_some() {
            return Err("ComfyUI はすでに Kiln から起動しています".into());
        }
        let log = std::fs::File::create(log_path).map_err(|e| {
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
        self.spawn_tail(app.clone(), log_path.to_path_buf());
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
        self.spawn_watcher(app.clone());
        Ok(())
    }

    /// 出力のファイルを追いかけて1行ずつ読み、受け付け開始の行が出たら「起動中」から「動作中」にする。
    /// プロセスが終わり、残りを読み切ったら終える。
    fn spawn_tail(&self, app: AppHandle, path: PathBuf) {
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
                    if this.inner.lock().unwrap().child.is_none() {
                        if !pending.is_empty() {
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
            }
        }
    }

    /// プロセスの終了を見張る。止める操作をしていないのに終わったら「落ちた」として知らせる。
    fn spawn_watcher(&self, app: AppHandle) {
        let this = self.clone();
        thread::spawn(move || {
            loop {
                thread::sleep(Duration::from_millis(500));
                let mut inner = this.inner.lock().unwrap();
                let Some(child) = inner.child.as_mut() else {
                    break;
                };
                match child.try_wait() {
                    Ok(None) => continue,
                    Ok(Some(status)) => {
                        inner.child = None;
                        let stopping = inner.state == ProcState::Stopping;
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
                        inner.state = next;
                    }
                    Err(e) => {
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
            return Err("Kiln から起動した ComfyUI はありません".into());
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
