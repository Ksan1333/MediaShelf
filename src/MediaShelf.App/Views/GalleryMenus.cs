using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 作品の一覧ではないギャラリー（<see cref="IGalleryPage"/>）の、並べ替え・グループ・表示・フィルターのメニュー。
/// 項目の名前と並びは、作品の一覧のもの（ShellMenus.xaml の SortMenu など）にそろえる。
/// </summary>
internal static class GalleryMenus
{
    /// <summary>テーマの IconFont と同じもの（開く前のメニューは、画面の資源をたどれない）。</summary>
    private static readonly FontFamily Icons = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    /// <summary>背景のメニューに足した項目の印（開き直したときに外す）。</summary>
    private static readonly object Mark = new();

    /// <summary>上の段のボタンの下に出すメニュー（今の画面が作品の一覧なら null。ShellMenus のものを使う）。</summary>
    internal static ContextMenu? Below(string key, FrameworkElement button, ShellViewModel? shell)
    {
        if (shell?.GalleryPage is not { } page || (key == "ViewMenu" && page.Looks.Count == 0))
            return null;
        Action<ItemsControl>? fill = key switch
        {
            "SortMenu" => m => FillSort(m, page),
            "GroupingMenu" => m => FillGroup(m, page),
            "ViewMenu" => m => FillLook(m, shell, page),
            "FilterMenu" => page.FillFilter,
            _ => null,
        };
        if (fill is null)
            return null;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom, Style = (Style)button.FindResource("DarkContextMenu") };
        fill(menu);
        return menu;
    }

    /// <summary>背景の右クリック（GalleryMenu）を開いた: 今の画面の並べ替えなどを、作品の一覧と同じ順に足す。</summary>
    internal static void ShowPageItems(ContextMenu menu, ShellViewModel? shell)
    {
        for (var i = menu.Items.Count - 1; i >= 0; i--)
            if (menu.Items[i] is FrameworkElement old && ReferenceEquals(old.Tag, Mark))
                menu.Items.RemoveAt(i);
        // 「この画面の並べ方」の 2 行は、作品の一覧のためのもの
        foreach (var own in menu.Items.OfType<MenuItem>().Take(2))
            own.Visibility = shell?.GalleryPage is null ? Visibility.Visible : Visibility.Collapsed;
        if (shell?.GalleryPage is not { } page)
            return;
        var at = menu.Items.OfType<MenuItem>().FirstOrDefault(m => Equals(m.Header, "表示")) is { } looks ? menu.Items.IndexOf(looks) + 1 : 0;
        void Put(FrameworkElement item)
        {
            item.Tag = Mark;
            menu.Items.Insert(at++, item);
        }
        void Sub(string header, string glyph, bool isShown, Action<ItemsControl> fill)
        {
            if (!isShown)
                return;
            var item = Item(header, glyph);
            fill(item);
            Put(item);
        }

        Sub("表示", "\uF0E2", page.Looks.Count > 0, m => FillLook(m, shell, page));
        Sub("並べ替え", "\uE8CB", page.Sorts.Count > 0, m => FillSort(m, page));
        Sub("グループで表示", "\uF168", page.Groups.Count > 0, m => FillGroup(m, page));
        Sub("フィルター", "\uE71C", page.HasFilter, page.FillFilter);
        var more = new MenuItem();
        page.FillMore(more);
        foreach (var item in more.Items.OfType<FrameworkElement>().ToList())
        {
            more.Items.Remove(item);
            Put(item);
        }
        if (page.CanReload)
        {
            var reload = Item("最新の状態にする", "\uE72C");
            reload.Click += (_, _) => page.Reload();
            Put(reload);
        }
        Put(new Separator());
        MenuSeparators.Tidy(menu);

        MenuItem Item(string header, string glyph) => new()
        {
            Header = header, Icon = new TextBlock { FontFamily = Icons, Text = glyph },
        };
    }

    internal static void FillSort(ItemsControl menu, IGalleryPage page)
    {
        foreach (var choice in page.Sorts)
            Add(menu, choice.Label, () => page.SetSort(choice.Id, choice.Id == page.Sort ? page.Descending ?? false : choice.Down), page.Sort == choice.Id);
        if (page.Descending is not { } descending)
            return;
        menu.Items.Add(new Separator());
        Add(menu, "昇順", () => page.SetSort(page.Sort, false), !descending);
        Add(menu, "降順", () => page.SetSort(page.Sort, true), descending);
    }

    internal static void FillGroup(ItemsControl menu, IGalleryPage page)
    {
        foreach (var choice in page.Groups)
            Add(menu, choice.Label, () => page.SetGroup(choice.Id), page.Group == choice.Id);
        page.FillGroupMore(menu);
    }

    internal static void FillLook(ItemsControl menu, ShellViewModel shell, IGalleryPage page)
    {
        foreach (var (label, size) in new[] { ("大アイコン", CardSize.Large), ("中アイコン", CardSize.Medium), ("小アイコン", CardSize.Small) })
            Add(menu, label, () => shell.SetCardSizeCommand.Execute(size), page.Look != GalleryLook.List && page.Size == size);
        if (page.Looks.Contains(GalleryLook.Fit))
            Add(menu, "段組み（絵の形に合わせる）", () => shell.ShowMasonryCommand.Execute(null), page.Look == GalleryLook.Fit);
        if (page.Looks.Contains(GalleryLook.List))
            Add(menu, "詳細（リスト）", () => shell.ShowListCommand.Execute(null), page.Look == GalleryLook.List);
        if (!page.HasDateRail && !page.HasDetails)
            return;
        menu.Items.Add(new Separator());
        if (page.HasDateRail)
            Add(menu, "日付の列（日付の順のとき）", () => shell.DateRail = !shell.DateRail, shell.DateRail);
        if (page.HasDetails)
            Add(menu, "詳細ペイン", () => shell.ToggleDetailsPaneCommand.Execute(null), page.ShowsDetails);
    }

    internal static MenuItem Add(ItemsControl menu, string text, Action act, bool isChecked = false)
    {
        var item = new MenuItem { Header = text.Replace("_", "__", StringComparison.Ordinal), IsChecked = isChecked };
        item.Click += (_, _) => act();
        menu.Items.Add(item);
        return item;
    }
}
