using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.Core.Features;
using MediaShelf.Remote;

namespace MediaShelf.App.Remote;

/// <summary>
/// <c>MediaShelf.exe --server [--hidden]</c>：スマホから見るためのサーバー（MediaShelf.Remote）を、タスクトレイに常駐させて動かす。
/// 設計書では別の exe（MediaShelf.Server.exe）だったが、MediaShelf 本体の部品（ライブラリ・本を開く・サムネイル・作業用の写し）をそのまま使い、
/// インストーラー（Velopack）にも何も足さずに済むよう、同じ exe の別の起動にした。窓のある MediaShelf とは別のプロセスで、1 つだけ動く。
/// 2026-11-30（ユーザー「ツールに組み込んで、別ウインドウで開かないように」）: サーバーは窓を持たない。設定は MediaShelf 本体の
/// 「ツール › スマホから見る」のページで行い、トレイの「設定を開く」はそのページを開く（ポートと持ち主の鍵は <see cref="ServerLink"/> で渡す）。
/// --hidden は前の版の起動時の登録（HKCU の Run）のために受け付けるだけで、意味は同じ。
/// </summary>
internal static class ServerMode
{
    public static int Run(IReadOnlyList<string> args)
    {
        using var mutex = new Mutex(true, ServerControl.MutexName, out var created);
        if (!created)
            return 0; // もう動いている（起こし直さない）
        try
        {
            using var restart = new EventWaitHandle(false, EventResetMode.AutoReset, ServerControl.RestartEventName);
            using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, ServerControl.QuitEventName);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var host = new ServerHost(app);
            app.Startup += async (_, _) => await host.StartAsync();
            app.SessionEnding += (_, _) => host.Exit();
            var restartWait = ThreadPool.RegisterWaitForSingleObject(restart, (_, _) => app.Dispatcher.InvokeAsync(host.RequestRestart), null, -1, false);
            var quitWait = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => app.Dispatcher.InvokeAsync(host.Exit), null, -1, false);
            app.Run();
            restartWait.Unregister(null);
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

/// <summary>サーバーとトレイをまとめて持つ（画面のスレッドで使う）。</summary>
internal sealed class ServerHost(Application app)
{
    private readonly string _ownerKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private DataPlacement? _placement;
    private string _dataDir = "";
    private string _cacheDir = "";
    private RemoteServer? _server;
    private MediaShelf.Remote.Desk.AppDoor? _door;
    private LibraryShelf? _shelf;
    private PhoneComike? _comike;
    private TrayIcon? _tray;
    private DispatcherTimerHolder? _retry;
    private DispatcherTimerHolder? _tipTimer;
    private Services.WinEHook? _winE;
    private bool _exiting;
    private bool _restarting;
    private bool _hasLook;

