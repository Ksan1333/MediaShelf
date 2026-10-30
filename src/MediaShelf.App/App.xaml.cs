using System.Windows;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;

namespace MediaShelf.App;

public partial class App : Application
{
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

        var dataDirectory = AppComposition.DefaultDataDirectory;
        var copied = AppComposition.CopyLegacyData(AppComposition.LegacyDataDirectory, dataDirectory);
        var library = AppComposition.CreateLibrary(dataDirectory);
        var shell = AppComposition.CreateShell(dataDirectory, library, AppComposition.CreateThumbnails(dataDirectory));
        if (copied)
            shell.StatusText = "以前の場所のライブラリを引き継ぎました（サムネイルは作り直します）";
        MainWindow = new MainWindow { DataContext = shell };
        // 再生中に閉じても、続きからの位置を保存する
        MainWindow.Closing += (_, _) => shell.StopPlaybackForExit();
        MainWindow.Show();
        await shell.ReloadAsync();
        // 待っているバックアップへの反映と、期限が来たバックアップ削除予定を行う（§5.12）
        await shell.ProcessBackupsAsync();
        // 自動のタグ（v0.40.0）: 前の版で取り込んだ作品にも付ける。一度付けた名前は付け直さない
        await shell.ApplyAutoTagsAsync();
    }
}
