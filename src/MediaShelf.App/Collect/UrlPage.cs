using MediaShelf.Collecting;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.Collect.Downloads;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using MediaShelf.App.Collect.Ui;
using Button = MediaShelf.App.Collect.Ui.Button;
using TextBox = MediaShelf.App.Collect.Ui.TextBox;

namespace MediaShelf.App.Collect;

/// <summary>
/// 「URL から保存」：ブラウザのようにアドレス欄に URL を入れてページを開き、ページの右下の「この動画を保存」で保存する。
/// 保存はまず yt-dlp に URL を渡し、対応していなければ見えないブラウザでページの中の動画を探す（DownloadService.RunWebAsync）。
/// 対応済みのサイト（Rule34Video など）の作品ページなら、そのサイトの保存方法を使う。
/// </summary>
public sealed class UrlPage : UserControl
{
    readonly Store store;
    readonly DownloadService downloads;
    readonly Action<string> status;
    readonly WebView2 view = new();
    /// <summary>ページの読み込み中の印（2026-11-12）。</summary>
    readonly Views.LoadingIndicator pageLoading = new() { Diameter = 16, Margin = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBox address;
    readonly Button back, forward, folderButton, returnButton;
    /// <summary>作者の画面などから開いたときの戻り先。</summary>
    readonly ReturnPoint returnPoint;
    readonly string? home;
    int blocked;

    /// <summary>登録したサイトのトップページ（「URL から保存」は null）。</summary>
    public string? Home => home;

    /// <summary>サイドバーから外したとき、ブラウザを閉じる。</summary>
    public void Close() => view.Dispose();

    /// <summary>サイトのアイコン（PNG）が分かったとき（登録したサイトのみ）。</summary>
    public event Action<byte[]>? FaviconLoaded;

    /// <summary>「作者に登録」を押したとき（開いているページの URL とタイトル）。</summary>
    public event Action<string, string?>? RegisterCreatorRequested;

    /// <summary>次にこの画面を出したときに開くページ（作者の画面から開いたとき）。</summary>
    string? pendingUrl;

    /// <summary>
    /// ページを開く（作者の画面の「開く」から）。「URL から保存」は画面を出すたびに最初の画面に戻すので、
    /// 隠れているあいだに呼ばれたら、次に出したときにこのページを開く。
    /// </summary>
    public void OpenUrl(string url) => OpenUrl(url, null, null);

    /// <summary>
    /// ページを開く。<paramref name="onReturn"/> を渡すと、開いた最初のページで「戻る」を押したときに元の画面（作者の画面など）に戻る。
    /// </summary>
    public void OpenUrl(string url, string? label, Action? onReturn)
    {
        if (!WebVideo.IsValidUrl(url, out var u)) return;
        if (label != null && onReturn != null) returnPoint.Arm(label, onReturn);
        else returnPoint.Clear();
        if (IsVisible && view.CoreWebView2 != null) { view.CoreWebView2.Navigate(u); return; }
        pendingUrl = u;
    }

    /// <param name="home">サイドバーに登録したサイトのトップページ。null なら「URL から保存」（開くたびに最初の画面に戻す）。</param>
    public UrlPage(Store store, DownloadService downloads, Action<string> status, string? home = null)
    {
        this.home = home;
        this.store = store;
        this.downloads = downloads;
        this.status = status;
        WebViewSleep.Attach(this, view); // 2026-11-17: 見ていないあいだはページを眠らせる

        returnPoint = new ReturnPoint(() => view.CoreWebView2);
        back = ToolButton(SymbolRegular.ArrowLeft24, "戻る", async () =>
        {
            if (await returnPoint.TryReturnAsync()) return;
            if (view.CoreWebView2?.CanGoBack == true) view.CoreWebView2.GoBack();
        });
        // 作者の画面などから開いたときだけ出す。押すと開いた元の画面に戻る
        returnButton = new Button { Icon = new SymbolIcon(SymbolRegular.ArrowHookUpLeft24), Margin = new Thickness(0, 0, 6, 0), Visibility = Visibility.Collapsed };
        returnButton.Click += (_, _) => returnPoint.ReturnNow();
        returnPoint.Changed += () =>
        {
            returnButton.Visibility = returnPoint.ButtonVisibility;
            returnButton.Content = $"{returnPoint.Label}に戻る";
            returnButton.ToolTip = $"{returnPoint.Label}の画面に戻る";
            back.IsEnabled = view.CoreWebView2?.CanGoBack == true || returnPoint.Armed;
        };
        forward = ToolButton(SymbolRegular.ArrowRight24, "進む", () => { if (view.CoreWebView2?.CanGoForward == true) view.CoreWebView2.GoForward(); });
        back.IsEnabled = forward.IsEnabled = false;
        var reload = ToolButton(SymbolRegular.ArrowClockwise24, "再読み込み", () => view.CoreWebView2?.Reload());

        address = new TextBox
        {
            PlaceholderText = "動画のページの URL を入れて Enter（例：https://example.com/watch/12345）",
            Icon = new SymbolIcon(SymbolRegular.Globe24),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
        };
        address.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; Go(address.Text); } };
        address.GotKeyboardFocus += (_, _) => address.Dispatcher.BeginInvoke(address.SelectAll);

