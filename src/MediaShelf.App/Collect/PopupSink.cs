using MediaShelf.Collecting;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>
/// 別サイトのポップアップ（広告の窓）の受け皿。
/// 動画のプレーヤーには「再生ボタンを押すと広告の窓を開き、開けたら再生を始める」ものがあり、窓を開かせないと再生ボタンが効かない。
/// そこで、見えない使い捨ての窓を渡して開いたことにし、その窓では何も読み込まずにすぐ閉じる。
/// </summary>
public static class PopupSink
{
    static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);

    /// <summary>NewWindowRequested で呼ぶ。広告のページは読み込まない。</summary>
    public static async void Swallow(CoreWebView2 opener, CoreWebView2NewWindowRequestedEventArgs args, FrameworkElement owner)
    {
        var deferral = args.GetDeferral();
        try
        {
            var hwnd = Window.GetWindow(owner) is { } w ? new WindowInteropHelper(w).Handle : IntPtr.Zero;
            if (hwnd == IntPtr.Zero) { args.Handled = true; return; }
            var controller = await opener.Environment.CreateCoreWebView2ControllerAsync(hwnd);
            controller.IsVisible = false;
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 10, 10);
            var sink = controller.CoreWebView2;
            sink.IsMuted = true;
            sink.Settings.AreDefaultScriptDialogsEnabled = false;
            sink.NavigationStarting += (_, e) => e.Cancel = true;   // 広告のページは開かない
            // 新しい窓の最初の読み込みは NavigationStarting で止まらないので、通信そのものを空の応答にする
            sink.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            var env = opener.Environment;
            sink.WebResourceRequested += (_, e) => e.Response = env.CreateWebResourceResponse(null, 204, "No Content", "");
            sink.NewWindowRequested += (_, e) => e.Handled = true;
            ExternalLaunch.BlockAll(sink);
            sink.DownloadStarting += (_, e) => e.Cancel = true;
            var closed = false;
            void Close() { if (closed) return; closed = true; try { controller.Close(); } catch (InvalidOperationException) { } }
            sink.WindowCloseRequested += (_, _) => Close();
            args.NewWindow = sink;
            args.Handled = true;
            _ = owner.Dispatcher.InvokeAsync(async () => { await Task.Delay(Lifetime); Close(); });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            args.Handled = true;
        }
        finally
        {
            deferral.Complete();
        }
    }
}
