//! サイトの画面: Civitai・Hugging Face・AI 画像の投稿サイトを、Kiln のウィンドウの中（子の WebView）で開く。
//!
//! - サイトごとに子の WebView を 1 つ作り（タブのように切り替える）、画面側が知らせる枠の位置に重ねる。
//!   表示用データ（`.ksanhub\Kiln\webview`）は本体と分け合うので、ログインは次回も残る
//! - サイトの WebView には Kiln のコマンドを呼ぶ権限を渡さない（capabilities は main の WebView だけ。
//!   リモートのページからの呼び出しは、権限があっても `remote` を書かない限り Tauri が断る）
//! - ページに重ねた「DL」「保存」のボタン（`browser_overlay.js`）が押されたことは、ページの中の列に積み、
//!   Kiln が eval で取りに行く（[`poll`]）。ページから Kiln へは何も呼ばない。Kiln からページへは、ボタンの状態だけを渡す（[`push`]）
//! - サイトのダウンロード（Civitai のモデル・Hugging Face のモデルのファイル）は止めて、Kiln の配置に回す（[`site_download`]）
//! - はじめは about:blank で作ってから移る。画像の表示（asset）の CORS が about: の元を指すので、サイトのページから Kiln の画像は読めない

use std::{
    collections::HashMap,
    path::PathBuf,
    sync::{
        atomic::{AtomicU64, Ordering},
        Mutex,
    },
    time::Duration,
};

use kiln_core::{civitai_page, huggingface};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use tauri::{
    webview::{DownloadEvent, NewWindowResponse},
    AppHandle, Emitter, LogicalPosition, LogicalSize, Manager, Rect, Runtime, Url, Webview,
    WebviewBuilder, WebviewUrl, Window,
};

/// サイトの WebView の管理。
///
/// 隠したサイトは [`CLOSE_AFTER`] たっても見せなければ閉じる（開いたままだと、見ていないサイトのページが
/// メモリを持ち続け、動画や広告のスクリプトも動き続ける）。閉じる前のページを覚えておき、次に見せるときにそこを開き直す
pub struct Browser {
    /// 表示用データ（WebView2）の場所。本体と同じ
    pub data_dir: PathBuf,
    /// 隠したサイト（ラベル → 隠した回の番号）。見せたら消す。閉じる時刻に同じ番号のままなら閉じる
    hidden: Mutex<HashMap<String, u64>>,
    /// 閉じたサイトの最後のページ（ラベル → URL）
    last_url: Mutex<HashMap<String, Url>>,
    seq: AtomicU64,
}

/// 隠したサイトを閉じるまでの時間
pub const CLOSE_AFTER: Duration = Duration::from_secs(5 * 60);

impl Browser {
    pub fn new(data_dir: PathBuf) -> Self {
        Self {
            data_dir,
            hidden: Mutex::new(HashMap::new()),
            last_url: Mutex::new(HashMap::new()),
            seq: AtomicU64::new(0),
        }
    }

    /// 隠したことを覚え、番号を返す（すでに隠していれば前の番号のまま。隠し直すたびに時間を延ばさない）。
    fn mark_hidden(&self, label: &str) -> Option<u64> {
        let mut hidden = self.hidden.lock().unwrap();
        if hidden.contains_key(label) {
            return None;
        }
        let token = self.seq.fetch_add(1, Ordering::SeqCst);
        hidden.insert(label.to_string(), token);
        Some(token)
    }

    /// 見せたので、閉じる予定をやめる。
    fn mark_shown(&self, label: &str) {
        self.hidden.lock().unwrap().remove(label);
    }

    /// 閉じる時刻になったとき、隠したままか（見せていない）。そうなら隠した印も消す。
    fn take_if_still_hidden(&self, label: &str, token: u64) -> bool {
        let mut hidden = self.hidden.lock().unwrap();
        if hidden.get(label) == Some(&token) {
            hidden.remove(label);
            true
        } else {
            false
        }
    }
}

/// サイトを隠し、[`CLOSE_AFTER`] たっても見せていなければ閉じる。
fn hide_and_schedule_close(app: &AppHandle, w: &Webview) {
    let _ = w.hide();
    let label = w.label().to_string();
    let Some(token) = app.state::<Browser>().mark_hidden(&label) else {
        return;
    };
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(CLOSE_AFTER).await;
        let browser = app.state::<Browser>();
        if !browser.take_if_still_hidden(&label, token) {
            return;
        }
        if let Some(w) = app.get_webview(&label) {
            if let Ok(url) = w.url() {
                if matches!(url.scheme(), "http" | "https") {
                    browser.last_url.lock().unwrap().insert(label.clone(), url);
                }
            }
            let _ = w.close();
        }
    });
}