        var save = new Button
        {
            Content = "このページの動画を保存", Appearance = ControlAppearance.Primary, Icon = new SymbolIcon(SymbolRegular.ArrowDownload24),
            ToolTip = "ページの右下のボタンと同じです", Margin = new Thickness(0, 0, 6, 0),
        };
        save.Click += (_, _) => SaveCurrent();
        var register = new Button
        {
            Content = "作者に登録", Icon = new SymbolIcon(SymbolRegular.PersonAdd24), Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "開いている作者のページ（pixiv・FANZA の女優ページなど）を、作者の一覧に登録する",
        };
        register.Click += (_, _) =>
        {
            var src = view.CoreWebView2?.Source;
            if (!WebVideo.IsValidUrl(src, out var current)) { status("作者のページを開いてから押してください。"); return; }
            RegisterCreatorRequested?.Invoke(current, view.CoreWebView2?.DocumentTitle);
        };
        folderButton = new Button { Icon = new SymbolIcon(SymbolRegular.Folder24) };
        folderButton.Click += (_, _) => PickFolder();
        var open = ToolButton(SymbolRegular.FolderOpen24, "保存先を開く", OpenFolder);

        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(returnButton);
        left.Children.Add(back);
        left.Children.Add(forward);
        left.Children.Add(reload);
        left.Children.Add(pageLoading);
        if (home != null) left.Children.Add(ToolButton(SymbolRegular.Home24, "トップページ", () => view.CoreWebView2?.Navigate(home)));
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(register);
        right.Children.Add(save);
        right.Children.Add(folderButton);
        right.Children.Add(open);
        DockPanel.SetDock(left, Dock.Left);
        var go = new DockPanel();
        go.Children.Add(left);
        go.Children.Add(address);
        // 入りきらない幅では、右のボタンを下の段に回す（2026-12-15: 窓を狭くすると URL の欄が消えていた）
        var bar = new Views.EndsPanel { Margin = new Thickness(0, 0, 0, 8), FirstMinWidth = 380 };
        bar.Children.Add(go);
        bar.Children.Add(right);

        var root = new DockPanel { Margin = new Thickness(4, 4, 4, 0) };
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(view);
        Content = root;

