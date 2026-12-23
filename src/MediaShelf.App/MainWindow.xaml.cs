using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;

namespace MediaShelf.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        StateChanged += (_, _) => FitToMaximized();
        SourceInitialized += (_, _) =>
        {
            FitToMaximized();
            // あとから足した受け口ほど先に呼ばれる。WindowChrome が付いてから足さないと、Windows の白いメニューが先に出る
            Dispatcher.BeginInvoke(() => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnMessage));
        };
    }

    /// <summary>窓の上の帯（タブのないところ）の右クリックに、Windows の白いメニューではなく、アプリの形のメニューを出す（2026-12-23）。</summary>
    private IntPtr OnMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (!Views.PlainMenus.IsTitleRightClick(message, wParam))
            return IntPtr.Zero;
        handled = true;
        TitleMenu().IsOpen = true;
        return IntPtr.Zero;
    }

    internal ContextMenu TitleMenu()
    {
        var menu = new ContextMenu { PlacementTarget = Shell, Placement = PlacementMode.MousePoint, Style = Views.PlainMenus.AppStyle(Shell) };
        if (DataContext is ViewModels.ShellViewModel shell)
        {
            Views.GalleryMenus.Add(menu, "新しいタブ", () => shell.NewTabCommand.Execute(null));
            menu.Items.Add(new Separator());
        }
        if (WindowState == WindowState.Maximized)
            Views.GalleryMenus.Add(menu, "元の大きさに戻す", () => SystemCommands.RestoreWindow(this));
        else
            Views.GalleryMenus.Add(menu, "最大化", () => SystemCommands.MaximizeWindow(this));
        Views.GalleryMenus.Add(menu, "最小化", () => SystemCommands.MinimizeWindow(this));
        menu.Items.Add(new Separator());
        Views.GalleryMenus.Add(menu, "閉じる", Close);
        return menu;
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
