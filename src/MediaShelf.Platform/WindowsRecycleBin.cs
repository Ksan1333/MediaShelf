using System.Runtime.InteropServices;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>
/// Windows のごみ箱へ移す（§5.13）。SHFileOperation に FOF_ALLOWUNDO を付けて呼ぶ。
/// ごみ箱に入らない場合に黙って完全削除されないよう、事前にドライブを確かめ、FOF_WANTNUKEWARNING も付ける
/// （完全削除になるときは Windows の確認が出る）。
/// </summary>
public sealed partial class WindowsRecycleBin : IRecycleBin
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    public string? CheckAvailable(string fullPath)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(fullPath));
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            return "ネットワーク上のフォルダーにはごみ箱がないため、削除しません";
        DriveType type;
        try
        {
            type = new DriveInfo(root).DriveType;
        }
        catch (ArgumentException)
        {
            return "ドライブを確認できないため、削除しません";
        }
        if (type is not (DriveType.Fixed or DriveType.Removable))
            return "このドライブにはごみ箱がないため、削除しません";

        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        return SHQueryRecycleBinW(root, ref info) == 0 ? null : "このドライブではごみ箱が使えないため、削除しません";
    }

    /// <summary>
    /// ごみ箱の上限（ドライブごとの設定 MaxCapacity。なければ Windows の既定のドライブの 5%）を超えるもの・「すぐに削除する」（NukeOnDelete）のドライブは入れない
    /// （Windows が「完全に削除しますか」を聞いてきて、裏に隠れたまま止まることがある。2026-11-23 完全バックアップで消したものを Windows のごみ箱へ入れるため）。
    /// </summary>
    public string? CheckFits(string fullPath, long bytes)
    {
        if (CheckAvailable(fullPath) is { } unavailable)
            return unavailable;
        var root = Path.GetPathRoot(Path.GetFullPath(fullPath))!;
        long? maxBytes = null;
        var buffer = new char[64];
        if (GetVolumeNameForVolumeMountPointW(root, buffer, buffer.Length)
            && new string(buffer).TrimEnd('\0') is var volume && volume.IndexOf('{') is var open and >= 0 && volume.IndexOf('}') is var close and > 0)
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + volume[open..(close + 1)]);
            if (key?.GetValue("NukeOnDelete") is int nuke && nuke != 0)
                return "このドライブのごみ箱は「すぐに削除する」設定のため";
            if (key?.GetValue("MaxCapacity") is int megabytes && megabytes > 0)
                maxBytes = megabytes * 1024L * 1024L;
        }
        try
        {
            maxBytes ??= new DriveInfo(root).TotalSize / 20;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "ドライブの大きさが分からないため";
        }
        return bytes > maxBytes ? "ごみ箱の上限より大きいため" : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, char[] volumeName, int length);

    /// <summary>シェルの操作は STA で行う（完全削除の警告ダイアログが出ることがあるため）。呼び出し元のスレッドは問わない。</summary>
    public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
    {
        string? result = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = MoveCore(fullPaths);
            }
            catch (Exception ex)
            {
                result = $"ごみ箱へ移せませんでした（{ex.Message}）"; // 裏のスレッドから漏らすと、アプリごと終わる
            }
        }) { IsBackground = true, Name = "MediaShelf recycle" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    /// <summary>
    /// ごみ箱へ移したものを元の場所へ戻す（2026-11-20）。ドライブごとに、そのドライブのごみ箱のこのユーザーのフォルダー
    /// （<c>X:\$Recycle.Bin\&lt;SID&gt;</c>）から探す（<see cref="RecycleBinFolder"/>）。戻したらエクスプローラーにも知らせる。
    /// </summary>
    public string? Restore(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc)
    {
        if (fullPaths.Count == 0)
            return null;
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        if (sid is null)
            return "ごみ箱の場所が分からないため、戻せません";
        string? error = null;
        foreach (var drive in fullPaths.GroupBy(p => Path.GetPathRoot(Path.GetFullPath(p)) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            if (drive.Key.Length == 0 || drive.Key.StartsWith(@"\\", StringComparison.Ordinal))
            {
                error ??= "ネットワーク上のフォルダーにはごみ箱がないため、戻せません";
                continue;
            }
            var bin = Path.Combine(drive.Key, "$Recycle.Bin", sid);
            var (restored, failed) = RecycleBinFolder.Restore(bin, [.. drive], deletedAfterUtc);
            error ??= failed;
            foreach (var path in restored)
                Notify(path);
        }
        if (fullPaths.Count > 0)
            SHUpdateRecycleBinIcon();
        return error;
    }

    /// <summary>すべてのドライブのごみ箱に入っているもの（このユーザーの分。眠っているドライブは起きるまで待つので、裏で呼ぶ）。</summary>
    public IReadOnlyList<RecycledItem> List()
    {
        if (System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value is not { } sid)
            return [];
        var items = new List<RecycledItem>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is DriveType.Fixed or DriveType.Removable && drive.IsReady)
                items.AddRange(RecycleBinFolder.List(Path.Combine(drive.Name, "$Recycle.Bin", sid)));
        }
        return items;
    }

    public (IReadOnlyList<RecycledItem> Done, string? Error) Restore(IReadOnlyList<RecycledItem> items)
    {
        var result = RecycleBinFolder.Restore(items);
        foreach (var item in result.Done)
            Notify(item.OriginalPath);
        SHUpdateRecycleBinIcon();
        return result;
    }

    public (IReadOnlyList<RecycledItem> Done, string? Error) Purge(IReadOnlyList<RecycledItem> items)
    {
        var result = RecycleBinFolder.Purge(items);
        SHUpdateRecycleBinIcon();
        return result;
    }

    /// <summary>戻したものをエクスプローラーに知らせる（開いているウィンドウの表示を新しくする）。</summary>
    private static void Notify(string path)
    {
        const int SHCNE_CREATE = 0x00000002;
        const int SHCNE_MKDIR = 0x00000008;
        const uint SHCNF_PATHW = 0x0005;
        const uint SHCNF_FLUSHNOWAIT = 0x3000;
        try
        {
            SHChangeNotify(Directory.Exists(path) ? SHCNE_MKDIR : SHCNE_CREATE, SHCNF_PATHW | SHCNF_FLUSHNOWAIT, path, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    private static string? MoveCore(IReadOnlyList<string> fullPaths)
    {
        if (fullPaths.Count == 0)
            return null;
        // pFrom は NUL 区切り・NUL 2 つで終わる
        var from = string.Join('\0', fullPaths.Select(Path.GetFullPath)) + "\0\0";
        var operation = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = from,
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_WANTNUKEWARNING | FOF_SILENT | FOF_NOERRORUI,
        };
        var result = SHFileOperationW(ref operation);
        if (result != 0)
            return $"ごみ箱へ移せませんでした（コード 0x{result:X}）";
        return operation.fAnyOperationsAborted ? "ごみ箱への移動が中止されました" : null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, IntPtr dwItem2);

    [DllImport("shell32.dll")]
    private static extern int SHUpdateRecycleBinIcon();
}
