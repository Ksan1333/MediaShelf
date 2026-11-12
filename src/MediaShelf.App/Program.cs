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
        VelopackApp.Build().OnBeforeUninstallFastCallback(_ => RemoveFileAssociation()).Run();

        var args = Environment.GetCommandLineArgs();
        if (IsKsanHubInstall(args)) return;
        // 終わったあとの書き戻し（SSD の作業用 → .ksanhub。2026-11-12）: 画面を出さずに写して終わる
        if (args.Contains(Services.DataMirror.MirrorArg))
        {
            Environment.ExitCode = Services.DataMirror.RunMirrorProcess(args);
            return;
        }

        // ほかのアプリから開くファイルを頼まれた（v1.13.0）: MediaShelf がもう動いていれば、そちらに渡して終わる
        // （画面の書き出し（--render-snapshot）では、動いている MediaShelf に触れない）
        if (!args.Contains("--render-snapshot") && Services.OpenFileChannel.PathFromArgs(args) is { } path && Services.OpenFileChannel.TrySend(path))
            return;

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }

    private static void RemoveFileAssociation()
    {
        try
        {
            using var software = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software", writable: true);
            if (software is not null)
                Services.FileAssociation.Unregister(software);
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
