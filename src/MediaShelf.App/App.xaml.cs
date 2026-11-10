using System.Windows;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;

namespace MediaShelf.App;

public partial class App : Application
{
    private readonly CancellationTokenSource _listening = new();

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

        // --sample: ガイドの「サンプルで試す」（v0.42.0）。一時領域の架空ライブラリと専用のデータ領域で開き、ふだんのデータには触れない
        var sample = e.Args.Contains(SampleLibrary.Argument);
        var (dataDirectory, moved) = sample ? (SampleLibrary.Create(AppComposition.CreateLibrary), false)
            : AppComposition.ResolveDataDirectory(AppComposition.PreviousDataDirectory, AppComposition.DefaultDataDirectory);
        var copied = !sample && AppComposition.CopyLegacyData(AppComposition.LegacyDataDirectory, dataDirectory);
        var library = AppComposition.CreateLibrary(dataDirectory);
        var shell = AppComposition.CreateShell(dataDirectory, library, AppComposition.CreateThumbnails(dataDirectory));
        shell.IsSample = sample;
        if (copied)
            shell.StatusText = "以前の場所のライブラリを引き継ぎました（サムネイルは作り直します）";
        else if (moved)
            shell.StatusText = "データの場所を %USERPROFILE%\\.ksanhub\\MediaShelf に移しました";
        MainWindow = new MainWindow { DataContext = shell };
        if (sample)
        {
            MainWindow.Title = "MediaShelf（サンプル）";
            Exit += (_, _) => SampleLibrary.Remove(dataDirectory);
        }
        // 再生中に閉じても、続きからの位置を保存する
        MainWindow.Closing += (_, _) =>
        {
            shell.StopPlaybackForExit();
        };
        MainWindow.Show();
        // 起動したらホームを出す（v0.57.0）。読み込む前に切り替え、重い「すべて」の一覧を作らない（v0.58.0）。
        // 前回のタブは開き直さない（2026-11-10 ユーザー指定「アプリを開くと勝手に複数タブ開く。これやめてほしい」）
        if (!sample)
            shell.ShowHome();
        var reload = shell.ReloadAsync();
        if (!sample)
        {
            // ほかのアプリ（Hiroi など）から「このファイルを開いて」と頼まれたら、窓を前に出して開く（v1.13.0）
            var window = MainWindow;
            OpenFileChannel.Listen(path => Dispatcher.InvokeAsync(async () =>
            {
                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;
                window.Activate();
                await shell.OpenFileAsync(path, reload);
            }), _listening.Token);
            Exit += (_, _) => _listening.Cancel();
        }
        // 渡されたファイルは、一覧を読み込み終わるのを待たずに開き始める（ライブラリの外のファイルはすぐ開く）
        var opening = sample ? null : OpenFileChannel.PathFromArgs(e.Args, skipExe: false) is { } openPath ? shell.OpenFileAsync(openPath, reload) : null;
        await reload;
        if (sample)
        {
            await shell.ScanAllCommand.ExecuteAsync(null);
            shell.StatusText = "サンプル: 架空のライブラリです。新着の整理で入れる先へ移したり、消したりしても、あなたのライブラリには影響しません（閉じると消えます）";
            return;
        }
        // はじめての起動（ルートがなく、ガイドを見ていない）なら、ガイドを最初の章から出す（§5.14）
        shell.ShowGuideOnFirstRun();
        if (opening is not null)
            await opening;
        // 形式・音楽フォルダーを変えたあと走査し終えていないルートを走査する（v0.52.0）
        await shell.ResumePendingRescansAsync();
        // 自動のタグ（v0.40.0）: 前の版で取り込んだ作品にも付ける。一度付けた名前は付け直さない
        await shell.ApplyAutoTagsAsync();
    }
}