        downloads.Changed += (src, id) => { if (IsVisible && CurrentItem() is { } c && c.Source == src && c.Id == id) PushState(); };
        downloads.ProgressChanged += (src, id) => { if (IsVisible && CurrentItem() is { } c && c.Source == src && c.Id == id) PushState(); };
        RefreshFolder();
    }

    static Button ToolButton(SymbolRegular icon, string tip, Action click)
    {
        var b = new Button { Icon = new SymbolIcon(icon), Appearance = ControlAppearance.Transparent, ToolTip = tip, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 2, 0) };
        b.Click += (_, _) => click();
        return b;
    }

    public async Task InitializeAsync(CoreWebView2Environment env)
    {
        await view.EnsureCoreWebView2Async(env);
        var core = view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(ButtonScript);
        // 他の画面に切り替えたら動画を止める（プレーヤーの枠の中も）
        await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaPause.Script);
        core.WebMessageReceived += OnWebMessage;
        // 広告対策：別サイトのポップアップは開かない。利用者が押していない、別サイトへのページ全体の移動は止める
        core.NewWindowRequested += (_, a) =>
        {
            if (StreamCapture.IsSameSite(a.Uri, core.Source)) { a.Handled = true; core.Navigate(a.Uri); return; }
            Blocked();
            // 広告の窓が開けないと再生ボタンが効かないプレーヤーがあるので、見えない受け皿の窓を渡す（広告は読み込まない）
            PopupSink.Swallow(core, a, this);
        };
        ExternalLaunch.OnlyWhenClicked(core); // 広告が外のブラウザーを開くのを止める
        core.NavigationStarting += (_, a) =>
        {
            if (a.IsUserInitiated || a.IsRedirected || core.Source.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                || StreamCapture.IsSameSite(a.Uri, core.Source) || a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return;
            a.Cancel = true;
            Blocked();
        };
        // ページの中のファイルのリンク（mp4 など）を直接押したときも、保存先とダウンロード一覧にそろえる
        core.DownloadStarting += (_, a) => downloads.Adopt(a, Sources.Web, null, core.Source, core.DocumentTitle);
        core.SourceChanged += (_, _) =>
        {
            if (!address.IsKeyboardFocusWithin) address.Text = core.Source.StartsWith("about:") ? "" : core.Source;
        };
        core.HistoryChanged += (_, _) => { back.IsEnabled = core.CanGoBack || returnPoint.Armed; forward.IsEnabled = core.CanGoForward; };
        // ページの読み込み中の印（2026-11-12）。上で止めた移動では出さない
        core.NavigationStarting += (_, a) => { if (!a.Cancel) pageLoading.IsActive = true; };
        core.NavigationCompleted += (_, e) =>
        {
            pageLoading.IsActive = false;
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) status("ページを読み込めませんでした：" + e.WebErrorStatus);
            PushState();
            returnPoint.OnNavigationCompleted();
        };
        if (home != null)
        {
            // 登録したサイト：トップページを開き、タブを切り替えても見ていたページのまま
            core.FaviconChanged += async (_, _) =>
            {
                if (!StreamCapture.IsSameSite(core.Source, home)) return;
                try
                {
                    using var png = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                    if (png is null) return;
                    using var ms = new MemoryStream();
                    await png.CopyToAsync(ms);
                    if (ms.Length > 0) FaviconLoaded?.Invoke(ms.ToArray());
                }
                catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or InvalidOperationException) { }
            };
            core.Navigate(home);
            return;
        }
        // 前回のページは覚えず、開くたびに最初の画面から（他の画面から戻ってきたときも空にする）
        if (pendingUrl is { } first) { pendingUrl = null; core.Navigate(first); }
        else core.NavigateToString(StartPage);
        IsVisibleChanged += (_, e) =>
        {
            // ほかの画面に切り替えたら、戻り先は忘れる
            if (e.NewValue is false) returnPoint.Clear();
            if (e.NewValue is not true || view.CoreWebView2 is null) return;
            if (pendingUrl is { } next)
            {
                pendingUrl = null;
                view.CoreWebView2.Navigate(next);
                return;
            }
            address.Text = "";
            view.CoreWebView2.NavigateToString(StartPage);
            address.Focus();
        };
    }

    void Go(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        if (!text.Contains("://")) text = "https://" + text;
        if (!WebVideo.IsValidUrl(text, out var url)) { status("URL を入れてください（https:// から始まるもの）。"); return; }
        view.CoreWebView2?.Navigate(url);
        view.Focus();
    }

    void Blocked() => status($"別サイトへの移動・ポップアップをブロックしました（このセッションで{++blocked}件）。");

    /// <summary>今のページの保存先の提供元と作品ID（対応済みのサイトの作品ページなら、そのサイト）。</summary>
    (string Source, string Id, string Url)? CurrentItem()
    {
        var src = view.CoreWebView2?.Source;
        if (!WebVideo.IsValidUrl(src, out var url)) return null;
        return Sources.TryParseUrl(url, out var s, out var id) ? (s, id, url) : (Sources.Web, WebVideo.IdFor(url), url);
    }

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // 今表示しているページ（一番外の枠）からの「保存」だけを受け付ける
        if (view.CoreWebView2 is null || e.Source != view.CoreWebView2.Source) return;
        try
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() != "download") return;
            var thumb = root.TryGetProperty("thumb", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            SaveCurrent(thumb);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException) { }
    }

    void SaveCurrent(string? thumb = null)
    {
        if (CurrentItem() is not var (source, id, url)) { status("保存したい動画のページを開いてください。"); return; }
        if (!(Uri.TryCreate(thumb, UriKind.Absolute, out var tu) && tu.Scheme is "https" or "http" && thumb!.Length <= 2000)) thumb = null;
        var title = view.CoreWebView2?.DocumentTitle;
        if (string.IsNullOrWhiteSpace(title)) title = null;
        if (source != Sources.Web) store.MarkReviewed(source, id, url, title);
        var result = downloads.Enqueue(source, id, url, title, thumbnailUrl: thumb);
        status(result switch
        {
            EnqueueResult.Added => $"保存を予約しました：{title ?? url}" + (source != Sources.Web ? $"（{Sources.DisplayName(source)} として保存します）" : ""),
            EnqueueResult.AlreadyQueued => "すでに保存待ちに入っています。",
            EnqueueResult.AlreadySaved => "保存済みのため、保存しませんでした：" + (title ?? url),
            _ => "以前「取得できない」と分かったページです。ダウンロード画面の再試行から、もう一度試せます。",
        });
        PushState();
    }

    /// <summary>ページの右下のボタンに、保存の状態（保存済み・待機中・進み具合）を送る。</summary>
    void PushState()
    {
        if (view.CoreWebView2 is null || CurrentItem() is not var (source, id, _)) return;
        var job = downloads.Find(source, id);
        var saved = store.GetItem(source, id)?.Saved == true && job is not { IsActive: true };
        var state = saved ? "saved"
            : job?.State is DownloadState.Waiting or DownloadState.Preparing ? "queued"
            : job?.State == DownloadState.Downloading ? "busy"
            : job?.State == DownloadState.Failed ? "failed" : "none";
        view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "state", state, p = job?.State == DownloadState.Downloading ? (int?)Math.Max(0, (int)job.Progress) : null }));
    }

    public void RefreshFolder()
    {
        var folder = FileNames.ResolveSaveFolder(store, Sources.Web);
        folderButton.Content = folder is null ? "保存先を選ぶ" : Path.GetFileName(Path.GetDirectoryName(folder.TrimEnd('\\')) ?? folder) + "\\web";
        folderButton.ToolTip = (folder is null ? "保存先が未設定です" : "保存先：" + folder) + "\nクリックで変更";
        folderButton.Appearance = folder is null ? ControlAppearance.Caution : ControlAppearance.Secondary;
    }

    void PickFolder()
    {
        var current = FileNames.ResolveFolder(store, Sources.Web);
        var dialog = new OpenFolderDialog { Title = "「URL から保存」の保存先を選ぶ" };
        if (current != null && Directory.Exists(current)) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Web), dialog.FolderName);
        RefreshFolder();
        status("「URL から保存」の保存先を変更しました：" + FileNames.ResolveSaveFolder(store, Sources.Web));
    }

    void OpenFolder()
    {
        var folder = FileNames.ResolveSaveFolder(store, Sources.Web) is { } site && Directory.Exists(site) ? site : FileNames.ResolveFolder(store, Sources.Web);
        if (folder is null || !Directory.Exists(folder)) { status("保存先が未設定か、フォルダが見つかりません。"); return; }
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    const string StartPage = """
        <!doctype html><meta charset="utf-8">
        <style>
          :root { color-scheme: dark; }
          body { margin: 0; height: 100vh; display: grid; place-items: center; background: #202022; color: #FFFFFF;
                 font: 15px/1.7 "Segoe UI", "Yu Gothic UI", sans-serif; }
          main { max-width: 560px; padding: 24px; }
          h1 { font-size: 20px; margin: 0 0 10px; }
          p { margin: 6px 0; color: #AEAEB2; }
          b { color: #FFFFFF; font-weight: 600; }
        </style>
        <main>
          <h1>URL から保存</h1>
          <p>上のアドレス欄に動画のページの URL を入れて Enter を押すと、ここにページが開きます。</p>
          <p>ページの右下の <b>この動画を保存</b> を押すと保存します。再生しなくても大丈夫です。</p>
          <p>yt-dlp が対応しているサイトはそのまま、対応していないサイトはページの中の動画（m3u8 など）を探して保存します（ffmpeg が必要）。</p>
        </main>
        """;

    /// <summary>ページの右下に出す「この動画を保存」ボタン（一番外の枠だけ）。サイトの CSS の影響を受けないよう別のレイヤーに描く。</summary>
    const string ButtonScript = """
        (() => {
          'use strict';
          if (window.top !== window || window.__hiroiWeb || !/^https?:$/.test(location.protocol)) return;
          window.__hiroiWeb = true;
          const send = (m) => { try { window.chrome.webview.postMessage(JSON.stringify(m)); } catch { } };
          // サイトに重ねるボタン（overlay.js）と同じ形と配色（2026-11-15 ユーザー希望「全ての画面でボタンのUIを統一」）
          const STROKE = 'fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"';
          const ICON = `<svg viewBox="0 0 24 24"><g class="ar"><path d="M12 4V15.5M7 10.5L12 15.5L17 10.5" ${STROKE}/></g><path d="M5 20H19" ${STROKE}/></svg>`;
          const SAVED = `<svg viewBox="0 0 24 24"><path d="M5 12.5L9.5 17L19 7.5" ${STROKE} stroke-width="2.2"/></svg>`;
          const LABEL = { none: 'この動画を保存', queued: '保存待ち…', busy: '保存中', saved: '保存済み', failed: '失敗（もう一度保存）' };
          let btn;
          function mount() {
            if (btn || !document.body) return;
            const host = document.createElement('div');
            host.style.cssText = 'position:fixed;right:18px;bottom:18px;z-index:2147483647;';
            const root = host.attachShadow({ mode: 'closed' });
            root.innerHTML = `<style>
              button { display: inline-flex; align-items: center; gap: 7px; height: 40px; padding: 0 16px 0 12px; border-radius: 999px;
                border: 1px solid rgba(255,255,255,.22); background: rgba(28,28,30,.9); color: #FFFFFF; cursor: pointer;
                font: 700 14px/1 "Yu Gothic UI", "Segoe UI", sans-serif; box-shadow: 0 4px 16px rgba(0,0,0,.45);
                transition: background-color .15s, border-color .15s, color .15s, transform .1s; }
              button:hover { background: #0A84FF; border-color: #0A84FF; }
              button:active { transform: scale(.97); }
              button.saved { background: rgba(28,28,30,.9); color: #30D158; border-color: #30D158; }
              button.busy, button.queued { background: rgba(10,132,255,.94); border-color: #0A84FF; }
              button.failed { background: rgba(255,69,58,.94); border-color: #FF453A; }
              svg { width: 18px; height: 18px; }
              .ar { transition: transform .15s ease-out; }
              button:hover .ar { transform: translateY(2px); }
            </style><button title="MediaShelf で保存">${ICON}<span>${LABEL.none}</span></button>`;
            btn = root.querySelector('button');
            for (const t of ['pointerdown', 'mousedown', 'mouseup']) btn.addEventListener(t, (e) => e.stopPropagation(), true);
            btn.addEventListener('click', (e) => {
              e.preventDefault(); e.stopPropagation();
              const og = document.querySelector('meta[property="og:image"]')?.content || '';
              send({ type: 'download', thumb: og });
            }, true);
            document.documentElement.appendChild(host);
          }
          function setState(s, p) {
            mount();
            if (!btn) return;
            btn.className = s;
            btn.querySelector('svg').outerHTML = s === 'saved' ? SAVED : ICON;
            btn.querySelector('span').textContent = s === 'busy' && p != null ? `保存中 ${p}%` : (LABEL[s] || LABEL.none);
          }
          try { window.chrome.webview.addEventListener('message', (e) => { const m = e.data; if (m && m.type === 'state') setState(m.state, m.p); }); } catch { }
          if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', mount); else mount();
        })();
        """;
}
