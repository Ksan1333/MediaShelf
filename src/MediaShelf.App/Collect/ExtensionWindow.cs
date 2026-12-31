using System.Windows;
using MediaShelf.App.Create;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>Chrome の拡張機能の設定のページを出す小さい窓（アプリの中のブラウザーには、拡張機能のボタンを並べるツールバーがない）。</summary>
internal sealed class ExtensionWindow : Window
{
    readonly WebView2 view = new();

    public ExtensionWindow(string name)
    {
        DialogTheme.Apply(this);
        Title = $"{name} の設定";
        (Width, Height) = (900, 700);
        (MinWidth, MinHeight) = (420, 320);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Content = view;
        Closed += (_, _) => view.Dispose();
    }

    public async Task OpenAsync(CoreWebView2Environment environment, string url)
    {
        await view.EnsureCoreWebView2Async(environment);
        var core = view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        ExternalLaunch.OnlyWhenClicked(core);
        core.NewWindowRequested += (_, a) =>
        {
            a.Handled = true;
            if (a.Uri.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)) core.Navigate(a.Uri);
            else if (a.IsUserInitiated && a.Uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) CreatePages.OpenUrl(a.Uri); // 説明のページなどは、いつものブラウザーで
        };
        core.Navigate(url);
    }
}
