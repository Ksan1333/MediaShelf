using Velopack;

namespace MediaShelf.App;

/// <summary>起動の入口。インストーラー（Velopack, ADR 0003）のフックを、WPF を起動する前に処理する。</summary>
public static class Program
{
    /// <summary>
    /// KsanHub がインストーラーに渡す引数（<c>Setup.exe --silent -- --ksanhub-installed</c>）。
    /// Velopack の Setup.exe は入れ終わるとアプリを必ず起動するので、この引数で起動されたときは画面を出さずに終わる。
    /// </summary>
    public const string KsanHubInstalledArg = "--ksanhub-installed";

    [STAThread]
    public static void Main()
    {
        // インストール・更新・アンインストール時に Velopack が渡す引数だけを処理する（通常の起動では何もしない）
        // アンインストールのときは、エクスプローラーから開く登録（v1.13.0）も消す
        // 2026-11-30: スマホから見るサーバー（--server）が動いていると、更新・アンインストールでファイルを置き換えられないので、先に終わってもらう。
        // アンインストールのときは、Windows の起動時の起動も外す。更新のあとは、MediaShelf を開いたとき（App の起動）に戻す
        VelopackApp.Build()
            .OnBeforeUpdateFastCallback(_ => Remote.ServerControl.Quit(TimeSpan.FromSeconds(15)))
            .OnBeforeUninstallFastCallback(_ =>
            {
                Remote.ServerControl.Quit(TimeSpan.FromSeconds(15));
                Remote.ServerControl.SetAutostart(false);
                RemoveFileAssociation();
            })
            .Run();

        var args = Environment.GetCommandLineArgs();
        if (IsKsanHubInstall(args)) return;
        // 終わったあとの書き戻し（SSD の作業用 → .ksanhub。2026-11-12）: 画面を出さずに写して終わる
        if (args.Contains(Services.DataMirror.MirrorArg))
        {
            Environment.ExitCode = Services.DataMirror.RunMirrorProcess(args);
            return;
        }

        // 同人誌・CG 集を DLsite で探す決め方の試し（tools\dlsite-books-trial.ps1）：画面を出さず、結果の表を書いて終わる
        if (args.Contains(Collect.DlsiteBookTrial.Arg))
        {
            Environment.ExitCode = Collect.DlsiteBookTrial.RunProcess(args);
            return;
        }

        // DLsite の試しで決まらなかった本が hitomi.la で何冊見つかるかの試し（tools\hitomi-books-trial.ps1）：画面を出さず、数を書いて終わる
        if (args.Contains(Collect.HitomiBookTrial.Arg))
        {
            Environment.ExitCode = Collect.HitomiBookTrial.RunProcess(args);
            return;
        }

        // 公式の「サークルスペース地図」を読む部分の試し（tools\comike-map-trial.ps1）：画面を出さず、読めた数を書いて終わる
        if (args.Contains(Collect.ComikeMapTrial.Arg))
        {
            Environment.ExitCode = Collect.ComikeMapTrial.RunProcess(args);
            return;
        }

        // 2026-11-30: スマホから見るサーバー（タスクトレイに常駐。窓のある MediaShelf とは別のプロセス）
        if (args.Contains(Remote.ServerControl.ServerArg))
        {
            Environment.ExitCode = Remote.ServerMode.Run(args);
            return;
        }
        // tools\publish-local.ps1 が入れ替える前に呼ぶ：動いているサーバーに終わってもらう（プロセスは終了させない。15 秒待つ）
        if (args.Contains(Remote.ServerControl.QuitArg))
        {
            Environment.ExitCode = Remote.ServerControl.Quit(TimeSpan.FromSeconds(15)) ? 0 : 1;
            return;
        }

        // 2026-12-16: フォルダー・Win+E を MediaShelf で開く設定のとき。出せないもの（コントロールパネルなど）は、起動せずにエクスプローラーへ渡す
        var folder = Services.FolderArgument.MessageFrom(args);
        if (folder is not null && Services.FolderArgument.IsForExplorer(folder))
        {
            Services.FolderArgument.HandToExplorer(folder);
            return;
        }

        // 2026-11-22 ユーザー希望「2 回目に起動したときは、新しく開かずに 1 つ目の窓を前に出す」: MediaShelf は 1 つだけ動かす（SingleInstance）。
        // もう動いていれば、そちらの窓を前に出して（ほかのアプリから開くファイルを頼まれたとき（v1.13.0）は、そのファイルを渡して）終わる。
        // 画面の書き出し（--render-snapshot）では、動いている MediaShelf に触れない
        Services.SingleInstance? instance = null;
        if (!args.Contains("--render-snapshot"))
        {
            // 2026-11-30: スマホから見るサーバーのトレイの「設定を開く」（--remote-page）なら、そのページを開いてもらう
            instance = Services.SingleInstance.Claim(Services.OpenFileChannel.PathFromArgs(args) ?? folder
                ?? (args.Contains(Remote.ServerControl.RemotePageArg) ? Remote.ServerControl.RemotePageMessage
                    : args.Contains(Remote.ServerControl.BackgroundArg) ? Remote.ServerControl.BackgroundMessage : Services.OpenFileChannel.ActivateMessage));
            if (instance.Result != Services.SingleInstanceResult.Owner)
            {
                if (instance.Result == Services.SingleInstanceResult.NoAnswer && !args.Contains(Remote.ServerControl.BackgroundArg))
                    System.Windows.MessageBox.Show(
                        "MediaShelf はもう動いていますが、応答がありません。\n\n少し待ってからもう一度開くか、タスク マネージャーで MediaShelf を終了してから開いてください。",
                        "MediaShelf", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                instance.Dispose();
                return;
            }
        }

        // 2026-12-15: 描画の準備を先に別のスレッドで始めておく（窓を出したら App が終わらせる）。画面の書き出しでは使わない
        if (instance is not null)
            Services.RenderWarmup.Start();
        try
        {
            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
        finally
        {
            Services.RenderWarmup.Stop(); // 窓を出す前に終わったとき（DB の更新をやめたなど）
            instance?.Dispose(); // 閉じたらすぐ、次の起動が動けるようにする（プロセスが終わるのを待たせない）
        }
    }

    private static void RemoveFileAssociation()
    {
        try
        {
            using var software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true);
            if (software is not null)
            {
                Services.FolderHandler.SetFolders(software, "", on: false); // 2026-12-16: 前の登録（エクスプローラー・ほかのアプリ）に戻す
                Services.FolderHandler.SetWinE(software, "", on: false);
                Services.FolderHandler.SetAddMenu(software, "", on: false); // 2026-12-18: 右クリックの「MediaShelf に追加」
                Services.FileAssociation.Unregister(software);
            }
            Services.FileAssociation.NotifyShell();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            // 消せなくてもアンインストールは続ける
        }
    }

    /// <summary>KsanHub から入れた直後の起動か（そのときは画面を出さない）。先頭は exe のパスなので見ない。</summary>
    public static bool IsKsanHubInstall(IEnumerable<string> args) =>
        args.Skip(1).Any(a => string.Equals(a, KsanHubInstalledArg, StringComparison.OrdinalIgnoreCase));
}
