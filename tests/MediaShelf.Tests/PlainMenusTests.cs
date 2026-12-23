using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>Windows・ブラウザーのままの右クリックメニューを出さない（2026-12-23）。</summary>
[Collection(ViewCollection.Name)]
public sealed partial class PlainMenusTests
{
    private static string[] Headers(ItemsControl menu) => [.. menu.Items.OfType<MenuItem>().Select(i => (string)i.Header)];

    private static void RightClick(UIElement target) => target.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Right)
    {
        RoutedEvent = UIElement.PreviewMouseRightButtonDownEvent, Source = target,
    });

    /// <summary>文字を入れる欄はアプリの形のメニューにし、自分のメニューを持つ欄はそのまま。スクロールバーは何も出さない。</summary>
    [Fact]
    public void TextBoxesAndScrollBars_DoNotShowTheWindowsMenu() => UiThread.Run(async () =>
    {
        await Task.Yield();
        PlainMenus.Register();
        var box = new TextBox();
        RightClick(box);
        Assert.Equal(["切り取り", "コピー", "貼り付け", "すべて選択"], Headers(box.ContextMenu!));
        Assert.NotNull(box.ContextMenu!.Style);

        var pin = new PasswordBox();
        RightClick(pin);
        Assert.Equal(["貼り付け", "すべて選択"], Headers(pin.ContextMenu!)); // 暗証番号は写せない

        var own = new ContextMenu();
        var other = new TextBox { ContextMenu = own };
        RightClick(other);
        Assert.Same(own, other.ContextMenu);

        var bar = new ScrollBar();
        UiThread.Layout(bar, 12, 200);
        RightClick(bar);
        Assert.Null(bar.ContextMenu);
    });

    /// <summary>見た目を付け忘れたメニュー（スマホ用サーバーのトレイなど）も、開く前にアプリの形になる。</summary>
    [Fact]
    public void UnstyledMenus_AreDressed() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var menu = new ContextMenu();
        PlainMenus.Dress(menu);
        Assert.NotNull(menu.Style);
        Assert.NotNull(menu.TryFindResource("PopupBrush")); // 色も届いている
    });

    /// <summary>画面の部品に書いたメニューは、どれもアプリの見た目を指す。</summary>
    [Fact]
    public void EveryMenuInTheViews_UsesTheAppStyle()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App");
        var plain = Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => MenuTag().Matches(File.ReadAllText(f)).Where(m => !m.Value.Contains("Style=", StringComparison.Ordinal)).Select(m => Path.GetFileName(f) + ": " + m.Value));
        Assert.Empty(plain);
    }

    /// <summary>ブラウザーの項目は、アプリの形に写す。画面の項目を上に足し、キーの印は外す。</summary>
    [Fact]
    public void WebPageMenu_ShowsThePageItemsInTheAppStyle() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var chosen = "";
        WebMenuItem[] page =
        [
            new("戻る(&B)", () => chosen = "back") { Keys = "Alt+左矢印" }, new("") { IsSeparator = true }, new("進む(&F)") { IsEnabled = false },
            new("スペル(&S)") { Children = [new("日本語") { IsChecked = true }] },
        ];
        var items = WebPageMenu.Join([new("この絵を保存")], page);
        var menu = WebPageMenu.Build(items, new Border());
        Assert.NotNull(menu.Style);
        Assert.Equal(["この絵を保存", "戻る", "進む", "スペル"], Headers(menu));
        Assert.IsType<Separator>(menu.Items[1]);
        var rows = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(("Alt+左矢印", true, false), (rows[1].InputGestureText, rows[1].IsEnabled, rows[2].IsEnabled));
        Assert.True(rows[3].Items.OfType<MenuItem>().Single().IsChecked);
        rows[1].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal("back", chosen);

        Assert.Equal(page, WebPageMenu.Join([], page)); // 足すものがなければ、区切りも入れない
        Assert.Equal("A & B", WebPageMenu.Plain("&A && B"));
    });

    private const int WmApp = 0x8001;

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>窓に付いた、Windows の知らせの受け口（足した順）。</summary>
    private static Delegate[] HooksOf(System.Windows.Interop.HwndSource source) =>
        typeof(System.Windows.Interop.HwndSource).GetField("_hooks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(source)
            is Tuple<System.Windows.Interop.HwndSourceHook, Delegate[]> hooks ? hooks.Item2 : [];

    /// <summary>窓の上の帯: WindowChrome が Windows のメニューを出す前に、アプリのメニューを出す（あとから足したものほど先に呼ばれる）。窓は出さない。</summary>
    [Fact]
    public void TitleBar_ShowsTheAppMenu_BeforeTheWindowsOne() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var window = new MediaShelf.App.MainWindow();
        try
        {
            var source = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle())!;
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            // 受け口が呼ばれる順番を、害のない知らせで確かめてから比べる
            var called = new List<string>();
            IntPtr First(IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) { if (m == WmApp) called.Add("first"); return IntPtr.Zero; }
            IntPtr Second(IntPtr h, int m, IntPtr w, IntPtr l, ref bool handled) { if (m == WmApp) called.Add("second"); return IntPtr.Zero; }
            source.AddHook(First);
            source.AddHook(Second);
            SendMessage(source.Handle, WmApp, IntPtr.Zero, IntPtr.Zero);
            var hooks = HooksOf(source).ToList();
            if ((called[0] == "first") != (hooks.IndexOf(new System.Windows.Interop.HwndSourceHook(First)) < hooks.IndexOf(new System.Windows.Interop.HwndSourceHook(Second))))
                hooks.Reverse();
            var owners = hooks.Select(h => h.Target).ToList();
            Assert.InRange(owners.IndexOf(window), 0, owners.FindIndex(o => o?.GetType().Name == "WindowChromeWorker") - 1);
            Assert.Equal(["最大化", "最小化", "閉じる"], Headers(window.TitleMenu()));
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>確認などの小さい窓の上の帯では、右クリックしても Windows のメニューを出さない。</summary>
    [Fact]
    public void SmallWindows_SwallowTheTitleRightClick() => UiThread.Run(async () =>
    {
        PlainMenus.Register();
        var window = new Window { Left = -10000, Top = -10000, Width = 300, Height = 200, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            window.Show();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            window.Width = 340; // 大きさを変えても、受け口は 1 つ
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            var source = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).Handle)!;
            var quiet = Assert.Single(HooksOf(source), h => h.Method.DeclaringType == typeof(PlainMenus));
            object[] args = [IntPtr.Zero, 0x00A5, new IntPtr(2), IntPtr.Zero, false];
            quiet.DynamicInvoke(args);
            Assert.Equal(true, args[4]);
            args = [IntPtr.Zero, 0x00A5, new IntPtr(1), IntPtr.Zero, false]; // 帯の外はそのまま
            quiet.DynamicInvoke(args);
            Assert.Equal(false, args[4]);
        }
        finally
        {
            window.Close();
        }
    });

    [GeneratedRegex(@"<ContextMenu\b(?!\.)[^>]*>")]
    private static partial Regex MenuTag();
}