/// ページに重ねるボタン（DL・保存）
const OVERLAY: &str = include_str!("browser_overlay.js");

/// ページの中の列を取りに行く。ボタンを重ねていないページ（読み込みの途中など）でも URL と題名は返す
const TAKE: &str = "(function(){var b={url:location.href,title:document.title,actions:[],keys:[]};try{var k=window.__kilnSite;return k?k.take():b}catch(e){b.error=String(e);return b}})()";

/// 画面の枠（ウィンドウの中の位置。CSS の px = 論理ピクセル）
#[derive(Debug, Clone, Copy, Deserialize)]
pub struct Bounds {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

/// サイトの名前から WebView のラベルを作る（英小文字・数字・- だけ）。
fn label_of(site: &str) -> Result<String, String> {
    let ok = !site.is_empty()
        && site.len() <= 24
        && site
            .chars()
            .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '-');
    if ok {
        Ok(format!("site-{site}"))
    } else {
        Err(format!("サイトの名前が正しくありません: {site}"))
    }
}

/// サイトの画面で開いてよい URL（http・https だけ）。「civitai.red」のように書かれたら https を補う。
pub fn web_url(raw: &str) -> Result<Url, String> {
    let s = raw.trim();
    let full = if s.contains("://") {
        s.to_string()
    } else {
        format!("https://{s}")
    };
    match Url::parse(&full) {
        Ok(u) if matches!(u.scheme(), "http" | "https") && u.host_str().is_some() => Ok(u),
        _ => Err(format!("http か https で始まる URL を入れてください: {s}")),
    }
}

/// サイトのダウンロードのうち、Kiln が ComfyUI に配置するもの。
#[derive(Debug, Clone, PartialEq, Serialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum SiteDownload {
    /// Civitai のモデルの版（`/api/download/models/<版の id>`）
    #[serde(rename_all = "camelCase")]
    CivitaiVersion { version_id: u64 },
    /// Hugging Face のモデルのファイル（`/<持ち主>/<名前>/resolve/<版>/<ファイル>`）
    #[serde(rename_all = "camelCase")]
    HfFile { repo: String, path: String },
}

const WEIGHT_EXTS: [&str; 7] = [
    ".safetensors",
    ".sft",
    ".ckpt",
    ".pt",
    ".pth",
    ".bin",
    ".gguf",
];

/// ダウンロードの URL が、Kiln で配置するモデルのものか。
pub fn site_download(url: &Url) -> Option<SiteDownload> {
    let host = url.host_str()?.to_ascii_lowercase();
    if civitai_page::is_civitai_host(&host) {
        let mut seg = url.path_segments()?.filter(|s| !s.is_empty());
        return match (seg.next(), seg.next(), seg.next(), seg.next()) {
            (Some("api"), Some("download"), Some("models"), Some(id)) => id
                .parse()
                .ok()
                .map(|version_id| SiteDownload::CivitaiVersion { version_id }),
            _ => None,
        };
    }
    if host == "huggingface.co" && url.path().contains("/resolve/") {
        let (repo, file) = huggingface::parse_repo_ref(url.as_str())?;
        let path = file?;
        let lower = path.to_ascii_lowercase();
        if WEIGHT_EXTS.iter().any(|e| lower.ends_with(e)) {
            return Some(SiteDownload::HfFile { repo, path });
        }
    }
    None
}

/// 新しいウィンドウを開こうとしたとき（target=_blank のリンク・window.open）にどうするか。
#[derive(Debug, Clone, PartialEq)]
pub enum NewWindow {
    /// 同じ画面で開く（別のウィンドウを増やさない）
    Here,
    /// 小さな窓のまま開く（ログインの窓など。開いた元のページとやりとりするため）
    Popup,
    Deny,
}

/// ログインに使われる窓の行き先。ここは小さな窓で開く。
const LOGIN_HOSTS: [&str; 15] = [
    "accounts.google.com",
    "discord.com",
    "github.com",
    "x.com",
    "twitter.com",
    "appleid.apple.com",
    "facebook.com",
    "login.microsoftonline.com",
    "login.live.com",
    "reddit.com",
    "access.line.me",
    "patreon.com",
    "id.twitch.tv",
    "accounts.pixiv.net",
    "oauth.secure.pixiv.net",
];

