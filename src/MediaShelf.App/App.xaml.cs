using System.IO;
using System.Windows;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App;

public partial class App : Application
{
    private readonly CancellationTokenSource _listening = new();

    /// <summary>画面のスレッドが止まったら crash.log に残す見張り（2026-11-20 フリーズ対策の見張り）。</summary>
    private UiStallMonitor? _stallMonitor;

    /// <summary>Win+E を受け取るフック（設定で入れているときだけ。2026-12-16）。</summary>
    private WinEHook? _winE;

    /// <summary>画面の色を決め、集めるの画面（MediaPick から移した画面）の色と部品をアプリ全体の資源に入れる。窓を作る前に 1 回だけ呼ぶ。</summary>
    private void UseTheme(Themes.Look look, System.Windows.Media.ImageSource? picture = null)
    {
        Themes.Palette.Choose(look, picture);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) });
    }

    private int _lookTurn;
    private (string? Name, System.Windows.Media.ImageSource? Image) _background;

    /// <summary>設定で選んだ見た目に、開いている窓の色を替える。背景の画像は裏で読む。</summary>
    private async Task ChangeLookAsync(Themes.Look look, string folder)
    {
        var turn = ++_lookTurn;
        if (look.Picture != _background.Name)
        {
            var image = await Task.Run(() => Themes.BackgroundPicture.Load(folder, look.Picture));
            if (turn != _lookTurn)
                return; // 読んでいる間に選び直した
            _background = (look.Picture, image);
        }
        UiActivity.Mark("見た目を替える");
        Themes.Palette.Apply(look, _background.Image, Windows.Cast<Window>());
    }

    /// <summary>選び直したら（設定）・Windows の色が替わったら（「OS に合わせる」のとき）、開いている画面の色を替える。</summary>
    private void FollowLook(string folder)
    {
        Themes.Palette.Changer = look => _ = ChangeLookAsync(look, folder);
        Microsoft.Win32.UserPreferenceChangedEventHandler follow = (_, args) =>
        {
            if (args.Category == Microsoft.Win32.UserPreferenceCategory.General)
                Dispatcher.InvokeAsync(() => Themes.Palette.IsBehindWindows ? ChangeLookAsync(Themes.Palette.Chosen, folder) : Task.CompletedTask);
        };
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += follow;
        Exit += (_, _) => Microsoft.Win32.SystemEvents.UserPreferenceChanged -= follow;
        if (Themes.Palette.Chosen.Picture is not null)
            _ = ChangeLookAsync(Themes.Palette.Chosen, folder);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Views.ComboBoxWheel.Register(); // 閉じている選ぶ欄の上でホイールを回しても、値を変えずに画面を送る
        Views.PlainMenus.Register(); // 2026-12-23: Windows のままの右クリックメニューを出さない
        Views.MenuSeparators.Register(); // 2026-11-27: 右クリックメニューの余った区切りを、開くたびに隠す

        if (!SnapshotOptions.TryParse(e.Args, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            Shutdown(2);
            return;
        }

        Views.ExplorerMenu.IsOn = options is null;
        if (options is not null)
        {
            var look = new Themes.Look(options.Light ? Themes.AppTheme.Light : Themes.AppTheme.Dark, options.Skin);
            var picture = options.Background is { } file ? Themes.BackgroundPicture.Read(file) : null;
            if (options.SwitchLook)
            {
                UseTheme(new());
                SnapshotRenderer.SwitchLook = element => Themes.Palette.Apply(look, picture, [element]);
            }
            else
            {
                UseTheme(look, picture);
            }
            // --render-snapshot: ウィンドウを作らずに画面を PNG に書き出して終了する（§7.3）
            try
            {
                SnapshotScenario.Run(options);
                Shutdown(0);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                Shutdown(1);
            }
            return;
        }

        // 2026-11-22 ユーザー希望「2 回目に起動したときは、新しく開かずに 1 つ目の窓を前に出す」: 2 回目の起動（Program の SingleInstance）からの
        // 「前に出て」と、ほかのアプリから開くファイル（v1.13.0）を、起動の最初から受け取る。データを写す・DB を更新している間はその窓を前に出し、
        // 届いたファイルは窓ができてから開く（前は窓を出したあとで待ち受け始め、それまでに開いたファイルはもう 1 つの MediaShelf で開いていた）
        var messages = new InstanceMessages(BringToFront);
        // 2026-12-17: スマホのために窓を出さずに起こした（--background）。だれかが PC で開いたら（前に出て・ファイルを開いて）、そこで窓を出す
        var background = e.Args.Contains(Remote.ServerControl.BackgroundArg);
        OpenFileChannel.Listen(message => Dispatcher.InvokeAsync(() =>
        {
            if (message == Remote.ServerControl.BackgroundMessage)
                return Task.CompletedTask; // もう動いている
            if (message == Remote.ServerControl.QuitBackgroundMessage)
            {
                _quitHidden?.Invoke();
                return Task.CompletedTask;
            }
            _showRequested = true;
            return messages.ReceiveAsync(message);
        }), _listening.Token);

        var (storedDirectory, moved) = AppComposition.ResolveDataDirectory(AppComposition.PreviousDataDirectory, AppComposition.DefaultDataDirectory);
        var copied = AppComposition.CopyLegacyData(AppComposition.LegacyDataDirectory, storedDirectory);
        UseTheme(new ViewSettingsStore(Path.Combine(storedDirectory, "settings.json")).Load().Look); // 最初の窓（データを写す・DB を更新する）より前
        // .ksanhub が別のドライブ（USB の HDD など）にあれば、SSD に写したもので動かし、終わるたびに書き戻す（2026-11-12）。
        // エクスプローラーから開いたビュワーだけの起動では、写すのを待たせない（写し直しが要るときは .ksanhub 側をそのまま使う）
        var placement = await Views.DataMirrorWindow.PrepareAsync(this, storedDirectory, allowSeed: OpenFileChannel.PathFromArgs(e.Args, skipExe: false) is null && !background);
        var dataDirectory = placement.WorkDirectory;
        MediaShelf.App.Collect.CrashLog.Start(MediaShelf.App.Collect.CollectView.CollectFolder(dataDirectory));
        // 2026-11-22 ユーザー指摘「なんか起動しないんだけど」: DB の版を上げるときは、裏で上げて窓に進み具合を出す
        // （前は画面のスレッドで上げ、上げる前の複製（2.1GB を E: へ 4 分半）の間なにも出ていなかった）。中止されたら閉じる（DB は変えていない）
        var database = AppComposition.CreateDatabase(dataDirectory, AppComposition.MigrationBackupDirectory);
        if (!await Views.DatabaseUpgradeWindow.MigrateAsync(this, database))
        {
            MediaShelf.App.Collect.CrashLog.Write("終了処理 DB の更新をやめたので閉じる");
            Shutdown();
            return;
        }
        var library = AppComposition.CreateLibrary(dataDirectory, database);
        var shell = AppComposition.CreateShell(dataDirectory, library, AppComposition.CreateThumbnails(dataDirectory));
        var create = shell.Create = AppComposition.CreateCreateHub(dataDirectory); // 2026-12-16: 作る（Kiln の統合）
        shell.ForgetPhonePictures = files => MediaShelf.Remote.Media.Thumbs.ForgetAll(Remote.ServerLink.DirectoryPath, files);
        shell.PhoneServer = new(Remote.ServerControl.IsRunning, () =>
        {
            var autostart = Remote.ServerControl.AutostartEnabled();
            Remote.ServerControl.SetAutostart(false);
            Remote.ServerControl.Quit(TimeSpan.FromSeconds(15));
            return autostart;
        }, autostart =>
        {
            if (autostart && Remote.ServerControl.SetAutostart(true))
                Remote.ServerControl.StartIfEnabled();
        });
        // 2026-11-20 フリーズ対策の見張り: 画面のスレッドが 0.5 秒以上止まったら、直前の操作などを crash.log に 1 行残す（仕様書の 11.6）
        _stallMonitor = new UiStallMonitor(Dispatcher, () => new UiStallContext(Collect.Downloads.DownloadService.Running, shell.IsBackupInProgress),
            sampleStack: UiStackSampler.Read);
        _stallMonitor.Start();
        UiActivity.Mark("起動");
        // 2026-11-13: 画面の処理で思わぬ例外が出ても、作業の途中でアプリごと終わらないようにする（前は受け止めるところがなく、そのまま終了していた。
        // リスト表示で「フォルダーにまとめる」のグループを出すと落ちていた）。crash.log に残し、下の状態欄で知らせて続ける
        var lastError = (Text: "", At: long.MinValue);
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            var text = args.Exception.GetBaseException().Message;
            var repeats = text == lastError.Text && Environment.TickCount64 - lastError.At < 3000;
            lastError = (text, Environment.TickCount64);
            if (repeats)
                return; // 描くたびに同じ例外が出るときに、記録と知らせを繰り返さない
            MediaShelf.App.Collect.CrashLog.Write($"画面の処理の例外（続けた）\n{args.Exception}");
            shell.StatusText = $"問題が起きたため、この操作を最後まで行えませんでした（{text}）";
        };
        if (copied)
            shell.StatusText = "以前の場所のライブラリを引き継ぎました（サムネイルは作り直します）";
        else if (moved)
            shell.StatusText = "データの場所を %USERPROFILE%\\.ksanhub\\MediaShelf に移しました";
        MainWindow = new MainWindow { DataContext = shell };
        FollowLook(dataDirectory);
        // 2026-11-18: タブを別の窓に分ける（Views/TabWindows）。分けた窓は作品の一覧をこの窓と共有する
        Views.TabWindows.Attach(new ViewModels.ShellWindowGroup(shell));
        // 再生中に閉じても、続きからの位置を保存する
        // 閉じる処理の段階を crash.log に残し（どこで止まったか分かるように）、10 秒たっても終わらなければ終わらせる（ExitWatchdog）
        Task? stopping = null;
        var waitedForFiles = false;
        MainWindow.Closing += (_, args) =>
        {
            if (!waitedForFiles && shell.AllFileWork is { IsCompleted: false } files)
            {
                // 消した・移したもののファイルを、動かし終えてから閉じる（待てなければ、もう一度押すと閉じる）
                waitedForFiles = true;
                args.Cancel = true;
                shell.StatusText = "消した・移したもののファイルを動かし終わったら閉じます（待たずに閉じるときは、もう一度押してください）";
                _ = files.ContinueWith(_ => MainWindow?.Close(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
                return;
            }
            if (create.Unfinished is var (now, lost) && !shell.ConfirmCreate(now + "MediaShelf を閉じますか？", lost, [], "閉じる"))
            {
                args.Cancel = true;
                return;
            }
            UiActivity.Mark("終了処理"); // 閉じる処理（再生を止めて保存する）で止まったら、見張りの記録で分かるように
            ExitWatchdog.Start(kill: () =>
            {
                ViewSettingsStore.Flush(TimeSpan.FromSeconds(2));
                DataMirror.LaunchMirror(placement);
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            }, clues: () => ExitClues.Write(Dispatcher, () => Windows.Cast<Window>(), MediaShelf.App.Collect.CrashLog.Write));
            MediaShelf.App.Collect.CrashLog.Write("終了処理 窓を閉じる");
            create.StopTimers();
            var recovery = shell.StopRecoveryForExitAsync(); // データの救出の Helper も終わらせる
            stopping = Task.Run(() => Task.WhenAll(create.StopForExitAsync(), recovery)); // 生成エンジンと、それが起動した ComfyUI を止める（裏で。終わる前に待つ）
            shell.CancelBackupForExit();
            Views.TabWindows.CloseDetached(MainWindow); // 分けた窓も閉じる（それぞれ再生を止めて位置を保存する）
            shell.StopPlaybackForExit();
            MediaShelf.App.Collect.CrashLog.Write("終了処理 再生を止めて保存した");
        };
        MainWindow.Closed += (_, _) => MediaShelf.App.Collect.CrashLog.Write("終了処理 窓を閉じた");
        // 起動したらホームを出す（v0.57.0）。読み込む前に切り替え、重い「すべて」の一覧を作らない（v0.58.0）。
        // 前回のタブは開き直さない（2026-11-10 ユーザー指定「アプリを開くと勝手に複数タブ開く。これやめてほしい」）。
        // 窓を出す前に切り替えて、最初の画面を 2 度描かない（v1.14.0）
        shell.ShowHome();
        shell.ForgetPages();
        var loadedSource = new TaskCompletionSource(); // ライブラリを読み込み終えた（右クリックの「MediaShelf に追加」はそれから入れる）
        Task WhenLoaded() => loadedSource.Task;
        // 2026-12-16: フォルダーを開くよう頼まれて起動した（ホームの代わりに、そのフォルダーを出す）
        if (FolderArgument.MessageFrom(e.Args, skipExe: false) is { } asked && asked != FolderArgument.HomeMessage)
        {
            // 2026-12-18: 右クリックの「MediaShelf に追加」で起動した（ホームのまま、読み込んでから入れる）
            if (FolderArgument.AddedFolderOf(asked) is { } added)
                _ = Dispatcher.InvokeAsync(() => shell.AddFolderFromWindowsAsync(added, WhenLoaded()));
            else
                shell.OpenFromWindows(asked, inPlace: true);
        }

        var phone = new Create.PhoneCreate(create) { IsInLibrary = shell.IsInCreatedLibrary };
        var desk = new Remote.PhoneDesk(Dispatcher, shell, () => (MainWindow as MainWindow)?.Shell.CollectForPhone(shell), phone, new Create.AppRequests(create, phone)); // 2026-12-17: スマホからの整理と集める
        Task? reload = null;
        // ふつうの MediaShelf として動き始める: ライブラリを読み込み、再走査・自動のタグ
        async Task StartLibrary()
        {
            create.StartSchedule(); // 時刻を決めた生成の予約
            // 品番をタイトルに残すようにした（v1.14.1）ので、前に取り込んだ作品のタイトルを一度だけ読み直してから一覧を読む
            reload = LoadLibraryAsync();
            async Task LoadLibraryAsync()
            {
                // 前回の一覧をキャッシュから先に出し、DB は裏で読み直す（2026-11-12。28 万件で DB から 9 秒ほどかかる）
                await shell.ShowCachedLibraryAsync();
                await shell.RefreshTitlesOnceAsync();
                await shell.RemoveOutsideScopeOnceAsync(); // 2026-11-12: メディアのフォルダーの外で取り込んでいた作品を一度だけ片づける
                await shell.RemoveAutoTagsOnceAsync(); // 2026-11-24: フォルダーから自動で付けたタグを一度だけ外す
                await shell.AddArchiveFormatsOnceAsync(); // 2026-11-28: zip のメディアに rar・7z を一度だけ足す（ADR 0009）
                await shell.ReloadAsync();
            }
            // MediaPick のデータを取り込む（統合の段階2）。ライブラリの読み込みと並べて、裏で済ませる
            var import = Task.Run(() => AppComposition.ImportMediaPick(dataDirectory));
            await reload;
            loadedSource.TrySetResult();
            shell.EnsureAddFolderMenu(); // 2026-12-18: 右クリックの「MediaShelf に追加」（外したことがなければ入れる）
            shell.StartSeriesLookup(); // 2026-12-19: 漫画の題名と作者を裏で調べる（走査の前に、前に調べた題名を使えるようにする）
            shell.StartDlsiteLookup(); // 2026-12-23: 音声作品の情報を DLsite で裏で調べる
            shell.StartAuthorTags(); // 2027-01-02: 作者を「作者:名前」のタグにする
            shell.StartSavedInfo(); // 2027-01-01: 前に hitomi.la から保存した作品に、投稿した日とタグを付ける
            shell.StartNewReleaseWatch(); // 2026-12-18: 持っている漫画の新刊を裏で調べる
            shell.StartShootWatch(); // 2026-12-23: 撮影会・コスプレイベントの日程
            shell.StartEventWatch(); // 2026-12-23: 即売会の新しい回を調べ、登録した作者と結び付ける
            shell.StartShopNewsWatch(); // 2026-12-23: 登録した作者の新作を裏で調べる
            _ = shell.WatchUnbundleAsync(CancellationToken.None); // 2026-12-19: 前の形の zip を、PC を使っていないときに 1 巻ずつの zip に分ける
            desk.Ready();
            shell.AnnounceNewFeatures();
            _ = Task.Run(MediaShelf.Playback.MpvPlayer.Preload); // 初めて動画を開いたときに、画面のスレッドで読み込まない
            _ = shell.ResumeJobsAsync(); // 2026-12-19: 前に閉じたときに途中だった AI のタグ付けの続き
            if (await import is { } imported)
                shell.StatusText = imported;
            // 形式・音楽フォルダーを変えたあと走査し終えていないルートを走査する（v0.52.0）
            await shell.ResumePendingRescansAsync();
            await shell.GroupSplitWorksOnceAsync(); // 2026-12-20: 1 枚ずつの pixiv の作品と、版ごとに分かれた音声作品（2026-12-25）をまとめる
            await shell.SplitGroupedInboxFoldersAsync(); // 2026-12-15: @tmp の作者のフォルダーが丸ごと 1 作品になっているものを、中身ごとの作品にする
            // 2026-11-22: 重複のごみ箱で移したのに、DB が使用中だった・途中で落ちたために DB に残ったファイルを、ライブラリから外す
            await shell.ReconcileRecycledDuplicatesAsync();
            await shell.CountPastSortingAsync(); // 2026-12-30: 新着の整理でよく消す作者を、これまでの操作の記録から 1 度だけ数える
        }

        // エクスプローラーなどからファイルを渡されて起動した: ビュワーだけのモード。起動時の読み込みなどはしない
        // （2026-11-11 ユーザー希望「起動時のバックグラウンド処理を省略してください。完全ビュワーモードにしてください」）。
        // 画像・ZIP・PDF は窓を出す前に開き、ホームを描かずにいきなりビューアを出す（v1.14.0。2026-11-11 ユーザー指摘「立ち上がりが遅く感じる」）。
        // 動画・音声・フォルダーは再生の窓が要るので、窓を出してから開く
        var openPath = OpenFileChannel.PathFromArgs(e.Args, skipExe: false);
        var openedBeforeShow = openPath is not null && File.Exists(openPath)
            && FileClassifier.Classify(openPath) is not (FileCategory.Video or FileCategory.Audio);
        if (openPath is not null)
            shell.EnterViewerOnly(StartLibrary);
        if (openedBeforeShow)
            await shell.OpenFileAsync(openPath!);

        Views.TabWindows.BindBeforeShow(MainWindow); // 2026-11-25: 隠れている画面まで最初に並べない（TabWindows.BindBeforeShow）
        if (background && !_showRequested)
            RunHidden(shell, desk, () => create.Run.IsActive || desk.IsCreating);
        else
            MainWindow.Show();
        // 2026-12-19: ビューア・ゲーム・全画面・電池などの間は、裏の作業の列を休ませる
        shell.DiskRests = Services.DiskRest.Show;
        _jobConditions = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromSeconds(2), System.Windows.Threading.DispatcherPriority.Background,
            (_, _) => shell.UpdateJobConditions(hidden: _showHidden is not null), Dispatcher);
        RenderWarmup.Stop(); // 2026-12-15: 先に始めておいた描画の準備（Program）は、ここで役目が終わる
        Remote.DeskChannel.Listen(desk.HandleAsync, _listening.Token);
        // 2026-11-30: スマホから見るサーバーを「Windows の起動時に起動」にしていて、動いていなければ（更新のあと・トレイから終了したあと）裏で起こす
        if (shell.IsFeatureOn(Core.Features.Feature.Phone))
            _ = Task.Run(Remote.ServerControl.StartIfEnabled);
        // ほかのアプリ（Hiroi など）から「このファイルを開いて」と頼まれたら、窓を前に出して開く（v1.13.0）。
        // 窓ができるまでに届いたものは、ここで開く（2026-11-22。窓を前に出すのは InstanceMessages）
        // 2026-11-30: スマホから見るサーバーのトレイの「設定を開く」（--remote-page）で起動した
        if (e.Args.Contains(Remote.ServerControl.RemotePageArg))
            _ = messages.ReceiveAsync(Remote.ServerControl.RemotePageMessage);
        void UpdateWinE()
        {
            var on = shell.OpensWinE;
            if (on && _winE is null)
                _winE = new WinEHook(() => Dispatcher.InvokeAsync(() => messages.ReceiveAsync(FolderArgument.HomeMessage)));
            else if (!on)
            {
                _winE?.Dispose();
                _winE = null;
            }
        }
        shell.WinEChanged += UpdateWinE;
        UpdateWinE();
        _ = messages.ReadyAsync(async path =>
        {
            // 2026-12-18: 右クリックの「MediaShelf に追加」
            if (FolderArgument.AddedFolderOf(path) is { } added)
            {
                if (shell.IsViewerOnly)
                    _ = shell.LeaveViewerOnlyAsync();
                await shell.AddFolderFromWindowsAsync(added, WhenLoaded());
                return;
            }
            // 2026-12-16: Windows から頼まれたフォルダー・Win+E
            if (path == FolderArgument.HomeMessage || FolderArgument.FolderOf(path) is not null)
            {
                if (shell.IsViewerOnly)
                    _ = shell.LeaveViewerOnlyAsync();
                shell.OpenFromWindows(path, inPlace: false);
                return;
            }
            // スマホから見るサーバーのトレイから「設定を開く」（ファイルではない）
            if (path == Remote.ServerControl.RemotePageMessage)
            {
                shell.OpenRemotePage();
                return;
            }
            // ビュワーだけのモードの間は、ライブラリを読み込まずにそのファイルだけを開く
            await shell.OpenFileAsync(path, shell.IsViewerOnly ? null : reload);
            await shell.LeaveViewerOnlyIfNothingOpenAsync();
        });
        Exit += (_, _) =>
        {
            stopping?.Wait(TimeSpan.FromSeconds(8)); // 間に合わなければ、プロセスが終わるときに一緒に終わる（KillOnCloseJob）
            ViewSettingsStore.Flush(); // 設定は裏で書くので、書き終えてから写す・終わる
            MediaShelf.App.Collect.CrashLog.Write("終了処理 アプリを終える");
            _listening.Cancel();
            _winE?.Dispose();
            DataMirror.LaunchMirror(placement);
        };

        if (openPath is not null)
        {
            if (!openedBeforeShow)
                await shell.OpenFileAsync(openPath);
            await shell.LeaveViewerOnlyIfNothingOpenAsync();
            return;
        }
        await StartLibrary();
    }

    private bool _showRequested;
    private System.Windows.Threading.DispatcherTimer? _jobConditions;
    private Action? _showHidden;
    private Action? _quitHidden;

    /// <summary>窓を出さないまま、スマホから何も頼まれなければ終わるまでの長さ。</summary>
    private static readonly TimeSpan HiddenQuiet = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 窓を出さずに動く（2026-12-17 ユーザー回答「画面を出さずに自動で起こす」）。PC で開かれたら窓を出し、ふつうの MediaShelf になる。
    /// 頼まれなくなって 10 分たち、保存・移動・走査・生成がなければ、自分で終わる。
    /// </summary>
    private void RunHidden(ViewModels.ShellViewModel shell, Remote.PhoneDesk desk, Func<bool> isCreating)
    {
        var window = MainWindow!;
        new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle(); // 保存のための見えないブラウザの親になる
        bool IsBusy() => shell.IsPhoneBusy || shell.IsGameRunning || shell.IsExecuting || !shell.AllFileWork.IsCompleted || shell.IsScanning || shell.IsBackupInProgress || desk.IsCollecting || isCreating();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        var quitWanted = false;
        void Stop()
        {
            timer.Stop();
            _showHidden = _quitHidden = null;
        }
        _showHidden = () =>
        {
            Stop();
            window.Show();
        };
        _quitHidden = () =>
        {
            // ファイルを移している・生成している途中なら、終わってから閉じる（待っている保存は、次に起きたときに続ける）
            if (shell.IsPhoneBusy || shell.IsExecuting || !shell.AllFileWork.IsCompleted || isCreating())
            {
                quitWanted = true;
                timer.Interval = TimeSpan.FromSeconds(1);
                return;
            }
            Stop();
            window.Close();
        };
        timer.Tick += (_, _) =>
        {
            if (quitWanted || desk.Quiet > HiddenQuiet && !IsBusy())
                _quitHidden?.Invoke();
        };
        timer.Start();
    }

    /// <summary>
    /// 出ている窓を前に出す（2 回目の起動・ほかのアプリからファイルを開くよう頼まれたとき）。
    /// 起動の途中はデータを写す・DB を更新している窓、そのあとはメインの窓（2026-11-22）。
    /// </summary>
    private void BringToFront()
    {
        _showHidden?.Invoke();
        var window = MainWindow is { IsVisible: true } main ? main : Windows.OfType<Window>().FirstOrDefault(w => w.IsVisible);
        if (window is null)
            return; // まだ窓を出していない（このあと出す窓は前に出る）
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        window.Activate();
    }
}
