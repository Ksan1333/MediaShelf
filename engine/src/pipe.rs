//! MediaShelf とのやり取り（名前付きパイプ）。1 つの電文は「長さ（4 バイト・小さい桁が先）＋ JSON（UTF-8）」。
//!
//! - はじめに MediaShelf が `{"token","protocol"}` を送り、エンジンが `{"hello":{…}}` を返す。合わなければ切る
//! - 頼む `{"id","cmd","args"}` → 答え `{"id","ok"}` か `{"id","err"}`。順番は入れ替わることがある
//! - 知らせ `{"event","data"}`

use std::io;

use serde_json::{Value, json};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    sync::mpsc,
};

use crate::{
    host::{AppHandle, Args, async_runtime},
    lifecycle::{self, Life},
};

/// やり取りの決まりの版。形を変えたら上げる（MediaShelf 側の `EngineProtocol.Version` と同じにする）。
pub const PROTOCOL: u32 = 1;
/// 1 つの電文の上限（画像そのものは送らないので、これで足りる）
const MAX: usize = 64 << 20;

/// 起動のとき、標準入力の 1 行目で受け取るもの。
#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Start {
    /// パイプの名前（`\\.\pipe\` の後ろ）
    pub pipe: String,
    pub token: String,
    /// つないでよい Windows ユーザーの SID
    pub sid: String,
    /// 仕事がなくなってから終わるまでの秒数（0 なら終わらない）
    pub idle_secs: u64,
}

async fn read_frame(r: &mut (impl AsyncRead + Unpin)) -> io::Result<Value> {
    let n = r.read_u32_le().await? as usize;
    if n > MAX {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "電文が長すぎます"));
    }
    let mut b = vec![0; n];
    r.read_exact(&mut b).await?;
    serde_json::from_slice(&b).map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))
}

async fn write_frame(w: &mut (impl AsyncWrite + Unpin), v: &Value) -> io::Result<()> {
    let b = serde_json::to_vec(v)?;
    let mut f = Vec::with_capacity(b.len() + 4);
    f.extend((b.len() as u32).to_le_bytes());
    f.extend(b);
    w.write_all(&f).await?;
    w.flush().await
}

/// 合言葉を、途中で違っても同じ時間で比べる。
fn same_token(a: &str, b: &str) -> bool {
    a.len() == b.len() && !a.is_empty() && a.bytes().zip(b.bytes()).fold(0, |d, (x, y)| d | (x ^ y)) == 0
}

/// 1 つのつながりを、切れるまで受け持つ。合言葉が違えば何も答えずに終わる。
pub async fn serve(app: AppHandle, stream: impl AsyncRead + AsyncWrite + Send + 'static, token: &str) -> io::Result<()> {
    let (mut r, mut w) = tokio::io::split(stream);
    let first = tokio::time::timeout(std::time::Duration::from_secs(5), read_frame(&mut r)).await.map_err(|_| io::ErrorKind::TimedOut)??;
    if !same_token(first["token"].as_str().unwrap_or_default(), token) {
        return Err(io::ErrorKind::PermissionDenied.into());
    }
    let notices = std::mem::take(&mut *app.state::<crate::AppState>().notices.lock().unwrap());
    write_frame(
        &mut w,
        &json!({ "hello": {
            "protocol": PROTOCOL,
            "version": env!("CARGO_PKG_VERSION"),
            "schema": kiln_core::store::SCHEMA_VERSION,
            "notices": notices,
        }}),
    )
    .await?;
    if first["protocol"].as_u64() != Some(PROTOCOL as u64) {
        return Err(io::Error::new(io::ErrorKind::InvalidData, "やり取りの版が違います"));
    }

    let (tx, mut rx) = mpsc::unbounded_channel::<Value>();
    let events = tx.clone();
    app.set_sink(Some(Box::new(move |name, data| {
        let _ = events.send(json!({ "event": name, "data": data }));
    })));
    let writer = async_runtime::spawn(async move {
        while let Some(v) = rx.recv().await {
            if write_frame(&mut w, &v).await.is_err() {
                break;
            }
        }
    });
    let result = loop {
        let mut m = match read_frame(&mut r).await {
            Ok(m) => m,
            Err(e) => break e,
        };
        let id = m["id"].clone();
        let cmd = m["cmd"].as_str().unwrap_or_default().to_owned();
        let args = match m["args"].take() {
            Value::Object(a) => a,
            _ => Args::new(),
        };
        let (app, tx) = (app.clone(), tx.clone());
        let passive = lifecycle::is_passive(&cmd);
        if !passive {
            app.state::<Life>().begin();
        }
        async_runtime::spawn(async move {
            let app2 = app.clone();
            let reply = match async_runtime::spawn(async move {
                match crate::dispatch(&cmd, &app2, args) {
                    Some(f) => f.await,
                    None => Err(format!("知らないコマンドです: {cmd}")),
                }
            })
            .await
            {
                Ok(Ok(v)) => json!({ "id": id, "ok": v }),
                Ok(Err(e)) => json!({ "id": id, "err": e }),
                Err(e) => json!({ "id": id, "err": format!("生成エンジンの中で失敗しました: {e}") }),
            };
            if !passive {
                app.state::<Life>().end();
            }
            let _ = tx.send(reply);
        });
    };
    app.set_sink(None);
    writer.abort();
    Err(result)
}

