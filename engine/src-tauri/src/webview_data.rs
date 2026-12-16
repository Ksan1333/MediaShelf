//! 表示用データ（WebView2 のユーザーデータ。localStorage・Cookie・キャッシュなど）の置き場。
//! `%USERPROFILE%\.ksanhub\<アプリ>\webview` に置く（自作アプリのデータをまとめる場所）。
//! 前の場所（`%LOCALAPPDATA%\<identifier>\EBWebView`）にあれば、初めて開いたときにフォルダーごと移す（同じドライブなので名前を変えるだけ）。
//! 前回の WebView2 がまだ終わっていないなどで移せなければ、今回は前の場所を使い、次に開いたときにまた試す。
//! 画面の場所（origin）は変わらないので、localStorage などはそのまま読める。

use std::{
    fs,
    path::{Path, PathBuf},
};

use tauri::Manager;

/// WebView2 に渡すユーザーデータの場所。WebView2 はこの中に `EBWebView` を作る。
/// `target` は新しい場所、`legacy` は Tauri の既定（app_local_data_dir）。
pub fn resolve(target: &Path, legacy: &Path) -> PathBuf {
    let old = legacy.join("EBWebView");
    let new = target.join("EBWebView");
    if new.exists() || !old.exists() {
        return target.to_path_buf();
    }
    if fs::create_dir_all(target).is_ok() && fs::rename(&old, &new).is_ok() {
        let _ = fs::remove_dir(legacy); // 空になったときだけ消える
        return target.to_path_buf();
    }
    legacy.to_path_buf()
}

/// `tauri.conf.json` で `"create": false` にした画面を、表示用データの場所を指定して作る。
pub fn create_windows(app: &tauri::App, app_name: &str) -> tauri::Result<PathBuf> {
    let target = crate::ksan_home(&app.path().home_dir()?).join(app_name).join("webview");
    let dir = resolve(&target, &app.path().app_local_data_dir()?);
    for config in app.config().app.windows.iter().filter(|w| !w.create) {
        tauri::WebviewWindowBuilder::from_config(app.handle(), config)?
            .data_directory(dir.clone())
            .build()?;
    }
    Ok(dir)
}

#[cfg(test)]
mod tests {
    use super::resolve;
    use std::fs;

    fn temp(name: &str) -> std::path::PathBuf {
        let dir = std::env::temp_dir().join(format!("webview-data-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn moves_the_old_webview_data_once() {
        let root = temp("move");
        let legacy = root.join("Local").join("com.example.app");
        fs::create_dir_all(legacy.join("EBWebView").join("Default")).unwrap();
        fs::write(legacy.join("EBWebView").join("Default").join("ls"), "kept").unwrap();
        let target = root.join(".ksanhub").join("App").join("webview");

        assert_eq!(resolve(&target, &legacy), target);
        assert_eq!(fs::read_to_string(target.join("EBWebView").join("Default").join("ls")).unwrap(), "kept");
        assert!(!legacy.exists()); // 空になった前の場所は消える
        assert_eq!(resolve(&target, &legacy), target); // 2 回目は何もしない
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn keeps_other_files_in_the_old_place() {
        let root = temp("keep");
        let legacy = root.join("Local").join("com.example.app");
        fs::create_dir_all(legacy.join("EBWebView")).unwrap();
        fs::create_dir_all(legacy.join("other")).unwrap();
        let target = root.join(".ksanhub").join("App").join("webview");

        assert_eq!(resolve(&target, &legacy), target);
        assert!(target.join("EBWebView").exists());
        assert!(legacy.join("other").exists());
        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn new_install_uses_the_new_place() {
        let root = temp("new");
        let target = root.join(".ksanhub").join("App").join("webview");
        assert_eq!(resolve(&target, &root.join("none")), target);
        let _ = fs::remove_dir_all(&root);
    }
}
