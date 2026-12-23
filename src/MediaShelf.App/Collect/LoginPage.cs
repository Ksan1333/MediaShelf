using System.Windows.Controls;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>
/// YouTube のログインのページ（2026-12-17。前は「URL から保存」で開いていたが、ユーザー「URLから保存は消そう」でなくした）。
/// サイトの画面と同じログインのブラウザーで Google のページを開くだけで、保存のボタンは付けない。サイトの帯には並べない。
/// </summary>
internal sealed class LoginPage : UserControl, ISiteScreen
{
    readonly WebView2 view = new();
    readonly Action back;
    readonly Action<string> status;
    string url = YtDlpDownload.LoginUrl;

    public LoginPage(Action back, Action<string> status)
    {
        (this.back, this.status) = (back, status);
        var frame = new BrowserFrame(view);
        Content = frame;
        WebViewSleep.Attach(frame, view); // 見ていないあいだはページを眠らせる
    }

    public event Action? Changed;

    public void Open(string address)
    {
        url = address;
        view.CoreWebView2?.Navigate(address);
    }

    public string Address => view.CoreWebView2?.Source is { } at && !at.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ? at : "";
    public bool CanGoBack => true;
    public bool CanGoForward => view.CoreWebView2?.CanGoForward == true;
    public bool IsLoading { get; private set; }
    public string? ReturnLabel => "YouTube";
    public PageBarState? Page => new(SitePageKind.None);
    public bool IsList => false;
    public bool CanFinish => false;
    public string ItemLabel => "";
    public bool NeedsFolder => false;
    public string FolderText => "";

    public void GoBack()
    {
        if (view.CoreWebView2?.CanGoBack == true) view.CoreWebView2.GoBack();
        else back();
    }

    public void GoForward() { if (CanGoForward) view.CoreWebView2.GoForward(); }
    public void Reload() => view.CoreWebView2?.Reload();
    public void ReturnNow() => back();
    public void FocusPage() => view.Focus();
    public void PressItem() { }
    public void RegisterCreator() { }
    public void PickFolder() { }
    public void OpenFolder() { }

    public async Task InitializeAsync(CoreWebView2Environment env)
    {
        await view.EnsureCoreWebView2Async(env);
        var core = view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        ExternalLaunch.OnlyWhenClicked(core);
        WebPageMenu.Attach(view);
        // 確かめるページなどが別の窓で開こうとしたら、この中で開く
        core.NewWindowRequested += (_, a) =>
        {
            a.Handled = true;
            if (a.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) core.Navigate(a.Uri);
        };
        core.SourceChanged += (_, _) => Changed?.Invoke();
        core.HistoryChanged += (_, _) => Changed?.Invoke();
        core.NavigationStarting += (_, _) => { IsLoading = true; Changed?.Invoke(); };
        core.NavigationCompleted += (_, e) =>
        {
            IsLoading = false;
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) status("ページを読み込めませんでした：" + e.WebErrorStatus);
            Changed?.Invoke();
        };
        core.Navigate(url);
    }
}
