//! ComfyUI の起動設定と、起動した ComfyUI の出力（ログ）の保持。
//!
//! プロセスそのものの起動・停止はアプリ側（OS ごとの違いがある）で行い、ここでは
//! コマンドの組み立てと、ログの扱い、起動の進み具合の判断だけを持つ。

use std::collections::VecDeque;
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct LaunchConfig {
    /// 実行するもの。`run_nvidia_gpu.bat` や `python` など。空なら ComfyUI のフォルダから推測する
    pub command: String,
    /// 引数（空白区切り。空白を含むものは "..." で囲む）
    pub args: String,
    /// 作業フォルダ。空なら ComfyUI のインストール先
    pub workdir: String,
    /// Kiln の起動時に ComfyUI も起動する
    pub auto_start: bool,
    /// Kiln の終了時に、Kiln が起動した ComfyUI を止める
    pub stop_on_exit: bool,
}

impl Default for LaunchConfig {
    fn default() -> Self {
        Self {
            command: String::new(),
            args: String::new(),
            workdir: String::new(),
            auto_start: true,
            stop_on_exit: true,
        }
    }
}

/// 実際に起動するコマンド。
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct LaunchPlan {
    pub program: String,
    pub args: Vec<String>,
    pub workdir: PathBuf,
}

/// 引数の文字列を分ける。`"..."` で囲んだ部分は空白を含めて1つにする。
pub fn split_args(s: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut quoted = false;
    let mut has = false;
    for c in s.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                has = true;
            }
            c if c.is_whitespace() && !quoted => {
                if has {
                    out.push(std::mem::take(&mut cur));
                    has = false;
                }
            }
            c => {
                cur.push(c);
                has = true;
            }
        }
    }
    if has {
        out.push(cur);
    }
    out
}

/// main.py を、出力を1行ずつ書き出す設定で動かす Python のコード（`python -c` に渡す。続く引数は main.py の場所とその引数）。
/// ComfyUI は出力を自前の仕組み（LogInterceptor）で包み直し、そのとき元の出力の「1行ずつ書き出すか」を引き継ぐ。
/// 出力がファイルだと1行ずつにならず、8KB たまるまで書き出されないため、Kiln の画面で起動が途中で止まって見える。
/// 先に1行ずつにしておけば、包み直したあとも1行ずつ書き出される。
pub const LINE_BUFFERED_MAIN: &str = "import os,runpy,sys;sys.stdout.reconfigure(line_buffering=True);sys.stderr.reconfigure(line_buffering=True);sys.argv=sys.argv[1:];sys.path.insert(0,os.path.dirname(os.path.abspath(sys.argv[0])));runpy.run_path(sys.argv[0],run_name='__main__')";

/// 読み込んだモデルを固定メモリー（pinned memory）に置かせない引数。
/// ComfyUI 0.49.0 は RAM の 4 割まで固定し、RAM 32 GB・RTX 3060 では確保できる枠を使い切って Z-Image の生成が止まった（2026-12-19 に実機で確認）。
/// 切っても遅くはならない（SDXL 22.0 → 20.8 秒、Anima 48.7 → 45.8 秒）。この引数を知らない古い版には付けない
const NO_PINNED: &str = "--disable-pinned-memory";

fn knows(comfy: &Path, arg: &str) -> bool {
    std::fs::read_to_string(comfy.join("comfy").join("cli_args.py")).is_ok_and(|s| s.contains(arg))
}

