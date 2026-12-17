using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Controls;
using System.Windows.Interop;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 見ていないサイトの画面のブラウザを眠らせる。
/// この PC の WebView2 を、見えない窓（画面には出ない）の中で動かして確かめる。ページはテストの中で作る（外のサイトにはつながない）。
/// </summary>
[Collection(ViewCollection.Name)] // SiteFlowTests がブラウザの起動の引数（環境変数）を変えるので、同時に動かさない
public sealed class WebViewSleepTests
{
    /// <summary>集めるのブラウザと同じ起動の引数（隠れたページも速さを落とさない）。</summary>
    private const string CollectArguments = "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows";

    /// <summary>WS_POPUP だけ（WS_VISIBLE を付けないので、窓は画面に出ない）。</summary>
    private const int Invisible = unchecked((int)0x80000000);

    /// <summary>サイトの画面と同じ形（画面の中にブラウザ）を見えない窓に置き、ブラウザを起動して body を開く。</summary>
    private static async Task<(Grid Page, WebView2 View, HwndSource Window, CoreWebView2Environment Environment)> OpenAsync(TempDirectory temp, string url, TimeSpan sleepAfter)
    {
        var page = new Grid();
        var view = new WebView2();
        page.Children.Add(view);
        var root = new Grid { Width = 400, Height = 300 };
        root.Children.Add(page);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 400, Height = 300, WindowStyle = Invisible }) { RootVisual = root };
        WebViewSleep.Attach(page, view, sleepAfter);
        var environment = await CoreWebView2Environment.CreateAsync(null, temp.Combine("browser"), new CoreWebView2EnvironmentOptions(CollectArguments));
        await view.EnsureCoreWebView2Async(environment);
        var loaded = new TaskCompletionSource();
        view.CoreWebView2.NavigationCompleted += (_, _) => loaded.TrySetResult();
        view.CoreWebView2.Navigate(url);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
        return (page, view, window, environment);
    }

    /// <summary>ブラウザを閉じ、ブラウザのフォルダーを消せるようになるまで待つ。</summary>
    private static async Task CloseAsync(WebView2 view, HwndSource window, CoreWebView2Environment environment)
    {
        var exited = new TaskCompletionSource();
        environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
        view.Dispose();
        window.Dispose();
        await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
    }

    private static async Task<int> CountAsync(WebView2 view) => int.Parse(await view.CoreWebView2.ExecuteScriptAsync("n"));

    [Fact]
    public void HiddenPage_Sleeps_AndWakesWhenShownAgain() => UiThread.Run(async () =>
    {
        using var temp = new TempDirectory();
        using var server = new TestServer();
        var (page, view, window, environment) = await OpenAsync(temp, server.PageUrl, TimeSpan.FromMilliseconds(300));
        try
        {
            var core = view.CoreWebView2;

            // ほかのタブをちょっと見てすぐ戻ったときは眠らせない
            page.Visibility = System.Windows.Visibility.Hidden;
            await Task.Delay(50);
            page.Visibility = System.Windows.Visibility.Visible;
            await Task.Delay(600);
            Assert.False(core.IsSuspended);

            page.Visibility = System.Windows.Visibility.Hidden;
            for (var i = 0; i < 100 && !core.IsSuspended; i++)
                await Task.Delay(50);
            Assert.True(core.IsSuspended);
            var asleep = await CountAsync(view);
            await Task.Delay(500);
            Assert.InRange(await CountAsync(view) - asleep, 0, 1); // ページの中の処理（0.05 秒ごと）が止まっている

            page.Visibility = System.Windows.Visibility.Visible;
            await Task.Delay(300);
            Assert.False(core.IsSuspended);
            var awake = await CountAsync(view);
            await Task.Delay(500);
            Assert.True(await CountAsync(view) - awake >= 5); // また動く
        }
        finally
        {
            await CloseAsync(view, window, environment);
        }
    });

    /// <summary>ページのリンクから始めた保存は、ページを眠らせても最後まで続く（受け取るのはブラウザの本体）。</summary>
    [Fact]
    public void DownloadStartedByThePage_FinishesWhileThePageSleeps() => UiThread.Run(async () =>
    {
        using var temp = new TempDirectory();
        using var server = new TestServer();
        var (page, view, window, environment) = await OpenAsync(temp, server.PageUrl, TimeSpan.FromMilliseconds(100));
        try
        {
            var core = view.CoreWebView2;
            var file = temp.Combine("架空の保存.bin");
            var done = new TaskCompletionSource<CoreWebView2DownloadState>();
            core.DownloadStarting += (_, a) =>
            {
                a.ResultFilePath = file;
                a.Handled = true;
                var operation = a.DownloadOperation;
                operation.StateChanged += (_, _) =>
                {
                    if (operation.State != CoreWebView2DownloadState.InProgress)
                        done.TrySetResult(operation.State);
                };
            };
            await core.ExecuteScriptAsync("document.getElementById('save').click()");
            await server.Started.WaitAsync(TimeSpan.FromSeconds(20));

            page.Visibility = System.Windows.Visibility.Hidden; // 保存の途中でほかのタブへ
            for (var i = 0; i < 100 && !core.IsSuspended; i++)
                await Task.Delay(50);
            Assert.True(core.IsSuspended);

            Assert.Equal(CoreWebView2DownloadState.Completed, await done.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.True(core.IsSuspended); // 眠ったまま終わった
            Assert.Equal(TestServer.FileSize, new FileInfo(file).Length);
        }
        finally
        {
            await CloseAsync(view, window, environment);
        }
    });

    /// <summary>動画を開いている間、ブラウザの保存は止まって譲り、済んだら続きから最後まで受け取る。止めている間の取りやめも効く。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Download_YieldsWhileAVideoOpens_AndGoesOn(bool cancel) => UiThread.Run(async () =>
    {
        using var temp = new TempDirectory();
        using var server = new TestServer();
        var (_, view, window, environment) = await OpenAsync(temp, server.PageUrl, TimeSpan.FromSeconds(60));
        var store = new Store(temp.Combine("collect.db"));
        try
        {
            var service = new DownloadService(store, System.Windows.Threading.Dispatcher.CurrentDispatcher, new ThumbnailCache(temp.Combine("thumbs")), temp.Combine("data"));
            var job = new DownloadJob(Sources.Rule34Video, "1", "https://rule34video.com/video/1/", "架空の動画") { State = DownloadState.Downloading };
            var file = temp.Combine("架空の保存.bin");
            var started = new TaskCompletionSource<CoreWebView2DownloadOperation>();
            view.CoreWebView2.DownloadStarting += (_, a) =>
            {
                (a.ResultFilePath, a.Handled) = (file, true);
                started.TrySetResult(a.DownloadOperation);
            };
            await view.CoreWebView2.ExecuteScriptAsync("document.getElementById('save').click()");
            var operation = await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var tracking = service.TrackAsync(job, operation);
            await Task.Delay(500);

            SaveGate.Hold(TimeSpan.FromSeconds(30));
            await Task.Delay(300);
            Assert.Equal(CoreWebView2DownloadInterruptReason.UserPaused, operation.InterruptReason);
            var received = operation.BytesReceived;
            await Task.Delay(700);
            Assert.Equal((received, false), (operation.BytesReceived, tracking.IsCompleted));
            if (cancel)
                job.CancelDownload!();
            else
                SaveGate.Release();
            await tracking.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(cancel ? DownloadState.Canceled : DownloadState.Completed, job.State);
            if (!cancel)
                Assert.Equal(TestServer.FileSize, new FileInfo(file).Length);
        }
        finally
        {
            SaveGate.Release();
            await CloseAsync(view, window, environment);
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    });

    /// <summary>テストの中だけの小さな HTTP のサーバー（127.0.0.1）。/ はページ、/file は 4 MB を約 3 秒かけて送る。</summary>
    private sealed class TestServer : IDisposable
    {
        public const int FileSize = 4 * 1024 * 1024;

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TestServer()
        {
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public string PageUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        /// <summary>/file を送り始めた。</summary>
        public Task Started => _started.Task;

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var read = await stream.ReadAsync(buffer, _stop.Token);
                var request = Encoding.ASCII.GetString(buffer, 0, read);
                if (request.StartsWith("GET /file ", StringComparison.Ordinal))
                {
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {FileSize}\r\nContent-Disposition: attachment; filename=\"x.bin\"\r\nConnection: close\r\n\r\n"), _stop.Token);
                    _started.TrySetResult();
                    var chunk = new byte[FileSize / 32];
                    for (var i = 0; i < 32; i++)
                    {
                        await stream.WriteAsync(chunk, _stop.Token);
                        await Task.Delay(100, _stop.Token);
                    }
                    return;
                }
                var body = Encoding.UTF8.GetBytes("<html><body><a id='save' href='/file'>保存</a><script>window.n = 0; setInterval(() => n++, 50);</script></body></html>");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), _stop.Token);
                await stream.WriteAsync(body, _stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