pub fn decide_new_window(url: &Url, sized: bool) -> NewWindow {
    match url.scheme() {
        "http" | "https" => {}
        // ログインの窓を空のページで開いてから移るサイトがある
        "about" => return NewWindow::Popup,
        _ => return NewWindow::Deny,
    }
    let host = url.host_str().unwrap_or("").to_ascii_lowercase();
    let login = LOGIN_HOSTS
        .iter()
        .any(|h| host == *h || host.ends_with(&format!(".{h}")));
    if sized || login {
        NewWindow::Popup
    } else {
        NewWindow::Here
    }
}

fn builder(app: &AppHandle, label: &str, data_dir: PathBuf) -> WebviewBuilder<tauri::Wry> {
    let blank: Url = "about:blank".parse().expect("固定の URL");
    let on_window = app.clone();
    let on_window_label = label.to_string();
    let on_download = app.clone();
    WebviewBuilder::new(label, WebviewUrl::External(blank))
        .data_directory(data_dir)
        .initialization_script(OVERLAY)
        // ファイルのドラッグを Kiln が受け取らない（サイトの中のドラッグをそのまま動かす）
        .disable_drag_drop_handler()
        // Ctrl+ホイールでサイトを拡大・縮小できる
        .zoom_hotkeys_enabled(true)
        .on_new_window(move |url, features| {
            let sized = features.size().is_some() || features.position().is_some();
            match decide_new_window(&url, sized) {
                NewWindow::Here => {
                    // 窓を開く知らせの中では移らず、あとで移る
                    let app = on_window.clone();
                    let label = on_window_label.clone();
                    tauri::async_runtime::spawn(async move {
                        if let Some(w) = app.get_webview(&label) {
                            let _ = w.navigate(url);
                        }
                    });
                    NewWindowResponse::Deny
                }
                NewWindow::Popup => NewWindowResponse::Allow,
                NewWindow::Deny => NewWindowResponse::Deny,
            }
        })
        .on_download(move |_, event| match event {
            DownloadEvent::Requested { url, .. } => match site_download(&url) {
                Some(d) => {
                    let _ = on_download.emit("site-download", d);
                    false
                }
                None => true,
            },
            _ => true,
        })
}

fn place(w: &Webview, b: Bounds) -> Result<(), String> {
    if b.width < 1.0 || b.height < 1.0 {
        return w.hide().map_err(|e| e.to_string());
    }
    w.set_bounds(Rect {
        position: LogicalPosition::new(b.x, b.y).into(),
        size: LogicalSize::new(b.width, b.height).into(),
    })
    .map_err(|e| e.to_string())
}

fn site_webview(app: &AppHandle, site: &str) -> Result<Option<Webview>, String> {
    Ok(app.get_webview(&label_of(site)?))
}

/// サイト（子の WebView）を重ねる Kiln のウィンドウ。
///
/// `get_webview_window("main")` では探さない。Tauri は、ウィンドウの中の WebView がすべてウィンドウと同じ名前のときだけ
/// WebviewWindow として返すので、サイトを 1 つ開いた（子の WebView を足した）あとは見つからなくなる。
fn main_window<R: Runtime>(app: &AppHandle<R>) -> Result<Window<R>, String> {
    app.get_window("main").ok_or_else(|| "Kiln のウィンドウが見つかりません".into())
}

/// サイトを見せる（なければ作る）。ほかのサイトは隠す。`url` を渡すとそこへ移る。
pub async fn show(app: &AppHandle, site: &str, url: Option<String>, b: Bounds) -> Result<(), String> {
    let label = label_of(site)?;
    let target = url.as_deref().map(web_url).transpose()?;
    let window = main_window(app)?;
    for w in window.webviews() {
        if w.label() != label && w.label().starts_with("site-") {
            hide_and_schedule_close(app, &w);
        }
    }
    let browser = app.state::<Browser>();
    browser.mark_shown(&label);
    let w = match app.get_webview(&label) {
        Some(w) => {
            if let Some(t) = target {
                w.navigate(t).map_err(|e| e.to_string())?;
            }
            w
        }
        None => {
            // 長く見ていなくて閉じたサイトは、閉じる前のページを開き直す
            let reopen = browser.last_url.lock().unwrap().remove(&label);
            let start = target.or(reopen).ok_or("開くページがありません")?;
            let dir = browser.data_dir.clone();
            let w = window
                .add_child(
                    builder(app, &label, dir),
                    LogicalPosition::new(b.x, b.y),
                    LogicalSize::new(b.width.max(1.0), b.height.max(1.0)),
                )
                .map_err(|e| format!("サイトを開けませんでした: {e}"))?;
            w.navigate(start).map_err(|e| e.to_string())?;
            w
        }
    };
    place(&w, b)?;
    if b.width >= 1.0 && b.height >= 1.0 {
        w.show().map_err(|e| e.to_string())?;
    }
    Ok(())
}

