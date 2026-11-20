using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>
/// IShellItemImageFactory でエクスプローラーと同じサムネイル・アイコンを取得する。
/// シェルの COM は STA が必要なので、専用の STA スレッド 1 本で順に処理する。ファイルは実行しない
/// （EXE はリソースからアイコンを読むだけ）。
/// </summary>
public sealed class WindowsShellThumbnailProvider : IShellThumbnailProvider, IDisposable
{
    private readonly BlockingCollection<Request> _queue = new();
    private readonly Thread _thread;

    public WindowsShellThumbnailProvider()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MediaShelf.ShellThumbnails" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly)
    {
        var request = new Request(fullPath, size, iconOnly, new TaskCompletionSource<RawImage?>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            _queue.Add(request);
        }
        catch (InvalidOperationException)
        {
            return null; // 破棄済み
        }
        return request.Result.Task.GetAwaiter().GetResult();
    }

    public void Dispose() => _queue.CompleteAdding();

    private void Run()
    {
        foreach (var request in _queue.GetConsumingEnumerable())
        {
            try
            {
                request.Result.SetResult(Extract(request.Path, request.Size, request.IconOnly));
            }
            // 2026-11-20: フォルダーごと消えた・移したファイル（DirectoryNotFoundException）でこのスレッドが落ち、アプリごと終わっていた。
            // ファイルの読み取りの失敗（IOException の仲間）はすべて「サムネイルなし」にする
            catch (Exception ex) when (ex is COMException or ArgumentException or IOException or UnauthorizedAccessException or InvalidCastException)
            {
                request.Result.SetResult(null);
            }
        }
    }

    private static RawImage? Extract(string path, int size, bool iconOnly)
    {
        SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
        try
        {
            var flags = iconOnly ? SIIGBF.IconOnly : SIIGBF.ThumbnailOnly | SIIGBF.BiggerSizeOk;
            if (factory.GetImage(new NativeSize(size, size), flags, out var bitmap) < 0 || bitmap == IntPtr.Zero)
                return null;
            try
            {
                return ToRaw(bitmap, opaque: !iconOnly);
            }
            finally
            {
                DeleteObject(bitmap);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    private static RawImage? ToRaw(IntPtr bitmap, bool opaque)
    {
        var info = new BITMAP();
        if (GetObject(bitmap, Marshal.SizeOf<BITMAP>(), ref info) == 0 || info.bmWidth <= 0 || info.bmHeight <= 0)
            return null;

        var header = new BITMAPINFO
        {
            Header = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = info.bmWidth,
                biHeight = -info.bmHeight, // 上から下へ
                biPlanes = 1,
                biBitCount = 32,
            },
            Colors = new uint[256],
        };
        var pixels = new byte[info.bmWidth * info.bmHeight * 4];
        // 画面の DC は使わず、メモリ DC で形式変換だけ行う
        var dc = CreateCompatibleDC(IntPtr.Zero);
        try
        {
            if (GetDIBits(dc, bitmap, 0, (uint)info.bmHeight, pixels, ref header, 0) == 0)
                return null;
        }
        finally
        {
            DeleteDC(dc);
        }

        // サムネイルはアルファが 0 のまま返ることがあるので不透明にする
        if (opaque || AllAlphaZero(pixels))
            for (var i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        return new RawImage(info.bmWidth, info.bmHeight, pixels);
    }

    private static bool AllAlphaZero(byte[] pixels)
    {
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0)
                return false;
        return true;
    }

    private sealed record Request(string Path, int Size, bool IconOnly, TaskCompletionSource<RawImage?> Result);

    [Flags]
    private enum SIIGBF
    {
        BiggerSizeOk = 0x1,
        IconOnly = 0x4,
        ThumbnailOnly = 0x8,
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeSize(int cx, int cy)
    {
        public readonly int Cx = cx;
        public readonly int Cy = cy;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, SIIGBF flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER Header;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public uint[] Colors;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItemImageFactory factory);

    [DllImport("gdi32.dll")]
    private static extern int GetObject(IntPtr handle, int size, ref BITMAP bitmap);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BITMAPINFO info, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr dc);
}
