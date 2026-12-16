//! 生成エンジンの実行ファイル。MediaShelf が子プロセスとして起動する（人が直接使うものではない）。
//!
//! - `kiln-engine serve`: 標準入力の 1 行目で、パイプの名前と合言葉（JSON）を受け取って待つ。標準入力が閉じたら終わる
//! - `kiln-engine migrate`: kiln.db の表の形だけを新しくして終わる
//! - `kiln-engine version`: 版とやり取りの版を JSON で出す

use std::{
    io::{BufRead, Read},
    process::ExitCode,
};

use kiln_engine::{host, pipe};

fn main() -> ExitCode {
    match std::env::args().nth(1).as_deref() {
        Some("version") => {
            println!(
                "{}",
                serde_json::json!({ "version": env!("CARGO_PKG_VERSION"), "protocol": pipe::PROTOCOL, "schema": kiln_core::store::SCHEMA_VERSION })
            );
            ExitCode::SUCCESS
        }
        Some("migrate") => report(kiln_engine::migrate().map(|v| println!("{v}"))),
        Some("serve") => report(serve()),
        _ => {
            eprintln!("MediaShelf から起動してください（serve・migrate・version）");
            ExitCode::from(2)
        }
    }
}

fn report(r: Result<(), String>) -> ExitCode {
    match r {
        Ok(()) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("{e}");
            ExitCode::FAILURE
        }
    }
}

fn serve() -> Result<(), String> {
    let mut line = String::new();
    std::io::stdin().lock().read_line(&mut line).map_err(|e| e.to_string())?;
    let start: pipe::Start = serde_json::from_str(&line).map_err(|e| format!("起動の知らせを読めません: {e}"))?;
    let rt = tokio::runtime::Builder::new_multi_thread().enable_all().build().map_err(|e| e.to_string())?;
    host::async_runtime::set(rt.handle().clone());
    rt.block_on(async {
        let app = host::AppHandle::default();
        kiln_engine::setup(&app, start.idle_secs)?;
        // MediaShelf が終わると標準入力が閉じる
        let gone = app.clone();
        std::thread::spawn(move || {
            let mut sink = [0u8; 256];
            while matches!(std::io::stdin().lock().read(&mut sink), Ok(n) if n > 0) {}
            host::async_runtime::spawn(async move { kiln_engine::stop(&gone, "parent").await });
        });
        let e = pipe::run(app.clone(), &start).await;
        kiln_engine::stop(&app, "disconnected").await;
        e.map_err(|e| e.to_string())
    })
}
