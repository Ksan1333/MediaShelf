using System.Runtime.InteropServices;
using System.Text;
using MediaShelf.Recovery;
using Microsoft.Win32.SafeHandles;

namespace MediaShelf.Platform;

/// <summary>
/// 物理ディスクの一覧と、パスがどの物理ディスクにあるか（データの救出。ADR 0023）。
/// 中身を読む権限を頼まずに開く（アクセス 0）ので、管理者でなくてもよい。書くことはない。
/// </summary>
public static class PhysicalDisks
{
    private const int MaxDisks = 64;
    private const uint IoctlVolumeDiskExtents = 0x0056_0000, IoctlDriveGeometryEx = 0x0007_00A0, IoctlStorageQueryProperty = 0x002D_1400;

    /// <summary>つながっている物理ディスク。眠っているディスクは起きるまで待つので、裏で呼ぶ。</summary>
    public static IReadOnlyList<PhysicalDisk> List()
    {
        var mounts = DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable)
            .SelectMany(d => NumbersOf(d.Name).Select(n => (Number: n, d.Name))).ToLookup(x => x.Number, x => x.Name);
        var system = SystemDisks();
        var disks = new List<PhysicalDisk>();
        for (var number = 0; number < MaxDisks; number++)
        {
            using var handle = Open($@"\\.\PhysicalDrive{number}");
            if (handle.IsInvalid)
                continue;
            // DISK_GEOMETRY_EX: シリンダー数 8・種類 4・トラック 4・セクター 4・1 セクターのバイト数 4・全体の大きさ 8
            if (Query(handle, IoctlDriveGeometryEx, [], 256) is not { Length: >= 32 } geometry)
                continue;
            var (model, bus) = Describe(handle);
            disks.Add(new(number, model, bus, BitConverter.ToInt64(geometry, 24), BitConverter.ToInt32(geometry, 20), IsSolidState(handle),
                system.Contains(number), [.. mounts[number]]));
        }
        return disks;
    }

    /// <summary>そのパスのボリュームが乗っている物理ディスクの番号。分からなければ（ネットワークなど）空。</summary>
    public static IReadOnlyList<int> NumbersOf(string path)
    {
        var mount = new char[1024];
        var volume = new char[64];
        if (!GetVolumePathNameW(path, mount, mount.Length) || !GetVolumeNameForVolumeMountPointW(Text(mount), volume, volume.Length))
            return [];
        using var handle = Open(Text(volume).TrimEnd('\\'));
        // VOLUME_DISK_EXTENTS: 数 4・空き 4 のあとに、番号 4・空き 4・先頭 8・長さ 8 が並ぶ
        if (handle.IsInvalid || Query(handle, IoctlVolumeDiskExtents, [], 8 + (24 * MaxDisks)) is not { Length: >= 32 } extents)
            return [];
        var count = BitConverter.ToInt32(extents, 0);
        return count <= 0 || 8 + (count * 24) > extents.Length ? [] : [.. Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(extents, 8 + (i * 24))).Distinct()];
    }

    /// <summary>Windows が入っている物理ディスク。</summary>
    public static IReadOnlyList<int> SystemDisks() => NumbersOf(Environment.SystemDirectory);

    private static (string Model, string Bus) Describe(SafeFileHandle handle)
    {
        // STORAGE_DEVICE_DESCRIPTOR: 12 にメーカー、16 に型番の文字の場所、28 につなぎ方
        if (QueryProperty(handle, 0, 1024) is not { Length: >= 36 } d)
            return ("", "");
        var model = string.Join(' ', new[] { Ascii(d, BitConverter.ToInt32(d, 12)), Ascii(d, BitConverter.ToInt32(d, 16)) }.Where(s => s.Length > 0));
        return (model, BitConverter.ToInt32(d, 28) switch
        {
            1 => "SCSI", 3 => "ATA", 7 => "USB", 8 => "RAID", 10 => "SAS", 11 => "SATA", 12 => "SD", 14 or 15 => "仮想", 16 => "記憶域", 17 => "NVMe", _ => "",
        });
    }

    /// <summary>番号のディスクが SSD か（答えないディスク・開けないときは null）。</summary>
    public static bool? IsSolidState(int number)
    {
        using var handle = Open($@"\\.\PhysicalDrive{number}");
        return handle.IsInvalid ? null : IsSolidState(handle);
    }

    /// <summary>頭を動かす時間がかからない＝SSD（StorageDeviceSeekPenaltyProperty）。答えないディスクは null。</summary>
    private static bool? IsSolidState(SafeFileHandle handle) => QueryProperty(handle, 7, 12) is { Length: >= 9 } d ? d[8] == 0 : null;

    private static byte[]? QueryProperty(SafeFileHandle handle, int property, int size)
    {
        var query = new byte[12]; // STORAGE_PROPERTY_QUERY: 何を・どう（0 = ふつうに）
        BitConverter.TryWriteBytes(query, property);
        return Query(handle, IoctlStorageQueryProperty, query, size);
    }

    private static string Ascii(byte[] bytes, int offset)
    {
        if (offset <= 0 || offset >= bytes.Length)
            return "";
        var end = Array.IndexOf(bytes, (byte)0, offset);
        return Encoding.ASCII.GetString(bytes, offset, (end < 0 ? bytes.Length : end) - offset).Trim();
    }

    private static string Text(char[] buffer) => new string(buffer).Split('\0', 2)[0];

    private static SafeFileHandle Open(string device) => CreateFileW(device, 0, 3 /* 読み書きとも共有 */, 0, 3 /* OPEN_EXISTING */, 0, 0);

    private static byte[]? Query(SafeFileHandle handle, uint code, byte[] input, int size)
    {
        var output = new byte[size];
        return DeviceIoControl(handle, code, input, input.Length, output, output.Length, out var got, 0) ? output[..got] : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, [Out] byte[] output, int outputSize, out int returned, nint overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string fileName, [Out] char[] volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] volumeName, int bufferLength);
}
