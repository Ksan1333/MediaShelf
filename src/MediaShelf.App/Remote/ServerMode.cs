using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.Remote;

namespace MediaShelf.App.Remote;

/// <summary>
/// <c>MediaShelf.exe --server [--hidden]</c>：スマホから見るためのサーバー（MediaShelf.Remote）を、タスクトレイに常駐させて動かす。
/// 設計書では別の exe（MediaShelf.Server.exe）だったが、MediaShelf 本体の部品（ライブラリ・本を開く・サムネイル・作業用の写し）をそのまま使い、
/// インストーラー（Velopack）にも何も足さずに済むよう、同じ exe の別の起動にした。窓のある MediaShelf とは別のプロセスで、1 つだけ動く。
/// </summary>
internal static class ServerMode
{
    public static int Run(IReadOnlyList<string> args)
    {
        var hidden = args.Contains(ServerControl.HiddenArg);
        using var mutex = new Mutex(true, ServerControl.MutexName, out var created);
        if (!created)
        {
            // もう動いている：窓を出してもらって終わる（起こし直さない）
            if (!hidden)
                ServerControl.RequestShow();
            return 0;
        }
        try
        {
            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ServerControl.ShowEventName);
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ServerControl.QuitEventName);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var host = new ServerHost(app);
            app.Startup += async (_, _) => await host.StartAsync(showWindow: !hidden);
            app.SessionEnding += (_, _) => host.Exit();
            var showWait = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.Dispatcher.InvokeAsync(host.ShowWindow), null, -1, false);
            var quitWait = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => app.Dispatcher.InvokeAsync(host.Exit), null, -1, false);
            app.Run();
            showWait.Unregister(null);
            quitWait.Unregister(null);
            host.Finish();
            return 0;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}

/// <summary>サーバーとトレイと窓をまとめて持つ（画面のスレッドで使う）。</summary>
internal sealed class ServerHost(Application app)
{
    private readonly string _ownerKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private DataPlacement? _placement;
    private string _dataDir = "";
    private string _cacheDir = "";
    private RemoteServer? _server;
    private LibraryShelf? _shelf;
    private TrayIcon? _tray;
    private RemoteWindow? _window;
    private DispatcherTimerHolder? _retry;
    private bool _exiting;