/// ComfyUI のフォルダから、起動に使うものを推測する。見つからなければ None。
/// - ポータブル版: 同梱の `python_embeded/python.exe` で `ComfyUI/main.py` を直接起動する。
///   バッチファイル（run_nvidia_gpu.bat）は追加の引数を渡せず、ブラウザも開いてしまうため、見つからないときだけ使う
/// - 手動インストール: `main.py` を `python` で起動（venv があればその python）
pub fn guess(comfy_dir: &Path) -> Option<LaunchPlan> {
    for root in [Some(comfy_dir), comfy_dir.parent()].into_iter().flatten() {
        let python = root.join("python_embeded").join("python.exe");
        let main = root.join("ComfyUI").join("main.py");
        if python.is_file() && main.is_file() {
            let mut args = vec![
                "-s".into(),
                "-c".into(),
                LINE_BUFFERED_MAIN.into(),
                main.display().to_string(),
                "--windows-standalone-build".into(),
                // Kiln から起動するときは、ブラウザで ComfyUI の画面を開かない
                "--disable-auto-launch".into(),
            ];
            if knows(&root.join("ComfyUI"), NO_PINNED) {
                args.push(NO_PINNED.into());
            }
            return Some(LaunchPlan {
                program: python.display().to_string(),
                args,
                workdir: root.to_path_buf(),
            });
        }
    }
    for bat in [
        "run_nvidia_gpu.bat",
        "run_nvidia_gpu_fast_fp16_accumulation.bat",
        "run_cpu.bat",
    ] {
        // ComfyUI フォルダ自体か、その親（ポータブル版は ComfyUI_windows_portable/ComfyUI）
        for dir in [Some(comfy_dir), comfy_dir.parent()].into_iter().flatten() {
            if dir.join(bat).is_file() {
                return Some(LaunchPlan {
                    program: dir.join(bat).display().to_string(),
                    args: Vec::new(),
                    workdir: dir.to_path_buf(),
                });
            }
        }
    }
    if comfy_dir.join("main.py").is_file() {
        let venv = [
            comfy_dir.join("venv").join("Scripts").join("python.exe"),
            comfy_dir.join(".venv").join("Scripts").join("python.exe"),
            comfy_dir.join("venv").join("bin").join("python"),
            comfy_dir.join(".venv").join("bin").join("python"),
        ];
        let python = venv
            .iter()
            .find(|p| p.is_file())
            .map(|p| p.display().to_string())
            .unwrap_or_else(|| "python".into());
        return Some(LaunchPlan {
            program: python,
            args: vec!["-c".into(), LINE_BUFFERED_MAIN.into(), "main.py".into()],
            workdir: comfy_dir.to_path_buf(),
        });
    }
    None
}

/// 設定から起動するコマンドを決める。
pub fn plan(cfg: &LaunchConfig, comfy_dir: &str) -> Result<LaunchPlan, String> {
    let dir = comfy_dir.trim();
    if cfg.command.trim().is_empty() {
        if dir.is_empty() {
            return Err("ComfyUI のインストール先か、起動するコマンドを設定してください".into());
        }
        let mut p = guess(Path::new(dir)).ok_or("ComfyUI のフォルダに run_nvidia_gpu.bat も main.py も見つかりません。起動するコマンドを設定してください")?;
        p.args.extend(split_args(&cfg.args));
        if !cfg.workdir.trim().is_empty() {
            p.workdir = PathBuf::from(cfg.workdir.trim());
        }
        return Ok(p);
    }
    let workdir = if !cfg.workdir.trim().is_empty() {
        PathBuf::from(cfg.workdir.trim())
    } else if !dir.is_empty() {
        PathBuf::from(dir)
    } else {
        Path::new(cfg.command.trim())
            .parent()
            .map(Path::to_path_buf)
            .unwrap_or_default()
    };
    if !workdir.as_os_str().is_empty() && !workdir.is_dir() {
        return Err(format!(
            "作業フォルダが見つかりません: {}",
            workdir.display()
        ));
    }
    Ok(LaunchPlan {
        program: cfg.command.trim().to_string(),
        args: split_args(&cfg.args),
        workdir,
    })
}

/// 起動した ComfyUI の出力の末尾だけを持っておく。
#[derive(Debug, Clone)]
pub struct LogBuffer {
    lines: VecDeque<String>,
    cap: usize,
}

impl LogBuffer {
    pub fn new(cap: usize) -> Self {
        Self {
            lines: VecDeque::with_capacity(cap.min(1024)),
            cap: cap.max(1),
        }
    }