/// 見せているサイトの位置と大きさを変える。
pub fn bounds(app: &AppHandle, site: &str, b: Bounds) -> Result<(), String> {
    match site_webview(app, site)? {
        Some(w) => place(&w, b),
        None => Ok(()),
    }
}

/// サイトをすべて隠す（ほかの画面へ移ったとき・ダイアログを出すとき）。
/// 隠したまま [`CLOSE_AFTER`] たったサイトは閉じる（ダイアログを出している間の隠し方は [`bounds`] の大きさ 0 で、こちらは使わない）。
pub fn hide_all(app: &AppHandle) {
    for (label, w) in app.webviews() {
        if label.starts_with("site-") {
            hide_and_schedule_close(app, &w);
        }
    }
}

/// 戻る・進む・読み直す。
pub fn go(app: &AppHandle, site: &str, action: &str) -> Result<(), String> {
    let Some(w) = site_webview(app, site)? else {
        return Ok(());
    };
    match action {
        // ページの中の history.back() は、読み込み中やページのスクリプトが忙しいと届かないことがあるので、
        // WebView2 の GoBack・GoForward を使う（読み込みの途中でも、その読み込みをやめて戻る）
        "back" => return native_nav(&w, true),
        "forward" => return native_nav(&w, false),
        "reload" => w.reload(),
        _ => return Err(format!("知らない操作です: {action}")),
    }
    .map_err(|e| e.to_string())
}

#[cfg(windows)]
fn native_nav<R: Runtime>(w: &Webview<R>, back: bool) -> Result<(), String> {
    w.with_webview(move |pw| {
        // 戻れないときの GoBack は何もしない
        // SAFETY: WebView2 の呼び出しは、with_webview が渡す画面のスレッドで行う
        unsafe {
            if let Ok(core) = pw.controller().CoreWebView2() {
                let _ = if back { core.GoBack() } else { core.GoForward() };
            }
        }
    })
    .map_err(|e| e.to_string())
}

#[cfg(not(windows))]
fn native_nav<R: Runtime>(w: &Webview<R>, back: bool) -> Result<(), String> {
    w.eval(if back { "history.back()" } else { "history.forward()" })
        .map_err(|e| e.to_string())
}

pub fn navigate(app: &AppHandle, site: &str, url: &str) -> Result<(), String> {
    let target = web_url(url)?;
    match site_webview(app, site)? {
        Some(w) => w.navigate(target).map_err(|e| e.to_string()),
        None => Err("サイトがまだ開いていません".into()),
    }
}

/// 見ているページ（URL・題名）と、押されたボタン・重ねたボタンの一覧を取る。
pub async fn poll(app: &AppHandle, site: &str) -> Result<Value, String> {
    let Some(w) = site_webview(app, site)? else {
        return Ok(Value::Null);
    };
    let (tx, rx) = tokio::sync::oneshot::channel::<String>();
    let tx = Mutex::new(Some(tx));
    w.eval_with_callback(TAKE, move |json| {
        if let Some(tx) = tx.lock().unwrap().take() {
            let _ = tx.send(json);
        }
    })
    .map_err(|e| e.to_string())?;
    let page = tokio::time::timeout(Duration::from_secs(2), rx)
        .await
        .ok()
        .and_then(|r| r.ok())
        .and_then(|json| serde_json::from_str::<Value>(&json).ok())
        .filter(Value::is_object);
    Ok(page.unwrap_or_else(|| {
        // 読み込みの途中などでページが答えないときは、URL だけ
        let url = w.url().map(|u| u.to_string()).unwrap_or_default();
        serde_json::json!({ "url": url, "title": "", "actions": [], "keys": [] })
    }))
}

