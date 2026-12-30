using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MediaShelf.Playback;

/// <summary>
/// 映像を、ウィンドウではなくメモリに描かせるときの描く先（編集の画面）。ウィンドウに描くと、その上に切り抜きの枠などを重ねられない。
/// 1 点は 4 バイト（青・緑・赤・使わない 1 バイト）。絵は、動画の向きの印では回さない。渡した縦横いっぱいに描く。
/// </summary>
public sealed class VideoScreen
{
    private const int Alignment = 64;

    private readonly byte[] _memory; // 使っている間は、これを持っている限り消えない

    public VideoScreen(int width, int height)
    {
        (Width, Height) = (width, height);
        Stride = ((width * 4) + Alignment - 1) / Alignment * Alignment;
        _memory = GC.AllocateArray<byte>((Stride * height) + Alignment, pinned: true);
        var start = Marshal.UnsafeAddrOfPinnedArrayElement(_memory, 0);
        Pixels = (start + Alignment - 1) / Alignment * Alignment;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>1 行のバイト数。</summary>
    public int Stride { get; }

    public nint Pixels { get; }

    /// <summary>描く間・読む間は、これを持つ。</summary>
    public Lock Gate { get; } = new();

    /// <summary>新しいコマを描いた（再生のスレッドから届く）。</summary>
    public event Action? Drawn;

    internal void RaiseDrawn() => Drawn?.Invoke();
}

/// <summary>mpv の render API（include/mpv/render.h の「sw」）で、コマができるたびに <see cref="VideoScreen"/> へ描く。</summary>
internal sealed unsafe class ScreenPainter : IDisposable
{
    private readonly nint _context;
    private readonly VideoScreen _screen;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private GCHandle _self;
    private volatile bool _stopping;

    /// <param name="player">mpv_initialize を済ませ、まだ何も開いていないもの。</param>
    public ScreenPainter(nint player, VideoScreen screen)
    {
        _screen = screen;
        var api = Marshal.StringToCoTaskMemUTF8("sw");
        try
        {
            var parameters = stackalloc LibMpv.RenderParam[2];
            parameters[0] = new() { Type = LibMpv.RenderParamType.ApiType, Data = api };
            nint context;
            var error = LibMpv.mpv_render_context_create(&context, player, parameters);
            if (error < 0)
                throw new PlaybackException($"映像を描く準備ができません: {LibMpv.ErrorText(error)}");
            _context = context;
        }
        finally
        {
            Marshal.FreeCoTaskMem(api);
        }
        _self = GCHandle.Alloc(this);
        LibMpv.mpv_render_context_set_update_callback(_context, &OnUpdate, GCHandle.ToIntPtr(_self));
        _thread = new Thread(Run) { IsBackground = true, Name = "mpv picture" };
        _thread.Start();
    }

    /// <summary>描くものがあるかもしれない（mpv のスレッドから届く。ここでは mpv を呼べない）。</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnUpdate(nint self) => ((ScreenPainter)GCHandle.FromIntPtr(self).Target!)._wake.Set();

    private void Run()
    {
        var format = Marshal.StringToCoTaskMemUTF8("bgr0");
        try
        {
            var size = stackalloc int[2] { _screen.Width, _screen.Height };
            var stride = (nuint)_screen.Stride;
            var wait = 0; // 出す時刻まで、中で待たせない
            var parameters = stackalloc LibMpv.RenderParam[6];
            parameters[0] = new() { Type = LibMpv.RenderParamType.SoftwareSize, Data = (nint)size };
            parameters[1] = new() { Type = LibMpv.RenderParamType.SoftwareFormat, Data = format };
            parameters[2] = new() { Type = LibMpv.RenderParamType.SoftwareStride, Data = (nint)(&stride) };
            parameters[3] = new() { Type = LibMpv.RenderParamType.SoftwarePointer, Data = _screen.Pixels };
            parameters[4] = new() { Type = LibMpv.RenderParamType.BlockForTargetTime, Data = (nint)(&wait) };
            while (true)
            {
                _wake.WaitOne();
                if (_stopping)
                    return;
                if ((LibMpv.mpv_render_context_update(_context) & LibMpv.RenderUpdateFrame) == 0)
                    continue;
                bool drawn;
                lock (_screen.Gate)
                    drawn = LibMpv.mpv_render_context_render(_context, parameters) >= 0;
                if (drawn)
                    _screen.RaiseDrawn();
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(format);
        }
    }

    /// <summary>mpv を破棄する前に呼ぶ。</summary>
    public void Dispose()
    {
        _stopping = true;
        _wake.Set();
        _thread.Join();
        LibMpv.mpv_render_context_free(_context); // 返ったあとは、OnUpdate が呼ばれない
        _self.Free();
        _wake.Dispose();
    }
}
