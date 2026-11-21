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

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (!SnapshotOptions.TryParse(e.Args, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            Shutdown(2);
            return;
        }

        if (options is not null)
        {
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

        var (storedDirectory, moved) = AppComposition.ResolveDataDirectory(AppComposition.PreviousDataDirectory, AppComposition.DefaultDataDirectory);
        var copied = AppComposition.CopyLegacyData(AppComposition.LegacyDataDirectory, storedDirectory);
        // .ksanhub が別のドライブ（USB の HDD など）にあれば、SSD に写したもので動かし、終わるたびに書き戻す（2026-11-12）。
        // エクスプローラーから開いたビュワーだけの起動では、写すのを待たせない（写し直しが要るときは .ksanhub 側をそのまま使う）
        var placement = await Views.DataMirrorWindow.PrepareAsync(this, storedDirectory, allowSeed: OpenFileChannel.PathFromArgs(e.Args, skipExe: false) is null);
        var dataDirectory = placement.WorkDirectory;
        MediaShelf.App.Collect.CrashLog.Start(MediaShelf.App.Collect.CollectView.CollectFolder(dataDirectory));
        var library = AppComposition.CreateLibrary(dataDirectory, AppComposition.MigrationBackupDirectory);
        var shell = AppComposition.CreateShell(dataDirectory, library, AppComposition.CreateThumbnails(dataDirectory));
        // 2026-11-20 フリーズ対策の見張り: 画面のスレッドが 0.5 秒以上止まったら、直前の操作などを crash.log に 1 行残す（仕様書の 11.6）
        _stallMonitor = new UiStallMonitor(Dispatcher, () => new UiStallContext(Collect.Downloads.DownloadService.Running, shell.IsBackupInProgress),
            sampleStack: UiStackSampler.Read);
        _stallMonitor.Start();
        UiActivity.Mark("起動");
        // 2026-11-13: 画面の処理で思わぬ例外が出ても、作業の途中でアプリごと終わらないようにする（前は受け止めるところがなく、そのまま終了していた。
        // リスト表示で「フォルダーにまとめる」のグループを出すと落ちていた）。crash.log に残し、下の状態欄で知らせて続ける
        var lastError = "";
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            var text = args.Exception.GetBaseException().Message;
            if (text == lastError)
                return; // 描くたびに同じ例外が出るときに、記録と知らせを繰り返さない
            lastError = text;
            MediaShelf.App.Collect.CrashLog.Write($"画面の処理の例外（続けた）\n{args.Exception}");
            shell.StatusText = $"問題が起きたため、この操作を最後まで行えませんでした（{text}）";
        };
        if (copied)
            shell.StatusText = "以前の場所のライブラリを引き継ぎました（サムネイルは作り直します）";
        else if (moved)
            shell.StatusText = "データの場所を %USERPROFILE%\\.ksanhub\\MediaShelf に移しました";
        MainWindow = new MainWindow { DataContext = shell };
        // 2026-11-18: タブを別の窓に分ける（Views/TabWindows）。分けた窓は作品の一覧をこの窓と共有する
        Views.TabWindows.Attach(new ViewModels.ShellWindowGroup(shell));
        // 再生中に閉じても、続きからの位置を保存する
        // 閉じる処理の段階を crash.log に残し（どこで止まったか分かるように）、10 秒たっても終わらなければ終わらせる（ExitWatchdog）
        MainWindow.Closing += (_, _) =>
        {
            UiActivity.Mark("終了処理"); // 閉じる処理（再生を止めて保存する）で止まったら、見張りの記録で分かるように
            ExitWatchdog.Start(kill: () =>
            {
                DataMirror.LaunchMirror(placement);
                System.Diagnostics.Process.GetCurrentProcess().Kill();
            });
            MediaShelf.App.Collect.CrashLog.Write("終了処理 窓を閉じる");
            Views.TabWindows.CloseDetached(MainWindow); // 分けた窓も閉じる（それぞれ再生を止めて位置を保存する）
            shell.StopPlaybackForExit();
            MediaShelf.App.Collect.CrashLog.Write("終了処理 再生を止めて保存した");
        };
        MainWindow.Closed += (_, _) => MediaShelf.App.Collect.CrashLog.Write("終了処理 窓を閉じた");
        // 起動したらホームを出す（v0.57.0）。読み込む前に切り替え、重い「すべて」の一覧を作らない（v0.58.0）。
        // 前回のタブは開き直さない（2026-11-10 ユーザー指定「アプリを開くと勝手に複数タブ開く。これやめてほしい」）。
        // 窓を出す前に切り替えて、最初の画面を 2 度描かない（v1.14.0）
        shell.ShowHome();

        Task? reload = null;
        // ふつうの MediaShelf として動き始める: ライブラリを読み込み、再走査・自動のタグ
        async Task StartLibrary()
        {
            // 品番をタイトルに残すようにした（v1.14.1）ので、前に取り込んだ作品のタイトルを一度だけ読み直してから一覧を読む
            reload = LoadLibraryAsync();
            async Task LoadLibraryAsync()
            {
                // 前回の一覧をキャッシュから先に出し、DB は裏で読み直す（2026-11-12。28 万件で DB から 9 秒ほどかかる）
                await shell.ShowCachedLibraryAsync();
                await shell.RefreshTitlesOnceAsync();
                await shell.RemoveOutsideScopeOnceAsync(); // 2026-11-12: メディアのフォルダーの外で取り込んでいた作品を一度だけ片づける
                await shell.ReloadAsync();
            }
            // MediaPick のデータを取り込む（統合の段階2）。ライブラリの読み込みと並べて、裏で済ませる
            var import = Task.Run(() => AppComposition.ImportMediaPick(dataDirectory));
            await reload;
            if (await import is { } imported)
                shell.StatusText = imported;
            // 形式・音楽フォルダーを変えたあと走査し終えていないルートを走査する（v0.52.0）
            await shell.ResumePendingRescansAsync();
            // 自動のタグ（v0.40.0）: 前の版で取り込んだ作品にも付ける。一度付けた名前は付け直さない
            await shell.ApplyAutoTagsAsync();
            // 2026-11-22: 重複のごみ箱で移したのに、DB が使用中だった・途中で落ちたために DB に残ったファイルを、ライブラリから外す
            await shell.ReconcileRecycledDuplicatesAsync();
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

        MainWindow.Show();
        // ほかのアプリ（Hiroi など）から「このファイルを開いて」と頼まれたら、窓を前に出して開く（v1.13.0）
        var window = MainWindow;
        OpenFileChannel.Listen(path => Dispatcher.InvokeAsync(async () =>
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            // ビュワーだけのモードの間は、ライブラリを読み込まずにそのファイルだけを開く
            await shell.OpenFileAsync(path, shell.IsViewerOnly ? null : reload);
            await shell.LeaveViewerOnlyIfNothingOpenAsync();
        }), _listening.Token);
        Exit += (_, _) =>
        {
            MediaShelf.App.Collect.CrashLog.Write("終了処理 アプリを終える");
            _listening.Cancel();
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
}
