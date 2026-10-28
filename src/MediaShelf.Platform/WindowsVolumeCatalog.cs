using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>Win32 のボリューム API でボリューム GUID・シリアル・ラベルを取得する（読み取りのみ）。</summary>
public sealed partial class WindowsVolumeCatalog : IVolumeCatalog
{
    private const int MaxPath = 1024;

    public IReadOnlyList<VolumeInfo> GetMountedVolumes()
    {
        var volumes = new List<VolumeInfo>();
        var name = new char[MaxPath];
        var handle = FindFirstVolumeW(name, name.Length);
        if (handle == InvalidHandle)
            return volumes;
        try
        {
            do
            {
                var volumeName = ToString(name);
                var mount = FirstMountPath(volumeName);
                if (mount is not null && TryGetInfo(volumeName, mount, out var info))
                    volumes.Add(info);
            }
            while (FindNextVolumeW(handle, name, name.Length));
        }
        finally
        {
            FindVolumeClose(handle);
        }
        return volumes;
    }

    public bool TryLocate(string fullPath, [NotNullWhen(true)] out VolumeInfo? volume, out string relativePath)
    {
        volume = null;
        relativePath = "";
        var buffer = new char[MaxPath];
        if (!GetVolumePathNameW(fullPath, buffer, buffer.Length))
            return false;
        var mount = ToString(buffer);

        var volumeName = new char[MaxPath];
        if (!GetVolumeNameForVolumeMountPointW(mount, volumeName, volumeName.Length))
            return false; // ネットワークドライブ等は P1 では非対応
        if (!TryGetInfo(ToString(volumeName), mount, out volume))
            return false;

        var relative = Path.GetRelativePath(mount, fullPath);
        relativePath = relative == "." ? "" : Path.TrimEndingDirectorySeparator(relative);
        return true;
    }

    private static bool TryGetInfo(string volumeName, string mount, [NotNullWhen(true)] out VolumeInfo? info)
    {
        info = null;
        var match = GuidPattern().Match(volumeName);
        if (!match.Success)
            return false;
        var label = new char[MaxPath];
        // 空のカードリーダー等は失敗するので除外
        if (!GetVolumeInformationW(mount, label, label.Length, out var serial, out _, out _, null, 0))
            return false;
        info = new VolumeInfo(match.Groups[1].Value.ToLowerInvariant(), serial, ToString(label), mount);
        return true;
    }

    private static string? FirstMountPath(string volumeName)
    {
        var names = new char[MaxPath];
        if (!GetVolumePathNamesForVolumeNameW(volumeName, names, names.Length, out _))
            return null;
        var first = ToString(names);
        return first.Length == 0 ? null : first;
    }

    private static string ToString(char[] buffer)
    {
        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end < 0 ? buffer.Length : end);
    }

    [GeneratedRegex(@"\{([0-9A-Fa-f\-]{36})\}")]
    private static partial Regex GuidPattern();

    private static readonly IntPtr InvalidHandle = new(-1);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeW([Out] char[] volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextVolumeW(IntPtr handle, [Out] char[] volumeName, int bufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindVolumeClose(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, [Out] char[] pathNames, int bufferLength, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPath, [Out] char[] volumeName, int volumeNameSize,
        out uint serialNumber, out uint maxComponentLength, out uint fileSystemFlags, [Out] char[]? fileSystemName, int fileSystemNameSize);
}
