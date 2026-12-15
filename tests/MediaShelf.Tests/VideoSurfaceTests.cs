using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>動画のプレイヤーの映像のウィンドウ（2026-12-15 ユーザー指摘「最初に開いた動画が正常に再生できない」）。窓は見せない。</summary>
[Collection(ViewCollection.Name)]
public sealed class VideoSurfaceTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetWindowLongW(nint hwnd, int index);

    private const int Invisible = unchecked((int)0x80000000); // WS_POPUP（WS_VISIBLE なし）

    /// <summary>
    /// 動画を開く前（プレイヤーはまだ隠れている）に、mpv に渡す映像のウィンドウができている。
    /// 隠れている UserControl は中身が作られないので、前は 1 本目の動画だけウィンドウが 0 のまま再生を始め、映像が出なかった。
    /// </summary>
    [Fact]
    public void VideoWindow_ExistsBeforeTheFirstVideoIsOpened() => StaRunner.Run(() =>
    {
        nint handle = 0;
        var player = new PlayerView { Visibility = Visibility.Collapsed };
        player.VideoSurface.HandleCreated += h => handle = h;
        var root = new System.Windows.Controls.Grid { Width = 640, Height = 480 };
        root.Children.Add(player);
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 640, Height = 480, WindowStyle = Invisible }) { RootVisual = root };
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

        Assert.NotEqual(0, handle);
        Assert.Equal(handle, player.VideoSurface.Handle);
        Assert.Equal(0, GetWindowLongW(handle, -16) & 0x10000000); // プレイヤーを出すまでは見えない

        // 出したあとも同じウィンドウを使う（作り直すと、再生中の mpv の描く先がなくなる）
        player.Visibility = Visibility.Visible;
        root.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        Assert.Equal(handle, player.VideoSurface.Handle);
        return 0;
    });
}
