using System.Runtime.InteropServices;
using System.Text;
using MediaShelf.Core.Platform;
using Microsoft.Win32.SafeHandles;

namespace MediaShelf.Platform;

/// <summary>
/// NTFS のファイル ID を、フォルダーごとに GetFileInformationByHandleEx（FileIdBothDirectoryInfo）でまとめて読む
/// （2026-11-20 完全バックアップの改善の段階④。読み取りのみ。フォルダーは共有を許して開くので、ほかのアプリの名前の変更・削除を妨げない）。
/// </summary>
public sealed class WindowsFileIdReader : IFileIdReader
{
    private const int FileIdBothDirectoryInfo = 10;
    private const int FileIdBothDirectoryRestartInfo = 11;
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int ErrorNoMoreFiles = 18;
    private const int BufferSize = 64 * 1024;

    // FILE_ID_BOTH_DIR_INFO の中の位置（バイト）
    private const int NextEntryOffset = 0;
    private const int AttributesOffset = 56;
    private const int NameLengthOffset = 60;
    private const int FileIdOffset = 96;
    private const int NameOffset = 104;

    public uint? VolumeSerial(string folder)
    {
        using var handle = OpenFolder(folder);
        if (handle.IsInvalid)
            return null;
        var fileSystem = new char[64];
        if (!GetVolumeInformationByHandleW(handle, null, 0, out var serial, out _, out _, fileSystem, fileSystem.Length))
            return null;
        var end = Array.IndexOf(fileSystem, '\0');
        var name = new string(fileSystem, 0, end < 0 ? fileSystem.Length : end);
        // FAT・exFAT はフォルダーを移すと ID が変わる。ReFS は 128 ビットの ID なので、ここでは使わない
        return string.Equals(name, "NTFS", StringComparison.OrdinalIgnoreCase) ? serial : null;
    }

    public IReadOnlyDictionary<string, long>? ReadFolder(string folder)
    {
        using var handle = OpenFolder(folder);
        if (handle.IsInvalid)
            return null;
        var buffer = new byte[BufferSize];
        var ids = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var informationClass = FileIdBothDirectoryRestartInfo;
        while (true)
        {
            if (!GetFileInformationByHandleEx(handle, informationClass, buffer, (uint)buffer.Length))
                return Marshal.GetLastWin32Error() == ErrorNoMoreFiles ? ids : null;
            informationClass = FileIdBothDirectoryInfo;
            for (var offset = 0; ;)
            {
                var next = BitConverter.ToInt32(buffer, offset + NextEntryOffset);
                var attributes = (FileAttributes)BitConverter.ToUInt32(buffer, offset + AttributesOffset);
                var nameLength = BitConverter.ToInt32(buffer, offset + NameLengthOffset);
                if (!attributes.HasFlag(FileAttributes.Directory) && nameLength > 0 && offset + NameOffset + nameLength <= buffer.Length)
                    ids[Encoding.Unicode.GetString(buffer, offset + NameOffset, nameLength)] = BitConverter.ToInt64(buffer, offset + FileIdOffset);
                if (next <= 0)
                    break;
                offset += next;
            }
        }
    }

    private static SafeFileHandle OpenFolder(string folder) =>
        CreateFileW(Native(folder), FileListDirectory | FileReadAttributes, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics, IntPtr.Zero);

    /// <summary>長いパスは \\?\ を付けて渡す（Win32 の API を直接呼ぶので、.NET のように自動では付かない）。</summary>
    private static string Native(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 240 || full.StartsWith(@"\\?\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, [Out] byte[] buffer, uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, [Out] char[]? volumeName, int volumeNameSize,
        out uint serialNumber, out uint maxComponentLength, out uint fileSystemFlags, [Out] char[] fileSystemName, int fileSystemNameSize);
}
