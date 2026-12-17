using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;

namespace MediaShelf.App.Views;

/// <summary>
/// アプリの画面の上に重ねて出すもの（プロパティ・ごみ箱）の土台。枠のない窓を持ち主の中身にぴったり重ね、後ろを暗くして、真ん中に札を出す。
/// 別の窓には見えないが、動画やサイトのページ（WPF の上に描かれるもの）の上にも出せる。閉じるまで後ろは触れない。
/// XAML には、いちばん外に Backdrop（押すと閉じる）、その中に札（押しても閉じない）を置く。
/// </summary>
public class OverlayWindow : Window
{
    public OverlayWindow()
    {
        SourceInitialized += (_, _) =>
        {
            Cover();
            if (Owner is { } owner)
            {
                owner.LocationChanged += OnOwnerMoved; // Win+矢印などで動いたとき
                owner.SizeChanged += OnOwnerMoved;
            }
        };
        Closed += (_, _) =>
        {
            if (Owner is { } owner)
            {
                owner.LocationChanged -= OnOwnerMoved;
                owner.SizeChanged -= OnOwnerMoved;
            }
        };
    }

    private void OnOwnerMoved(object? sender, EventArgs e) => Cover();

    /// <summary>持ち主の窓の中身に重ねる（画面の拡大率が窓ごとに違っても合うように、画面の点の数で合わせる）。</summary>
    private void Cover()
    {
        if (Owner is not { Content: FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } content } owner || PresentationSource.FromVisual(content) is null)
            return;
        var (from, to) = (content.PointToScreen(new Point()), content.PointToScreen(new Point(content.ActualWidth, content.ActualHeight)));
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, (int)from.X, (int)from.Y, (int)Math.Ceiling(to.X - from.X), (int)Math.Ceiling(to.Y - from.Y),
            SwpNoZOrder | SwpNoActivate);
        if (FindName("Backdrop") is Border backdrop)
            backdrop.CornerRadius = new CornerRadius(owner.WindowState == WindowState.Maximized ? 0 : 8); // Windows 11 の窓の角の丸さ
    }

    protected void OnBackdrop(object sender, MouseButtonEventArgs e) => Close();

    protected void OnCard(object sender, MouseButtonEventArgs e) => e.Handled = true; // 札の中を押しても閉じない

    protected void OnClose(object sender, RoutedEventArgs e) => Close();

    private const uint SwpNoZOrder = 0x4;
    private const uint SwpNoActivate = 0x10;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