    public static string Version => (typeof(ServerHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    /// <summary>サーバーが動いていれば、そのポート。</summary>
    public int? Port => _server?.Port;

    /// <summary>サーバーを動かせなかった理由（ポートが使用中など）。</summary>
    public string? StartError { get; private set; }

    /// <summary>棚（漫画）を出せない理由（MediaShelf を開いてライブラリを新しくしていないなど）。</summary>
    public string? ShelfProblem { get; private set; }

    public bool RestartNeeded { get; set; }

    public RemoteState? State => _server?.State;

    public RemoteAdminClient? CreateClient() => _server is { } s ? new RemoteAdminClient(s.Port, _ownerKey) : null;

    public async Task StartAsync(bool showWindow)
    {
        _tray = new TrayIcon("MediaShelf（スマホから見る）", ShowWindow, BuildMenu);
        // データの場所は MediaShelf 本体と同じ。ただし移さない・SSD に写し直さない（写し直しは本体を開いたときだけ）
        var stored = Directory.Exists(AppComposition.DefaultDataDirectory) || !Directory.Exists(AppComposition.PreviousDataDirectory)
            ? AppComposition.DefaultDataDirectory
            : AppComposition.PreviousDataDirectory;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _placement = await Task.Run(() => DataMirror.Prepare(stored, DataMirror.FastDirectory(stored, local), allowSeed: false));
        _dataDir = Path.Combine(_placement.WorkDirectory, "remote");
        _cacheDir = Path.Combine(local, "MediaShelf-cache", "remote");
        await StartServerAsync();
        if (showWindow)
            ShowWindow();
        // 棚が出せないとき（本体がまだ DB を新しくしていない）は、1 分ごとに確かめて、出せるようになったら起こし直す
        _retry = new DispatcherTimerHolder(TimeSpan.FromMinutes(1), async () =>
        {
            if (_exiting || ShelfProblem is null || _placement is null)
                return;
            var problem = await Task.Run(() => LibraryShelf.CheckDatabase(AppComposition.CreateDatabase(_placement.WorkDirectory)));
            if (problem is null)
                await RestartAsync();
        });
    }

    private async Task StartServerAsync()
    {
        StartError = null;
        var work = _placement!.WorkDirectory;
        (LibraryShelf? shelf, string? problem) = await Task.Run<(LibraryShelf?, string?)>(() =>
        {
            try
            {
                var database = AppComposition.CreateDatabase(work);
                if (LibraryShelf.CheckDatabase(database) is { } p)
                    return (null, p);
                var library = AppComposition.CreateLibrary(work, database);
                return (new LibraryShelf(library, database, AppComposition.CreateThumbnails(work), Path.Combine(_cacheDir, "shelf")), null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                return (null, $"ライブラリを開けません（{e.Message}）");
            }
        });
        _shelf = shelf;
        ShelfProblem = problem;
        RemoteServer? server = null;
        try
        {
            server = RemoteServer.Create(new RemoteOptions
            {
                DataDir = _dataDir,
                CacheDir = _cacheDir,
                OwnerKey = _ownerKey,
                Version = Version,
                Host = new WindowsRemoteHost(() => _server?.Port ?? RemoteSettings.DefaultPort, app.Dispatcher, () => _window),
                Resizer = new WpfImageResizer(),
                Shelf = shelf,
                Mdns = true,
            });
            await server.StartAsync();
        }
        catch (Exception e)
        {
            // どんな理由でも、トレイと窓は残して理由を見せる（ポートが使用中・remote.db が開けないなど）
            var port = server?.State.Settings.Port ?? RemoteSettings.DefaultPort;
            StartError = e is IOException { InnerException: System.Net.Sockets.SocketException } or System.Net.Sockets.SocketException || e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                ? $"ポート {port} をほかのアプリが使っています（MediaRelay が同じポートで動いていませんか）。設定でポートを変えて、再起動してください"
                : $"サーバーを始められませんでした（{e.Message}）";
            if (server is not null)
                await server.DisposeAsync();
            server = null;
        }
        _server = server;
        if (server is not null)
        {
            RemoteState state = server.State;
            if (shelf is not null)
                shelf.HideR18 = () => state.Settings.ShelfHideR18;
            // 初めて起動したときは「Windows の起動時に起動」を入れる（既定で入れる。そのあとは持ち主の選んだまま）
            if (!state.Settings.AutostartInitialized)
            {
                ServerControl.SetAutostart(true);
                state.UpdateSettings(s => s with { AutostartInitialized = true });
            }
        }
        UpdateTip();
    }

    /// <summary>サーバーを止めて起こし直す（ポートを変えた・棚が出せるようになった）。</summary>
    public async Task RestartAsync()
    {
        await StopServerAsync();
        RestartNeeded = false;
        await StartServerAsync();
        _window?.Reconnect();
    }

    private async Task StopServerAsync()
    {
        if (_server is { } s)
        {
            _server = null;
            try { await s.DisposeAsync(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
        _shelf?.Dispose();
        _shelf = null;
    }

    public void UpdateTip()
    {
        if (_tray is null)
            return;
        var s = _server?.State;
        _tray.Tip = StartError is not null ? "MediaShelf（スマホから見る）：止まっています"
            : s is { Paused: true } ? "MediaShelf（スマホから見る）：一時停止中"
            : $"MediaShelf（スマホから見る）：ポート {_server?.Port}";
    }

    private ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "スマホから見る の設定を開く", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => ShowWindow();
        menu.Items.Add(open);
        if (_server?.State is { } state)
        {
            var pause = new MenuItem { Header = state.Paused ? "一時停止をやめる" : "一時停止する（スマホから見られなくする）" };
            pause.Click += (_, _) =>
            {
                state.UpdateSettings(s => s with { Paused = !s.Paused });
                UpdateTip();
                _window?.RefreshSoon();
            };
            menu.Items.Add(pause);
        }
        menu.Items.Add(new Separator());
        var main = new MenuItem { Header = "MediaShelf を開く" };
        main.Click += (_, _) => OpenMainApp();
        menu.Items.Add(main);
        var exit = new MenuItem { Header = "終了（スマホから見られなくなります）" };
        exit.Click += (_, _) => Exit();
        menu.Items.Add(exit);
        return menu;
    }

    private static void OpenMainApp()
    {
        if (Environment.ProcessPath is not { } exe)
            return;
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public void ShowWindow()
    {
        if (_exiting)
            return;
        if (_window is null)
        {
            _window = new RemoteWindow(this);
            _window.Closed += (_, _) => _window = null;
            _window.Show();
        }
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void Exit()
    {
        if (_exiting)
            return;
        _exiting = true;
        _window?.Close();
        app.Shutdown();
    }

    /// <summary>app.Run() のあと：サーバーを止め、作業用の写し（SSD）を使っていて本体が動いていなければ、.ksanhub へ書き戻す。</summary>
    public void Finish()
    {
        _retry?.Dispose();
        _tray?.Dispose();
        _tray = null;
        try
        {
            // 画面のスレッドはもう回っていないので、続きを画面のスレッドに戻さないよう Task.Run の中で待つ
            Task.Run(StopServerAsync).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        // 本体が動いていれば、本体が閉じるときに書き戻す（ここで書き戻すと、本体が使っている途中の DB を写すことになる）
        if (_placement is { MirrorTo: not null } placement && !ServerControl.IsAppRunning())
            DataMirror.LaunchMirror(placement);
    }
}

/// <summary>画面のスレッドで繰り返し動かすタイマー（async の処理が重ならないようにする）。</summary>
internal sealed class DispatcherTimerHolder : IDisposable
{
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private bool _running;

    public DispatcherTimerHolder(TimeSpan interval, Func<Task> tick)
    {
        _timer = new System.Windows.Threading.DispatcherTimer { Interval = interval };
        _timer.Tick += async (_, _) =>
        {
            if (_running)
                return;
            _running = true;
            try { await tick(); }
            finally { _running = false; }
        };
        _timer.Start();
    }

    public void Stop() => _timer.Stop();

    public void Start() => _timer.Start();

    public void Dispose() => _timer.Stop();
}