/// パイプを開いて待つ。つながりは 1 つだけ。切れて 10 秒つなぎ直されなければ、MediaShelf がいなくなったとみなして返る。
#[cfg(windows)]
pub async fn run(app: AppHandle, start: &Start) -> io::Result<()> {
    let name = format!(r"\\.\pipe\{}", start.pipe);
    let mut first = true;
    let grace = std::time::Duration::from_secs(10);
    loop {
        let server = create(&name, &start.sid, first)?;
        let wait = if first { grace * 3 } else { grace };
        first = false;
        if tokio::time::timeout(wait, server.connect()).await.map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "MediaShelf がつながりません"))?.is_ok() {
            let _ = serve(app.clone(), server, &start.token).await;
        }
    }
}

/// 決めたユーザーだけがつなげるパイプを作る。
#[cfg(windows)]
fn create(name: &str, sid: &str, first: bool) -> io::Result<tokio::net::windows::named_pipe::NamedPipeServer> {
    use windows::{
        Win32::{
            Foundation::{HLOCAL, LocalFree},
            Security::{
                Authorization::{ConvertStringSecurityDescriptorToSecurityDescriptorW, SDDL_REVISION_1},
                PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES,
            },
        },
        core::HSTRING,
    };
    if !sid.starts_with("S-1-") || !sid.bytes().all(|b| b.is_ascii_digit() || b == b'S' || b == b'-') {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "ユーザーの SID が正しくありません"));
    }
    let mut sd = PSECURITY_DESCRIPTOR::default();
    // SAFETY: 文字列は 0 で終わる UTF-16。sd はこの関数の終わりで解放する。パイプは作るときに写しを持つ
    unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(&HSTRING::from(format!("D:P(A;;GA;;;{sid})")), SDDL_REVISION_1, &mut sd, None)
            .map_err(|e| io::Error::other(e.to_string()))?;
        let mut attrs = SECURITY_ATTRIBUTES { nLength: size_of::<SECURITY_ATTRIBUTES>() as u32, lpSecurityDescriptor: sd.0, bInheritHandle: false.into() };
        let made = tokio::net::windows::named_pipe::ServerOptions::new()
            .first_pipe_instance(first)
            .reject_remote_clients(true)
            .max_instances(2)
            .in_buffer_size(65536)
            .out_buffer_size(65536)
            .create_with_security_attributes_raw(name, (&raw mut attrs).cast());
        LocalFree(Some(HLOCAL(sd.0)));
        made
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn frames_round_trip_and_long_ones_are_refused() {
        let (mut a, mut b) = tokio::io::duplex(1024);
        write_frame(&mut a, &json!({ "cmd": "予約" })).await.unwrap();
        assert_eq!(read_frame(&mut b).await.unwrap()["cmd"], "予約");
        a.write_all(&u32::MAX.to_le_bytes()).await.unwrap();
        assert!(read_frame(&mut b).await.is_err());
    }

    #[test]
    fn token_must_match_exactly() {
        assert!(same_token("abc", "abc"));
        assert!(!same_token("abc", "abd") && !same_token("abc", "ab") && !same_token("", ""));
    }
}