    public static string Version => (typeof(ServerHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    /// <summary>サーバーが動いていれば、そのポート。</summary>
    public int? Port => _server?.Port;

    /// <summary>サーバーを動かせなかった理由（ポートが使用中など）。</summary>
    public string? StartError { get; private set; }

    /// <summary>棚（漫画）を出せない理由（MediaShelf を開いてライブラリを新しくしていないなど）。</summary>
    public string? ShelfProblem { get; private set; }

    public RemoteState? State => _server?.State;

    public async Task StartAsync()
    {
        _tray = new TrayIcon("MediaShelf（スマホから見る）", OpenSettings, BuildMenu);
        // データの場所は MediaShelf 本体と同じ。ただし移さない・SSD に写し直さない（写し直しは本体を開いたときだけ）
        var stored = Directory.Exists(AppComposition.DefaultDataDirectory) || !Directory.Exists(AppComposition.PreviousDataDirectory)
            ? AppComposition.DefaultDataDirectory
            : AppComposition.PreviousDataDirectory;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _placement = await Task.Run(() => DataMirror.Prepare(stored, DataMirror.FastDirectory(stored, local), allowSeed: false));
        _dataDir = Path.Combine(_placement.WorkDirectory, "remote");
        _cacheDir = Path.Combine(local, "MediaShelf-cache", "remote");
        await StartServerAsync();
        // 一時停止は本体のページ・スマホからも変わるので、トレイの説明は少しごとに合わせ直す
        _tipTimer = new DispatcherTimerHolder(TimeSpan.FromSeconds(3), () => { UpdateTip(); UpdateWinE(); return Task.CompletedTask; });
        UpdateWinE();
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

    /// <summary>
    /// Win+E を MediaShelf で開く設定（2026-12-16）なら、本体が動いていない間はここで受けて本体を起こす
    /// （Windows が登録を見ずにエクスプローラーへ送る PC では、動いているプログラムがないと受け取れないため）。
    /// </summary>
    private void UpdateWinE()
    {
        var on = FolderHandler.IsWinEOn();
        if (on && _winE is null)
            _winE = new WinEHook(() => ServerControl.StartApp(FolderArgument.Home), ServerControl.IsAppRunning);
        else if (!on)
        {
            _winE?.Dispose();
            _winE = null;
        }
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
        _comike = new PhoneComike(work);
        ShelfProblem = problem;
        RemoteServer? server = null;
        var desk = new DeskClient(); // 2026-12-17: 整理と集めるは、本体に頼む
        try
        {
            server = RemoteServer.Create(new RemoteOptions
            {
                DataDir = _dataDir,
                CacheDir = _cacheDir,
                OwnerKey = _ownerKey,
                Version = Version,
                Host = new WindowsRemoteHost(() => _server?.Port ?? RemoteSettings.DefaultPort, app.Dispatcher),
                Resizer = new WpfImageResizer(),
                Shelf = shelf,
                Comike = _comike,
                EventGuide = new PhoneGuide(work),
                Marks = () => new ViewSettingsStore(Path.Combine(work, "settings.json")).Load() is { } view ? (view.ShowRatings, view.ShowBookmarks) : default,
                FeaturesOff = () => new FeatureFlags(new ViewSettingsStore(Path.Combine(work, "settings.json")).Load().Features, existing: true) is var f
                    ? [.. FeatureFlags.All.Where(x => !f.IsOn(x.Id)).Select(x => x.Key)] : [],
                Hidden = shelf is null ? null : shelf.HiddenFiles,
                LockedWorks = shelf is null ? null : shelf.LockedIds,
                MediaSent = shelf is null ? null : shelf.Watched,
                Desk = desk,
                Play = new GamePlayer(desk), // 2026-12-18: Go の中でゲームを遊ぶ（ADR 0022）
                Books = shelf,
                Mdns = true,
            });
            await server.StartAsync();
        }
        catch (Exception e)
        {
            // どんな理由でも、トレイは残して理由を見せる（ポートが使用中・remote.db が開けないなど。本体のページにも出す）
            var port = server?.State.Settings.Port ?? RemoteSettings.DefaultPort;
            StartError = e is IOException { InnerException: System.Net.Sockets.SocketException } or System.Net.Sockets.SocketException || e.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                ? $"ポート {port} をほかのアプリが使っています（MediaRelay が同じポートで動いていませんか）。設定でポートを変えて、再起動してください"
                : $"サーバーを始められませんでした（{e.Message}）";
            if (server is not null)
                await server.DisposeAsync();
            server = null;
        }
        _server = server;
        // 2026-12-19: ほかのアプリからの生成の依頼（設定「作る」で ON の間だけ開く）。スマホ用のサーバーが始まらなくても受ける
        _door = new MediaShelf.Remote.Desk.AppDoor(Create.CreateHub.AppRequestsFile, desk);
        _door.Start();
        if (server is not null)
        {
            RemoteState state = server.State;
            if (shelf is not null)
            {
                shelf.HideR18 = () => state.Settings.ShelfHideR18;
                // 本体が開いていれば、開いたままの本・動画とおすすめを合わせる（閉じていれば何もしない。次に開いたときに DB から読む）
                shelf.ProgressSaved = id => _ = DeskChannel.SendAsync(new MediaShelf.Remote.Desk.DeskRequest(PhoneDesk.ViewedOp, new System.Text.Json.Nodes.JsonObject { ["id"] = id }, false), CancellationToken.None);
                shelf.KeepsRecords = () => new FeatureFlags(new ViewSettingsStore(Path.Combine(work, "settings.json")).Load().Features, existing: true).IsOn(Feature.Records);
            }
            _comike.HideR18 = () => state.Settings.ShelfHideR18;
            // 初めて起動したときは「Windows の起動時に起動」を入れる（既定で入れる。そのあとは持ち主の選んだまま）
            if (!state.Settings.AutostartInitialized)
            {
                ServerControl.SetAutostart(true);
                state.UpdateSettings(s => s with { AutostartInitialized = true });
            }
        }
        UpdateTip();
        PublishStatus();
    }

    /// <summary>本体のページが読む状態（ポート・持ち主の鍵・止まった理由）を書く。</summary>
    private void PublishStatus() =>
        ServerLink.Write(new ServerStatus(Environment.ProcessId, _server?.Port, _server is null ? null : _ownerKey, StartError, ShelfProblem, Version));

    /// <summary>本体のページの「サーバーを再起動」（名前付きのイベント）。</summary>
    public async void RequestRestart()
    {
        if (_exiting || _restarting)
            return;
        try { await RestartAsync(); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
    }

    /// <summary>サーバーを止めて起こし直す（ポートを変えた・棚が出せるようになった）。</summary>
    public async Task RestartAsync()
    {
        _restarting = true;
        try
        {
            await StopServerAsync();
            await StartServerAsync();
        }
        finally
        {
            _restarting = false;
        }
    }

    private async Task StopServerAsync()
    {
        if (_door is { } door)
        {
            _door = null;
            await door.DisposeAsync();
        }
        if (_server is { } s)
        {
            _server = null;
            try { await s.DisposeAsync(); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
        _shelf?.Dispose();
        _shelf = null;
        _comike?.Dispose();
        _comike = null;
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
        var open = new MenuItem { Header = "スマホから見る の設定を開く（MediaShelf）", FontWeight = FontWeights.SemiBold };
        open.Click += (_, _) => OpenSettings();
        menu.Items.Add(open);
        if (_server?.State is { } state)
        {
            var pause = new MenuItem { Header = state.Paused ? "一時停止をやめる" : "一時停止する（スマホから見られなくする）" };
            pause.Click += (_, _) =>
            {
                state.UpdateSettings(s => s with { Paused = !s.Paused });
                UpdateTip();
            };
            menu.Items.Add(pause);
        }
        menu.Items.Add(new Separator());
        var exit = new MenuItem { Header = "終了（スマホから見られなくなります）" };
        exit.Click += (_, _) => Exit();
        menu.Items.Add(exit);
        if (!_hasLook && _placement is { } placement)
        {
            _hasLook = true;
            Themes.Palette.Choose(new Services.ViewSettingsStore(Path.Combine(placement.WorkDirectory, "settings.json")).Load().Look); // 本体で選んだ色
        }
        Views.PlainMenus.Dress(menu); // Windows のままの白いメニューにしない（2026-12-23）
        return menu;
    }

    /// <summary>トレイのダブルクリック・「設定を開く」：MediaShelf 本体を「スマホから見る」のページで開く。</summary>
    private void OpenSettings()
    {
        if (!_exiting)
            ServerControl.OpenRemotePage();
    }

    public void Exit()
    {
        if (_exiting)
            return;
        _exiting = true;
        app.Shutdown();
    }

    /// <summary>app.Run() のあと：サーバーを止め、作業用の写し（SSD）を使っていて本体が動いていなければ、.ksanhub へ書き戻す。</summary>
    public void Finish()
    {
        _retry?.Dispose();
        _tipTimer?.Dispose();
        _winE?.Dispose();
        _tray?.Dispose();
        _tray = null;
        try
        {
            // 画面のスレッドはもう回っていないので、続きを画面のスレッドに戻さないよう Task.Run の中で待つ
            Task.Run(StopServerAsync).GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { }
        ServerLink.Delete(Environment.ProcessId);
        // スマホのために窓を出さずに起こした本体がいれば、一緒に終わってもらう（入れ替え・更新のときに残らないように。2026-12-17）
        if (ServerControl.IsAppRunning())
            Services.OpenFileChannel.TrySend(ServerControl.QuitBackgroundMessage);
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