    pub fn push(&mut self, line: &str) {
        if self.lines.len() == self.cap {
            self.lines.pop_front();
        }
        // 進捗バーの \r と、色付けの制御文字を落とす
        let line = line.rsplit('\r').next().unwrap_or(line);
        self.lines.push_back(strip_ansi(line));
    }

    pub fn lines(&self) -> Vec<String> {
        self.lines.iter().cloned().collect()
    }

    pub fn clear(&mut self) {
        self.lines.clear();
    }
}

fn strip_ansi(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut chars = s.chars().peekable();
    while let Some(c) = chars.next() {
        if c == '\u{1b}' {
            if chars.peek() == Some(&'[') {
                chars.next();
                // 終端の英字まで読み飛ばす
                for d in chars.by_ref() {
                    if d.is_ascii_alphabetic() {
                        break;
                    }
                }
            }
            continue;
        }
        out.push(c);
    }
    out
}

/// ログから、起動に失敗した理由として利用者に見せたい行を探す（よくあるものだけ）。
pub fn diagnose(lines: &[String]) -> Option<String> {
    let hit = |needle: &str| lines.iter().rev().find(|l| l.contains(needle));
    if let Some(l) = hit("address already in use")
        .or_else(|| hit("通常、各ソケット アドレス"))
        .or_else(|| hit("Errno 10048"))
    {
        return Some(format!(
            "ポートが使用中です。ComfyUI がすでに起動していないか確認してください（{}）",
            l.trim()
        ));
    }
    if let Some(l) = hit("ModuleNotFoundError") {
        return Some(format!(
            "必要な Python のモジュールがありません: {}",
            l.trim()
        ));
    }
    if let Some(l) = hit("CUDA out of memory").or_else(|| hit("OutOfMemoryError")) {
        return Some(format!("VRAM が足りません: {}", l.trim()));
    }
    if let Some(l) = hit("Torch not compiled with CUDA enabled") {
        return Some(format!("CUDA 版の PyTorch が入っていません: {}", l.trim()));
    }
    lines
        .iter()
        .rev()
        .find(|l| l.contains("Error") || l.contains("Traceback"))
        .map(|l| l.trim().to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn splits_arguments_with_quotes() {
        assert_eq!(
            split_args("--listen 127.0.0.1  --port 8188"),
            ["--listen", "127.0.0.1", "--port", "8188"]
        );
        assert_eq!(
            split_args(r#"--output-directory "D:\AI\my out" --lowvram"#),
            ["--output-directory", r"D:\AI\my out", "--lowvram"]
        );
        assert_eq!(split_args(r#"--x """#), ["--x", ""]);
        assert!(split_args("   ").is_empty());
    }

    fn temp(name: &str) -> PathBuf {
        let d = std::env::temp_dir().join(format!("kiln-launch-{name}-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&d);
        std::fs::create_dir_all(&d).unwrap();
        d
    }

    #[test]
    fn guesses_portable_and_manual_installs() {
        let portable = temp("portable");
        let comfy = portable.join("ComfyUI");
        std::fs::create_dir_all(&comfy).unwrap();
        std::fs::write(portable.join("run_nvidia_gpu.bat"), "").unwrap();
        let p = guess(&comfy).unwrap();
        assert!(p.program.ends_with("run_nvidia_gpu.bat"));
        assert_eq!(p.workdir, portable);

        // 同梱の python があれば、バッチファイルではなく直接起動する
        std::fs::create_dir_all(portable.join("python_embeded")).unwrap();
        std::fs::write(portable.join("python_embeded").join("python.exe"), "").unwrap();
        std::fs::write(comfy.join("main.py"), "").unwrap();
        let p = guess(&comfy).unwrap();
        assert!(p.program.ends_with("python.exe"));
        assert!(p.args.contains(&"--disable-auto-launch".to_string()));
        assert!(!p.args.contains(&NO_PINNED.to_string()), "知らない版には付けない");
        std::fs::create_dir_all(comfy.join("comfy")).unwrap();
        std::fs::write(comfy.join("comfy").join("cli_args.py"), "parser.add_argument(\"--disable-pinned-memory\")").unwrap();
        assert!(guess(&comfy).unwrap().args.contains(&NO_PINNED.to_string()));
        assert_eq!(p.args[1], "-c");
        assert!(p.args[3].ends_with("main.py"));
        assert_eq!(p.workdir, portable);
        let planned = plan(
            &LaunchConfig {
                args: "--lowvram".into(),
                ..Default::default()
            },
            &comfy.display().to_string(),
        )
        .unwrap();
        assert_eq!(
            planned.args.last().map(String::as_str),
            Some("--lowvram"),
            "追加の引数が渡る"
        );

        let manual = temp("manual");
        std::fs::write(manual.join("main.py"), "").unwrap();
        std::fs::create_dir_all(manual.join("venv").join("bin")).unwrap();
        std::fs::write(manual.join("venv").join("bin").join("python"), "").unwrap();
        let p = guess(&manual).unwrap();
        assert!(p.program.ends_with("python"));
        assert_eq!(p.args, ["-c", LINE_BUFFERED_MAIN, "main.py"]);

        assert!(guess(&temp("empty")).is_none());
        for d in [portable, manual] {
            std::fs::remove_dir_all(d).unwrap();
        }
    }

    #[test]
    fn plans_from_settings() {
        let dir = temp("plan");
        std::fs::write(dir.join("main.py"), "").unwrap();
        let d = dir.display().to_string();

        let p = plan(
            &LaunchConfig {
                args: "--lowvram".into(),
                ..Default::default()
            },
            &d,
        )
        .unwrap();
        assert_eq!(
            p.args,
            ["-c", LINE_BUFFERED_MAIN, "main.py", "--lowvram"],
            "推測したコマンドに引数を足す"
        );

        let cfg = LaunchConfig {
            command: "C:/py/python.exe".into(),
            args: "main.py --port 8189".into(),
            ..Default::default()
        };
        let p = plan(&cfg, &d).unwrap();
        assert_eq!(
            (p.program.as_str(), p.workdir.clone()),
            ("C:/py/python.exe", dir.clone())
        );

        assert!(plan(&LaunchConfig::default(), "").is_err());
        let bad = LaunchConfig {
            command: "x".into(),
            workdir: "/no/such/dir/kiln".into(),
            ..Default::default()
        };
        assert!(plan(&bad, "").unwrap_err().contains("作業フォルダ"));
        std::fs::remove_dir_all(dir).unwrap();
    }

    #[test]
    fn keeps_only_the_tail_and_cleans_lines() {
        let mut log = LogBuffer::new(3);
        for l in ["a", "b", "c", "d"] {
            log.push(l);
        }
        assert_eq!(log.lines(), ["b", "c", "d"]);
        log.push("\u{1b}[32mStarting server\u{1b}[0m");
        log.push(" 10%|#    |\r 50%|#####|");
        assert_eq!(
            log.lines()[1..],
            ["Starting server".to_string(), " 50%|#####|".to_string()]
        );
    }

    #[test]
    fn explains_common_failures() {
        let lines = |v: &[&str]| v.iter().map(|s| s.to_string()).collect::<Vec<_>>();
        assert!(
            diagnose(&lines(&["OSError: [Errno 98] address already in use"]))
                .unwrap()
                .contains("ポート")
        );
        assert!(
            diagnose(&lines(&["ModuleNotFoundError: No module named 'torch'"]))
                .unwrap()
                .contains("torch")
        );
        assert_eq!(
            diagnose(&lines(&["Traceback (most recent call last):", "ok"])).unwrap(),
            "Traceback (most recent call last):"
        );
        assert!(
            diagnose(&lines(&[
                "Starting server",
                "To see the GUI go to: http://127.0.0.1:8188"
            ]))
            .is_none()
        );
    }
}
