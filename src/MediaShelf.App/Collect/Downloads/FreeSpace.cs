using MediaShelf.Collecting;
using System.IO;
using System.Runtime.InteropServices;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>フォルダのあるドライブの空き容量（ネットワークフォルダにも対応）。</summary>
static class FreeSpace
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(string directory, out ulong freeForUser, out ulong total, out ulong totalFree);

    /// <summary>利用者が使える空きバイト数。分からなければ null（その場合は止めない）。</summary>
    public static long? Of(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            // まだ作っていないフォルダ（再生リスト名など）は、存在する親フォルダで調べる
            var dir = Path.GetFullPath(folder);
            while (!Directory.Exists(dir))
            {
                var parent = Path.GetDirectoryName(dir);
                if (parent is null) return null;
                dir = parent;
            }
            return GetDiskFreeSpaceEx(dir, out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
