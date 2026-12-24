using System.ComponentModel;
using System.Diagnostics;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>
/// ファイルを既定のアプリで、フォルダーをエクスプローラーで開く。EXE・スクリプトは開かない（ゲーム起動は P2 の別経路）。
/// 既定のアプリが MediaShelf 自身のファイルも開かない（<see cref="OpenResult.SelfAssociated"/>。2026-11-28）。
/// プロセス起動と既定のアプリの調べ方はテストで差し替えられるように委譲する（start だけを渡したときは、既定のアプリを調べない）。
/// </summary>
public sealed class ShellFileOpener(Func<ProcessStartInfo, Process?>? start = null, Func<string, string?>? defaultApp = null) : IFileOpener
{
    private readonly Func<ProcessStartInfo, Process?> _start = start ?? Process.Start;
    private readonly Func<string, string?> _defaultApp = defaultApp ?? (start is null ? DefaultExecutable : _ => null);

    public OpenResult Open(string fullPath)
    {
        ProcessStartInfo info;
        if (Directory.Exists(fullPath))
        {
            info = ExplorerAt(fullPath);
        }
        else if (!File.Exists(fullPath))
        {
            return OpenResult.NotFound;
        }
        else if (FileClassifier.IsLaunchBlocked(Path.GetFileName(fullPath)))
        {
            return OpenResult.Blocked;
        }
        else if (IsSelf(_defaultApp(Path.GetExtension(fullPath))))
        {
            return OpenResult.SelfAssociated;
        }
        else
        {
            info = new ProcessStartInfo(fullPath) { UseShellExecute = true };
        }

        return Start(info);
    }

    /// <summary>
    /// 既定のアプリの EXE が MediaShelf か。インストール版の入り口（%LOCALAPPDATA%\MediaShelf\MediaShelf.exe）と本体（current の中）で
    /// 場所が違うので、名前で比べる（開発のビルドも MediaShelf.exe）。
    /// </summary>
    private static bool IsSelf(string? executable) =>
        !string.IsNullOrWhiteSpace(executable)
        && Path.GetFileName(executable.Trim().Trim('"')).Equals("MediaShelf.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>拡張子（「.rar」）の既定のアプリの EXE のパス（エクスプローラーでダブルクリックしたときに開くもの）。分からなければ null。</summary>
    private static string? DefaultExecutable(string extension)
    {
        if (string.IsNullOrEmpty(extension))
            return null;
        try
        {
            uint size = 0;
            // 1 回目で長さを聞く（S_FALSE）。動詞は既定（ShellExecute と同じ）
            if (AssocQueryString(AssocfInitIgnoreUnknown, AssocstrExecutable, extension, null, null, ref size) != 1 || size == 0)
                return null;
            var buffer = new char[size];
            if (AssocQueryString(AssocfInitIgnoreUnknown, AssocstrExecutable, extension, null, buffer, ref size) != 0 || size == 0)
                return null;
            return new string(buffer, 0, (int)size - 1);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private const uint AssocfInitIgnoreUnknown = 0x400;
    private const uint AssocstrExecutable = 2;

    [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int AssocQueryString(uint flags, uint str, string pszAssoc, string? pszExtra, [System.Runtime.InteropServices.Out] char[]? pszOut, ref uint pcchOut);

    public OpenResult Reveal(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return OpenResult.NotFound;
        return Start(ExplorerSelecting(fullPath));
    }

    /// <summary>エクスプローラーで場所を開く。explorer は「,」を引数の区切りとして読むので、「,」の入ったパスは引用符で囲む（囲まないと別の場所が開く）。</summary>
    public static ProcessStartInfo ExplorerAt(string place)
    {
        if (place.Contains(','))
            return new("explorer.exe", "\"" + place + "\"") { UseShellExecute = false };
        var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        info.ArgumentList.Add(place);
        return info;
    }

    /// <summary>
    /// エクスプローラーで開いて、そのファイル・フォルダーを選ぶ。explorer は「/select,"パス"」を 1 つの引数として解釈する
    /// （ArgumentList の引用符付けでは選べない）。パスに " は含まれない。
    /// </summary>
    public static ProcessStartInfo ExplorerSelecting(string fullPath) => new("explorer.exe", "/select,\"" + fullPath + "\"") { UseShellExecute = false };

    public OpenResult OpenWith(string fullPath)
    {
        if (!File.Exists(fullPath))
            return OpenResult.NotFound;
        // OpenAs_RunDLL は残りの引数全体をパスとして読む（引用符は付けない）
        return Start(new ProcessStartInfo("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + fullPath) { UseShellExecute = false });
    }

    /// <remarks>プロパティの画面はこのプロセスの中に出る（UI のスレッドから呼ぶ）。</remarks>
    public OpenResult ShowProperties(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return OpenResult.NotFound;
        try
        {
            return SHObjectProperties(IntPtr.Zero, SHOP_FILEPATH, fullPath, null) ? OpenResult.Opened : OpenResult.Failed;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return OpenResult.Failed;
        }
    }

    public string? TypeName(string fullPath)
    {
        try
        {
            // 拡張子だけで調べる（ファイルは開かない）
            return SHGetFileInfo(Path.GetFileName(fullPath), FileAttributeNormal, out var info, (uint)System.Runtime.InteropServices.Marshal.SizeOf<SHFILEINFO>(),
                ShgfiTypeName | ShgfiUseFileAttributes) != IntPtr.Zero && info.szTypeName is { Length: > 0 } name ? name : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private const uint FileAttributeNormal = 0x80;
    private const uint ShgfiTypeName = 0x400;
    private const uint ShgfiUseFileAttributes = 0x10;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;

        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;

        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", EntryPoint = "SHGetFileInfoW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    private const uint SHOP_FILEPATH = 0x2;

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    private OpenResult Start(ProcessStartInfo info)
    {
        try
        {
            using var process = _start(info);
            return OpenResult.Opened;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return OpenResult.Failed;
        }
    }
}
