using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MediaShelf.Recovery.Helper;

/// <summary>
/// 物理ディスク（<c>\\.\PhysicalDriveN</c>）かボリューム（<c>\\.\X:</c>）。読み取り専用（GENERIC_READ だけ）で開き、書く API はこの exe のどこにも宣言しない。
/// </summary>
internal sealed class DeviceBlockSource : SectorAlignedSource
{
    private const uint GenericRead = 0x8000_0000, ShareReadWrite = 3, OpenExisting = 3;
    private const uint IoctlDriveGeometryEx = 0x0007_00A0, IoctlGetLengthInfo = 0x0007_405C;

    private readonly SafeFileHandle handle;

    private DeviceBlockSource(SafeFileHandle handle, long length, int sectorSize)
    {
        this.handle = handle;
        Length = length;
        SectorSize = sectorSize;
    }

    public override long Length { get; }

    public override int SectorSize { get; }

    /// <summary>開いているハンドル（書けないことをテストで確かめる）。</summary>
    internal SafeFileHandle Handle => handle;

    public static DeviceBlockSource Open(string device)
    {
        var handle = OpenReadOnly(device);
        try
        {
            var geometry = Query(handle, IoctlDriveGeometryEx, 256, 32, "ディスクの大きさを調べられませんでした");
            var length = BitConverter.ToInt64(Query(handle, IoctlGetLengthInfo, 8, 8, "ディスクの大きさを調べられませんでした"));
            return new(handle, length, BitConverter.ToInt32(geometry, 20));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>大きさが分かっているものを開く（テストで、ふつうのファイルを同じ開き方・読み方で読む）。</summary>
    internal static DeviceBlockSource Open(string path, long length, int sectorSize) => new(OpenReadOnly(path), length, sectorSize);

    private static SafeFileHandle OpenReadOnly(string path)
    {
        var handle = CreateFileW(path, GenericRead, ShareReadWrite, 0, OpenExisting, 0, 0);
        if (!handle.IsInvalid)
            return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException(error switch
        {
            2 or 3 => "ディスクが見つかりません。つなぎ直してください",
            5 => "ディスクを読む許可がありません（管理者で動かしてください）",
            _ => $"ディスクを開けませんでした: {new Win32Exception(error).Message}",
        });
    }

    protected override int ReadAligned(long offset, byte[] buffer, int count)
    {
        // 位置を OVERLAPPED で渡すので、同じハンドルをいくつものスレッドから使える
        var at = new NativeOverlapped { OffsetLow = (int)offset, OffsetHigh = (int)(offset >> 32) };
        if (ReadFile(handle, buffer, count, out var read, ref at))
            return read;
        var error = Marshal.GetLastPInvokeError();
        return error switch
        {
            38 => 0, // ERROR_HANDLE_EOF
            // ERROR_CRC・ERROR_SECTOR_NOT_FOUND・ERROR_READ_FAULT・ERROR_DEVICE_HARDWARE_ERROR・ERROR_IO_DEVICE
            23 or 27 or 30 or 483 or 1117 => throw new BadSectorException(offset, $"ディスクに読めない場所があります（{offset:N0} バイト目から）"),
            _ => throw new IOException($"ディスクを読めませんでした: {new Win32Exception(error).Message}"),
        };
    }

    private static byte[] Query(SafeFileHandle handle, uint code, int size, int needed, string failed)
    {
        var output = new byte[size];
        return DeviceIoControl(handle, code, 0, 0, output, size, out var got, 0) && got >= needed ? output
            : throw new IOException($"{failed}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
    }

    protected override void Dispose(bool disposing) => handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, int count, out int read, ref NativeOverlapped overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, nint input, int inputSize, [Out] byte[] output, int outputSize, out int returned, nint overlapped);
}
