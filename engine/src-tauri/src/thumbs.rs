//! 窯出しの一覧の縮小版を配る（`kthumb` のプロトコル。画面からは `convertFileSrc(パス, "kthumb")`）。
//!
//! - 縮小版は `<データの場所>\thumbs` に置き、2 回目からはそれを返す（作るのは kiln-core の [`kiln_core::thumbnail`]）
//! - 本体の画面（main）からの要求にだけ答える。サイトの画面（子の WebView に開いた他人のページ）からは読ませない
//! - 画像の表示（asset）で許可している場所の画像だけを扱う
//! - 一度にたくさん頼まれても、作るのは同時に [`PARALLEL`] 枚まで（ほかの処理を止めないよう）

use std::{path::PathBuf, sync::OnceLock};

use tauri::{
    http::{Request, Response, StatusCode},
    AppHandle, Manager, Runtime, UriSchemeContext, UriSchemeResponder,
};
use tokio::sync::Semaphore;

use crate::AppState;

pub const SCHEME: &str = "kthumb";
const PARALLEL: usize = 3;

fn permits() -> &'static Semaphore {
    static S: OnceLock<Semaphore> = OnceLock::new();
    S.get_or_init(|| Semaphore::new(PARALLEL))
}

/// URL のパスの %XX をもとに戻す（`convertFileSrc` は encodeURIComponent でパスを包む）。
fn percent_decode(s: &str) -> Option<String> {
    let b = s.as_bytes();
    let mut out = Vec::with_capacity(b.len());
    let mut i = 0;
    while i < b.len() {
        if b[i] == b'%' {
            let hex = std::str::from_utf8(b.get(i + 1..i + 3)?).ok()?;
            out.push(u8::from_str_radix(hex, 16).ok()?);
            i += 3;
        } else {
            out.push(b[i]);
            i += 1;
        }
    }
    String::from_utf8(out).ok()
}

/// 要求の URL から元の画像のパスを取り出す。
pub fn source_path(uri_path: &str) -> Option<PathBuf> {
    let p = percent_decode(uri_path.trim_start_matches('/'))?;
    (!p.is_empty()).then(|| PathBuf::from(p))
}

fn reply(status: StatusCode, body: Vec<u8>, ctype: &str) -> Response<Vec<u8>> {
    Response::builder()
        .status(status)
        .header("Content-Type", ctype)
        .header("Cache-Control", "max-age=3600")
        .body(body)
        .unwrap_or_else(|_| Response::new(Vec::new()))
}

pub fn handle<R: Runtime>(ctx: UriSchemeContext<'_, R>, request: Request<Vec<u8>>, responder: UriSchemeResponder) {
    if ctx.webview_label() != "main" {
        responder.respond(reply(StatusCode::FORBIDDEN, Vec::new(), "text/plain"));
        return;
    }
    let app: AppHandle<R> = ctx.app_handle().clone();
    let Some(src) = source_path(request.uri().path()) else {
        responder.respond(reply(StatusCode::BAD_REQUEST, Vec::new(), "text/plain"));
        return;
    };
    if !app.asset_protocol_scope().is_allowed(&src) {
        responder.respond(reply(StatusCode::FORBIDDEN, Vec::new(), "text/plain"));
        return;
    }
    let Some(cache) = app.try_state::<AppState>().map(|s| s.data_dir.join("thumbs")) else {
        responder.respond(reply(StatusCode::SERVICE_UNAVAILABLE, Vec::new(), "text/plain"));
        return;
    };
    tauri::async_runtime::spawn(async move {
        let Ok(_permit) = permits().acquire().await else {
            return;
        };
        let made = tauri::async_runtime::spawn_blocking(move || kiln_core::thumbnail::get_or_make(&cache, &src)).await;
        responder.respond(match made {
            Ok(Ok(bytes)) => reply(StatusCode::OK, bytes, "image/jpeg"),
            // 画面は失敗したら元の画像を出す
            _ => reply(StatusCode::NOT_FOUND, Vec::new(), "text/plain"),
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_the_path_from_the_url() {
        assert_eq!(
            source_path("/C%3A%5CKiln%5Cimages%5Crun-1%5C0001.png"),
            Some(PathBuf::from(r"C:\Kiln\images\run-1\0001.png"))
        );
        assert_eq!(
            source_path("/C%3A%5C%E7%94%BB%E5%83%8F%5Ca.png"),
            Some(PathBuf::from(r"C:\画像\a.png"))
        );
        assert_eq!(source_path("/"), None);
        assert_eq!(source_path("/bad%ZZ"), None);
    }
}
