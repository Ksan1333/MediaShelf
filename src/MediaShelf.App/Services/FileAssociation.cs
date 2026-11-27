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
    /// <summary>HKCU\Software の下の、既定のアプリの設定に出すための情報。</summary>
    private const string CapabilitiesKey = @"MediaShelf\Capabilities";

    /// <summary>
    /// 種類ごとの ProgId と、MediaShelf で開けるようにする拡張子。
    /// 画像に加えて、ドキュメント（ZIP・PDF）と動画も（2026-11-11 ユーザー指摘「その画像やドキュメント、動画が開かない」）。
    /// RAR・7z（CBR・CB7）も（2026-11-28。ADR 0009。前の版で登録した人には、登録し直してもらう。<see cref="IsOutdated"/>）。
    /// </summary>
    public static IReadOnlyList<(string ProgId, string Name, string[] Extensions)> Types { get; } =
    [
        ("MediaShelf.Image", "MediaShelf の画像", [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".tif", ".tiff", ".heic", ".heif"]),
        ("MediaShelf.Document", "MediaShelf のドキュメント", [".zip", ".cbz", ".rar", ".cbr", ".7z", ".cb7", ".pdf"]),
        ("MediaShelf.Video", "MediaShelf の動画", [".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".mpg", ".mpeg", ".m2ts", ".flv", ".m4v"]),
    ];

    /// <summary>MediaShelf で開けるようにする拡張子（すべての種類）。</summary>
    public static IReadOnlyList<string> Extensions { get; } = Types.SelectMany(t => t.Extensions).ToList();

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
        foreach (var (progId, name, _) in Types)
        {
            using var prog = software.CreateSubKey($@"Classes\{progId}");
            prog.SetValue("", name);
            prog.SetValue("FriendlyTypeName", name);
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
        foreach (var (progId, _, extensions) in Types)
        {
            foreach (var extension in extensions)
            {
                using var with = software.CreateSubKey($@"Classes\{extension}\OpenWithProgids");
                with.SetValue(progId, Array.Empty<byte>(), RegistryValueKind.None);
            }
        }
        // Windows の設定の「既定のアプリ」に出す
        using (var capabilities = software.CreateSubKey(CapabilitiesKey))
        {
            capabilities.SetValue("ApplicationName", AppName);
            capabilities.SetValue("ApplicationDescription", "画像・マンガ・動画をまとめて見るアプリ");
            using var associations = capabilities.CreateSubKey("FileAssociations");
            foreach (var (progId, _, extensions) in Types)
            {
                foreach (var extension in extensions)
                    associations.SetValue(extension, progId);
            }
        }
        using (var registered = software.CreateSubKey("RegisteredApplications"))
            registered.SetValue(AppName, @"Software\" + CapabilitiesKey); // HKCU からのパス
    }

    /// <summary>登録を外す（アンインストールのときにも呼ぶ）。</summary>
    public static void Unregister(RegistryKey software, string exeName = "MediaShelf.exe")
    {
        software.DeleteSubKeyTree($@"Classes\Applications\{exeName}", throwOnMissingSubKey: false);
        foreach (var (progId, _, extensions) in Types)
        {
            software.DeleteSubKeyTree($@"Classes\{progId}", throwOnMissingSubKey: false);
            foreach (var extension in extensions)
            {
                using var with = software.OpenSubKey($@"Classes\{extension}\OpenWithProgids", writable: true);
                with?.DeleteValue(progId, throwOnMissingValue: false);
            }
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

    /// <summary>
    /// この exe で、すべての種類とその拡張子を登録してあるか（画像だけを登録した前の版・RAR・7z を足す前の版（2026-11-28）の登録は、登録し直してもらう）。
    /// </summary>
    public static bool IsRegistered(RegistryKey software, string exe) =>
        Types.All(type => HasCommand(software, type.ProgId, exe) && type.Extensions.All(extension => Lists(software, extension, type.ProgId)));

    /// <summary>この exe の登録はあるが、あとから足した種類・拡張子が入っていない（前の版で登録したまま）か。</summary>
    public static bool IsOutdated(RegistryKey software, string exe) =>
        Types.Any(type => HasCommand(software, type.ProgId, exe)) && !IsRegistered(software, exe);

    private static bool HasCommand(RegistryKey software, string progId, string exe)
    {
        using var open = software.OpenSubKey($@"Classes\{progId}\shell\open\command");
        return string.Equals(open?.GetValue("") as string, CommandFor(exe), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>拡張子の「プログラムから開く」の候補に、その ProgId が入っているか。</summary>
    private static bool Lists(RegistryKey software, string extension, string progId)
    {
        using var with = software.OpenSubKey($@"Classes\{extension}\OpenWithProgids");
        return with is not null && with.GetValueNames().Contains(progId, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>エクスプローラーに関連付けが変わったことを知らせる。</summary>
    public static void NotifyShell() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); // SHCNE_ASSOCCHANGED

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
