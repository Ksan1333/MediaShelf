using System.Text.RegularExpressions;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using MediaShelf.App.Views;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>ページの右クリックの項目 1 つ（<see cref="WebPageMenu"/>）。</summary>
internal sealed record WebMenuItem(string Label, Action? Act = null)
{
    public string Keys { get; init; } = "";
    public bool IsEnabled { get; init; } = true;
    public bool IsChecked { get; init; }
    public bool IsSeparator { get; init; }
    public IReadOnlyList<WebMenuItem> Children { get; init; } = [];
}

/// <summary>
/// アプリの中のブラウザーの右クリック（2026-12-23）。ブラウザーのままの白いメニューの代わりに、同じ項目をアプリの形で出す。
/// その画面でできること（own）は、いちばん上に足す。
/// </summary>
internal static partial class WebPageMenu
{
    /// <summary>この中では使い道のない項目（共有・画面の切り取り・開発者向けなど）。</summary>
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "share", "createQrCode", "webCapture", "webSelect", "inspectElement", "copyLinkToHighlight", "writingDirection", "other",
    };

    public static void Attach(WebView2 view, Func<CoreWebView2ContextMenuTarget, IEnumerable<WebMenuItem>>? own = null)
    {
        view.CoreWebView2.ContextMenuRequested += (_, e) =>
        {
            e.Handled = true; // ブラウザーのメニューを出さない
            var items = Join(own?.Invoke(e.ContextMenuTarget) ?? [], Read(e.MenuItems, id => e.SelectedCommandId = id));
            if (items.Count == 0)
                return;
            // 選んだ番号は、待ってもらっている間に渡す。押した項目は、メニューが閉じたあとに動くことがある
            var wait = e.GetDeferral();
            var menu = Build(items, view);
            // ページは別の窓なので、そこを押してもメニューが閉じない。ページに手が移ったら閉じる（開いた直後の知らせは、右クリックそのもの）
            var opened = Environment.TickCount64;
            void OnPageFocus(object s, System.Windows.RoutedEventArgs a)
            {
                if (Environment.TickCount64 - opened > 300)
                    menu.IsOpen = false;
            }
            view.GotFocus += OnPageFocus;
            menu.Closed += (_, _) =>
            {
                view.GotFocus -= OnPageFocus;
                view.Dispatcher.BeginInvoke(DispatcherPriority.Background, wait.Complete);
            };
            menu.IsOpen = true;
        };
    }

    private static List<WebMenuItem> Read(IEnumerable<CoreWebView2ContextMenuItem> items, Action<int> choose) =>
    [
        .. items.Where(i => !Hidden.Contains(i.Name)).Select(i =>
        {
            var id = i.CommandId;
            return new WebMenuItem(i.Label, () => choose(id))
            {
                Keys = i.ShortcutKeyDescription, IsEnabled = i.IsEnabled, IsChecked = i.IsChecked,
                IsSeparator = i.Kind == CoreWebView2ContextMenuItemKind.Separator,
                Children = i.Kind == CoreWebView2ContextMenuItemKind.Submenu ? Read(i.Children, choose) : [],
            };
        }),
    ];

    internal static List<WebMenuItem> Join(IEnumerable<WebMenuItem> own, IReadOnlyList<WebMenuItem> page)
    {
        List<WebMenuItem> all = [.. own];
        if (all.Count > 0 && page.Count > 0)
            all.Add(new WebMenuItem("") { IsSeparator = true });
        return [.. all, .. page];
    }

    internal static ContextMenu Build(IEnumerable<WebMenuItem> items, System.Windows.FrameworkElement view)
    {
        var menu = new ContextMenu { PlacementTarget = view, Placement = PlacementMode.MousePoint, Style = PlainMenus.AppStyle(view) };
        Fill(menu, items);
        return menu;
    }

    private static void Fill(ItemsControl menu, IEnumerable<WebMenuItem> items)
    {
        foreach (var item in items)
        {
            if (item.IsSeparator)
            {
                menu.Items.Add(new Separator());
                continue;
            }
            var row = GalleryMenus.Add(menu, Plain(item.Label), item.Act ?? (() => { }), item.IsChecked);
            (row.InputGestureText, row.IsEnabled) = (item.Keys, item.IsEnabled);
            Fill(row, item.Children);
        }
    }

    /// <summary>「戻る(&amp;B)」のような、キーの印を外す。</summary>
    internal static string Plain(string label) => KeyMark().Replace(label, "").Replace("&&", "&", StringComparison.Ordinal);

    [GeneratedRegex(@"\s*\(&[^&)]\)|(?<!&)&(?!&)")]
    private static partial Regex KeyMark();
}
