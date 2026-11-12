using System.Runtime.InteropServices;
using System.Windows;

namespace MediaShelf.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) => FitToMaximized();
        SourceInitialized += (_, _) => FitToMaximized();
    }

    /// <summary>
    /// タイトルバーをなくした窓（WindowChrome）は、最大化すると枠の太さぶん画面の外にはみ出す（タブの帯の上と窓のボタンが切れる）。
    /// 最大化しているあいだは、その太さぶん中身を内側に寄せる。全画面（枠なし）のときははみ出さないので寄せない。
    /// </summary>
    private void FitToMaximized()
    {
        if (WindowState != WindowState.Maximized || WindowStyle == WindowStyle.None)
        {
            Shell.Margin = default;
            return;
        }
        var scale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        var x = (GetSystemMetrics(SmCxSizeFrame) + GetSystemMetrics(SmCxPaddedBorder)) / scale;
        var y = (GetSystemMetrics(SmCySizeFrame) + GetSystemMetrics(SmCxPaddedBorder)) / scale;
        Shell.Margin = new Thickness(x, y, x, y);
    }

    private const int SmCxSizeFrame = 32;
    private const int SmCySizeFrame = 33;
    private const int SmCxPaddedBorder = 92;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