/// ページの入力欄に、クリップボードの文字を貼り付ける（ページの右クリックの「貼り付け」）。
/// ページからはクリップボードを読めないので、Kiln が読んで渡す。右クリックした欄に入る
pub fn paste(app: &AppHandle, site: &str, text: &str) -> Result<(), String> {
    let Some(w) = site_webview(app, site)? else {
        return Ok(());
    };
    let json = serde_json::to_string(text).map_err(|e| e.to_string())?;
    w.eval(format!("window.__kilnSite&&window.__kilnSite.paste&&window.__kilnSite.paste({json})"))
        .map_err(|e| e.to_string())
}

/// ページのボタンの状態（手持ち・DL 中・保存済み）を渡す。
pub fn push(app: &AppHandle, site: &str, state: &Value) -> Result<(), String> {
    let Some(w) = site_webview(app, site)? else {
        return Ok(());
    };
    let json = serde_json::to_string(state).map_err(|e| e.to_string())?;
    w.eval(format!(
        "window.__kilnSite&&window.__kilnSite.state({json})"
    ))
    .map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn u(s: &str) -> Url {
        Url::parse(s).unwrap()
    }

    #[test]
    fn closes_only_sites_left_hidden() {
        let b = Browser::new(PathBuf::new());
        let first = b.mark_hidden("site-civitai").unwrap();
        assert_eq!(b.mark_hidden("site-civitai"), None, "隠し直しても閉じる時刻は延ばさない");
        // 見せたら、前に隠したときの予定では閉じない
        b.mark_shown("site-civitai");
        assert!(!b.take_if_still_hidden("site-civitai", first));
        // また隠して、そのまま時刻になったら閉じる（1 度だけ）
        let second = b.mark_hidden("site-civitai").unwrap();
        assert!(!b.take_if_still_hidden("site-civitai", first), "古い予定は無視する");
        assert!(b.take_if_still_hidden("site-civitai", second));
        assert!(!b.take_if_still_hidden("site-civitai", second));
    }

    #[test]
    fn site_labels_are_strict() {
        assert_eq!(label_of("civitai").unwrap(), "site-civitai");
        assert!(label_of("main").is_ok());
        assert!(label_of("").is_err());
        assert!(label_of("../x").is_err());
        assert!(label_of("Civitai").is_err());
    }

    #[test]
    fn opens_only_web_urls() {
        assert_eq!(web_url("civitai.red/models").unwrap().as_str(), "https://civitai.red/models");
        assert_eq!(web_url(" https://huggingface.co ").unwrap().as_str(), "https://huggingface.co/");
        assert!(web_url("file:///C:/Windows").is_err());
        assert!(web_url("javascript:alert(1)").is_err());
        assert!(web_url("").is_err());
    }

    #[test]
    fn takes_over_model_downloads() {
        assert_eq!(
            site_download(&u("https://civitai.red/api/download/models/2883731?type=Model&format=SafeTensor")),
            Some(SiteDownload::CivitaiVersion { version_id: 2883731 })
        );
        assert_eq!(
            site_download(&u("https://huggingface.co/someone/model-x/resolve/main/lora/style.safetensors?download=true")),
            Some(SiteDownload::HfFile { repo: "someone/model-x".into(), path: "lora/style.safetensors".into() })
        );
        // モデル以外（画像・README）や、ほかのサイトはそのまま
        assert_eq!(site_download(&u("https://huggingface.co/someone/model-x/resolve/main/README.md")), None);
        assert_eq!(site_download(&u("https://civitai.red/images/1")), None);
        assert_eq!(site_download(&u("https://example.com/api/download/models/1")), None);
    }

    #[test]
    fn keeps_links_in_the_same_view() {
        assert_eq!(decide_new_window(&u("https://civitai.red/models/1"), false), NewWindow::Here);
        assert_eq!(decide_new_window(&u("https://www.patreon.com/someone"), false), NewWindow::Popup);
        assert_eq!(decide_new_window(&u("https://accounts.google.com/o/oauth2"), false), NewWindow::Popup);
        assert_eq!(decide_new_window(&u("https://example.com/share"), true), NewWindow::Popup);
        assert_eq!(decide_new_window(&u("about:blank"), false), NewWindow::Popup);
        assert_eq!(decide_new_window(&u("ms-settings:privacy"), false), NewWindow::Deny);
    }
}
