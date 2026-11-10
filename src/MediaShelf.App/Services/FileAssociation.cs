using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MediaShelf.App.Services;

/// <summary>
/// エクスプローラーで画像を開いたら MediaShelf で開けるようにする（v1.13.0。2026-11-11 ユーザー希望「エクスプローラーで画像を開いたらMediaShelfが開くようにしたい」）。
/// 利用者ごと（HKCU）に「プログラムから開く」の候補と、Windows の既定のアプリの設定に MediaShelf を出す。
/// 既定のアプリそのものは Windows が利用者に選ばせる決まりなので、アプリからは切り替えない（設定の画面を開いて選んでもらう）。
/// 開くときは <c>MediaShelf.exe --open-file "%1"</c>（<see cref="OpenFileChannel"/>。動いている MediaShelf があればそちらで開く）。
/// </summary>
public static class FileAssociation
{
    public const string AppName = "MediaShelf";
    public const string ProgId = "MediaShelf.Image";
    /// <summary>HKCU\Software の下の、既定のアプリの設定に出すための情報。</summary>
    private const string CapabilitiesKey = @"MediaShelf\Capabilities";

    /// <summary>MediaShelf で開けるようにする画像の拡張子。</summary>
    public static IReadOnlyList<string> Extensions { get; } =
        [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".tif", ".tiff", ".heic", ".heif"];

    /// <summary>
    /// 登録に書く exe。KsanHub（Velopack）で入れたものは更新で current\ の中身が入れ替わるので、その上の起動用の exe（引数はそのまま渡る）にする。
    /// </summary>
    public static string LauncherPath(string processPath)
    {
        var folder = Path.GetDirectoryName(processPath);
        if (folder is not null && string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(folder) is { } parent && File.Exists(Path.Combine(parent, Path.GetFileName(processPath))))
            return Path.Combine(parent, Path.GetFileName(processPath));
        return processPath;
    }

    /// <summary>
    /// 登録に書く exe を選ぶ。KsanHub で入れた MediaShelf（%LOCALAPPDATA%\MediaShelf）があれば、手元でビルドした exe から起動していても
    /// そちらにする（手元の exe は消すことがあるため。2026-11-11 ユーザー希望「Claude\MediaShelfは将来的に消すのでインストール先の…」）。
    /// </summary>
    public static string PreferredExe(string processPath, string? installRoot = null)
    {
        installRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
        var stub = Path.Combine(installRoot, "MediaShelf.exe");
        if (File.Exists(stub) && File.Exists(Path.Combine(installRoot, "current", "MediaShelf.exe")))
            return stub;
        return LauncherPath(processPath);
    }

    public static string CommandFor(string exe) => $"\"{exe}\" {OpenFileChannel.Argument} \"%1\"";

    /// <summary>登録する（software は HKCU\Software。テストでは別の場所を渡す）。</summary>
    public static void Register(RegistryKey software, string exe)
    {
        var command = CommandFor(exe);
        using (var prog = software.CreateSubKey($@"Classes\{ProgId}"))
        {
            prog.SetValue("", "MediaShelf の画像");
            prog.SetValue("FriendlyTypeName", "MediaShelf の画像");
            using (var icon = prog.CreateSubKey("DefaultIcon"))
                icon.SetValue("", $"\"{exe}\",0");
            using (var open = prog.CreateSubKey(@"shell\open\command"))
                open.SetValue("", command);
        }
        // 「プログラムから開く」の候補
        using (var app = software.CreateSubKey($@"Classes\Applications\{Path.GetFileName(exe)}"))
        {
            app.SetValue("FriendlyAppName", AppName);
            using (var open = app.CreateSubKey(@"shell\open\command"))
                open.SetValue("", command);
            using var types = app.CreateSubKey("SupportedTypes");
            foreach (var extension in Extensions)
                types.SetValue(extension, "");
        }
        foreach (var extension in Extensions)
        {
            using var with = software.CreateSubKey($@"Classes\{extension}\OpenWithProgids");
            with.SetValue(ProgId, Array.Empty<byte>(), RegistryValueKind.None);
        }
        // Windows の設定の「既定のアプリ」に出す
        using (var capabilities = software.CreateSubKey(CapabilitiesKey))
        {
            capabilities.SetValue("ApplicationName", AppName);
            capabilities.SetValue("ApplicationDescription", "画像・マンガ・動画をまとめて見るアプリ");
            using var associations = capabilities.CreateSubKey("FileAssociations");
            foreach (var extension in Extensions)
                associations.SetValue(extension, ProgId);
        }
        using (var registered = software.CreateSubKey("RegisteredApplications"))
            registered.SetValue(AppName, @"Software\" + CapabilitiesKey); // HKCU からのパス
    }

    /// <summary>登録を外す（アンインストールのときにも呼ぶ）。</summary>
    public static void Unregister(RegistryKey software, string exeName = "MediaShelf.exe")
    {
        software.DeleteSubKeyTree($@"Classes\{ProgId}", throwOnMissingSubKey: false);
        software.DeleteSubKeyTree($@"Classes\Applications\{exeName}", throwOnMissingSubKey: false);
        foreach (var extension in Extensions)
        {
            using var with = software.OpenSubKey($@"Classes\{extension}\OpenWithProgids", writable: true);
            with?.DeleteValue(ProgId, throwOnMissingValue: false);
        }
        software.DeleteSubKeyTree(CapabilitiesKey, throwOnMissingSubKey: false);
        using (var own = software.OpenSubKey(AppName))
        {
            // ほかに何も入っていなければ MediaShelf のキーも消す
            if (own is { SubKeyCount: 0, ValueCount: 0 })
            {
                own.Dispose();
                software.DeleteSubKey(AppName, throwOnMissingSubKey: false);
            }
        }
        using (var registered = software.OpenSubKey("RegisteredApplications", writable: true))
            registered?.DeleteValue(AppName, throwOnMissingValue: false);
    }

    /// <summary>この exe で登録してあるか。</summary>
    public static bool IsRegistered(RegistryKey software, string exe)
    {
        using var open = software.OpenSubKey($@"Classes\{ProgId}\shell\open\command");
        return string.Equals(open?.GetValue("") as string, CommandFor(exe), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>エクスプローラーに関連付けが変わったことを知らせる。</summary>
    public static void NotifyShell() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
