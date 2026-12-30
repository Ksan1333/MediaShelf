using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace MediaShelf.App.Views;

/// <summary>
/// mpv が映像を描く子ウィンドウ（ADR 0001: HwndHost で埋め込む）。黒い四角を作り、その HWND を mpv の wid に渡す。
/// WPF の要素はこの上に重ねられない（airspace）ので、操作バーは映像の外に置く。
/// 一覧の画面に置いたまま使い回す（プレイヤーを閉じても壊さない）。
/// </summary>
public sealed class VideoHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const int SsBlackRect = 0x00000004;

    /// <summary>ウィンドウができた（引数は HWND）。</summary>
    public event Action<nint>? HandleCreated;

    /// <summary>ウィンドウを壊す（引数は HWND）。ここへ描いている再生部品は、先に手放す。</summary>
    public event Action<nint>? HandleDestroying;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var handle = CreateWindowExW(0, "STATIC", "", WsChild | WsVisible | WsClipChildren | WsClipSiblings | SsBlackRect,
            0, 0, 1, 1, hwndParent.Handle, 0, 0, 0);
        if (handle == 0)
            throw new InvalidOperationException("映像のウィンドウを作れませんでした");
        HandleCreated?.Invoke(handle);
        return new HandleRef(this, handle);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        HandleDestroying?.Invoke(hwnd.Handle);
        DestroyWindow(hwnd.Handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);
}
