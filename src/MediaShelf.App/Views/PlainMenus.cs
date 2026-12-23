using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;

namespace MediaShelf.App.Views;

/// <summary>
/// Windows のままの右クリックメニューを出さない（2026-12-23 ユーザー希望「右クリックするとたまにデフォルトの右クリックメニューが出るので、そうならないように」）。
/// WPF は、文字を入れる欄に白い 切り取り・コピー・貼り付け を、スクロールバーに「ここにスクロール」などを自分で出す。どちらもアプリの形に替えるか、出さない。
/// 見た目を付け忘れたメニューも、開くときにアプリの形にする。ブラウザーの中は WebPageMenu、窓の上の帯は MainWindow.TitleMenu。
/// </summary>
public static class PlainMenus
{
    private static bool _registered;

    /// <summary>すべての窓に効かせる（アプリの起動で 1 回）。</summary>
    public static void Register()
    {
        if (_registered)
            return;
        _registered = true;
        foreach (var type in (Type[])[typeof(TextBoxBase), typeof(PasswordBox)])
        {
            // 右クリックと、キーボード（メニューのキー・Shift+F10）の両方の前に付けておく
            EventManager.RegisterClassHandler(type, UIElement.PreviewMouseRightButtonDownEvent, new MouseButtonEventHandler((s, _) => GiveTextMenu(s)), true);
            EventManager.RegisterClassHandler(type, Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((s, _) => GiveTextMenu(s)), true);
        }
        EventManager.RegisterClassHandler(typeof(ScrollBar), UIElement.PreviewMouseRightButtonDownEvent,
            new MouseButtonEventHandler((s, _) => ((ScrollBar)s).ContextMenu = null), true);
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((s, _) => QuietTitle((Window)s)));
        EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent, new RoutedEventHandler((s, _) => Dress((ContextMenu)s)));
    }

    private const int WmNcRButtonUp = 0x00A5;
    private const int HtCaption = 2;

    /// <summary>窓の上の帯の右クリックか（ここから先で、Windows が自分のメニューを出す）。</summary>
    internal static bool IsTitleRightClick(int message, IntPtr wParam) => message == WmNcRButtonUp && wParam.ToInt64() == HtCaption;

    private static readonly DependencyProperty IsQuietProperty = DependencyProperty.RegisterAttached("IsQuiet", typeof(bool), typeof(PlainMenus));

    /// <summary>確認などの小さい窓: 上の帯の右クリックでは何も出さない（本体の窓は自分のメニューを出す）。</summary>
    internal static void QuietTitle(Window window)
    {
        if (window is MainWindow || (bool)window.GetValue(IsQuietProperty) || HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is not { } source)
            return;
        window.SetValue(IsQuietProperty, true);
        source.AddHook(SwallowTitleClick);
    }

    private static IntPtr SwallowTitleClick(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        handled |= IsTitleRightClick(message, wParam);
        return IntPtr.Zero;
    }

    private static void GiveTextMenu(object sender)
    {
        if (sender is Control { ContextMenu: null } box)
            box.ContextMenu = TextMenu(box);
    }

    /// <summary>文字を入れる欄のメニュー（使えない項目は淡色）。</summary>
    internal static ContextMenu TextMenu(Control box)
    {
        var menu = new ContextMenu { Style = AppStyle(box) };
        void Add(string header, RoutedUICommand command) => menu.Items.Add(new MenuItem { Header = header, Command = command, CommandTarget = box });
        if (box is not PasswordBox)
        {
            Add("切り取り", ApplicationCommands.Cut);
            Add("コピー", ApplicationCommands.Copy);
        }
        Add("貼り付け", ApplicationCommands.Paste);
        menu.Items.Add(new Separator());
        Add("すべて選択", ApplicationCommands.SelectAll);
        return menu;
    }

    /// <summary>見た目のないメニューを、アプリの形にする。</summary>
    internal static void Dress(ContextMenu menu)
    {
        if (menu.Style is not null)
            return;
        var at = menu.PlacementTarget as FrameworkElement ?? menu;
        if (at.TryFindResource("DarkContextMenu") is null)
            menu.Resources.MergedDictionaries.Add(Theme); // 色も一緒に渡す（スマホ用サーバーのトレイには、アプリの資源がない）
        menu.Style = AppStyle(at);
    }

    private static ResourceDictionary? _theme;

    private static ResourceDictionary Theme => _theme ??= new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) };

    /// <summary>アプリのメニューの見た目。テーマを取り込んでいない小さい窓では、テーマのファイルから取る。</summary>
    internal static Style AppStyle(FrameworkElement at) => at.TryFindResource("DarkContextMenu") as Style
        ?? (Style)Theme["DarkContextMenu"];
}
