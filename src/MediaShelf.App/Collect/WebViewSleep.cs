using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>
/// 見ていないサイトの画面のブラウザを眠らせる（2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」）。
/// 集めるのブラウザは、裏で保存を続けるために、隠れたページも速さを落とさない設定で動かしている（WebView2 の起動の引数）。
/// そのため一度開いたサイトのページは、ほかの画面を見ている間も、広告やページの中の処理・保存のボタンを付ける処理（0.4 秒ごと）を全速で続けていた。
/// 隠れてから少したったら眠らせ（ページの中の処理が止まる）、また見えたら起こす（WebView2 も見えると起きる）。
/// 2026-11-17 に WebView2 で確かめたこと: 眠っている間も、ページから始めた保存は最後まで続く（受け取るのはブラウザの本体）。
/// 眠っている間に送った知らせ（保存済みの印など）は、起きたときに届く。サイトの保存（DownloadService）は自分の見えないブラウザで行うので、眠らせても止まらない。
/// </summary>
public static class WebViewSleep
{
    /// <summary>隠れてから眠らせるまで（ほかのタブをちょっと見て戻るくらいでは眠らせない）。</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(30);

    /// <summary>page が隠れて delay（既定は Delay）たったら view のページを眠らせ、見えたら起こす。</summary>
    public static void Attach(FrameworkElement page, WebView2 view, TimeSpan? delay = null)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, page.Dispatcher) { Interval = delay ?? Delay };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                // 音を流しているときなど、眠らせられないときは false が返り、そのまま動かす
                if (!page.IsVisible && view.CoreWebView2 is { IsSuspended: false } core)
                    await core.TrySuspendAsync();
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException) { } // 見えている・閉じた
        };
        page.IsVisibleChanged += (_, e) =>
        {
            timer.Stop();
            if (e.NewValue is true)
                Wake(view);
            else
                timer.Start();
        };
    }

    static void Wake(WebView2 view)
    {
        try
        {
            if (view.CoreWebView2 is { IsSuspended: true } core)
                core.Resume();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { }
    }
}
