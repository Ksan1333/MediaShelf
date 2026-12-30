using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Collect.Creators;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 作品の並びの上の絞り込み（2026-12-30 ユーザー希望「Pawchive や hitomi.la、rule34video でフィルタ条件を変えられるようにしたい」）。
/// 選ぶと、その条件の URL を開くだけ（<see cref="SiteFilters"/>）。いつもこの条件で開くようにもできる。
/// </summary>
internal sealed partial class SitePage
{
    readonly StackPanel filterRow = new() { Orientation = Orientation.Horizontal };
    IReadOnlyList<SiteFilter> filters = [];
    IReadOnlyList<SiteOffer> offers = [];

    /// <summary>見本の画面で、開いていることにする URL。</summary>
    string? demoAddress;

    /// <summary>今のページの絞り込み（一覧でないページでは空）。</summary>
    internal IReadOnlyList<SiteFilter> Filters => filters;

    /// <summary>最初に開くページ。「いつもこの条件で開く」で変えられる。</summary>
    string Home => store.GetSetting(SettingKeys.SiteHome(source)) is { } own && SiteFilters.Of(source, own).Count > 0 ? own : home;

    void ShowFilters()
    {
        var now = SiteFilters.Of(source, demoAddress ?? Address, offers);
        if (now.Select(f => (f.Key, f.Current.Url)).SequenceEqual(filters.Select(f => (f.Key, f.Current.Url))))
        {
            filters = now;
            return;
        }
        filters = now;
        filterRow.Children.Clear();
        foreach (var filter in now)
        {
            var key = filter.Key;
            var chip = new Chip(filter.IsSet ? filter.Current.Name : filter.Label, glyphAfter: "\uE70D") { IsOn = filter.IsSet, Margin = new Thickness(0, 0, 8, 0), ToolTip = $"{filter.Label}：{filter.Current.Name}" };
            AutomationProperties.SetName(chip, $"{filter.Label}：{filter.Current.Name}");
            chip.Click += (_, _) => OpenFilterMenu(key, chip);
            filterRow.Children.Add(chip);
        }
    }

    void OpenFilterMenu(string key, UIElement target)
    {
        if (filters.FirstOrDefault(f => f.Key == key) is not { } filter)
            return;
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu"), MaxHeight = 560 };
        foreach (var choice in filter.Choices)
            Add(choice.Name, choice.Value == filter.Value, () => PickFilter(key, choice.Value));
        if (page?.Kind != SitePageKind.Creator)
        {
            menu.Items.Add(new Separator());
            Add("いつもこの条件で開く", filter.Current.Url == Home, KeepFilters);
        }
        menu.IsOpen = true;

        void Add(string text, bool isChecked, Action act)
        {
            var entry = new MenuItem { Header = text.Replace("_", "__", StringComparison.Ordinal), IsChecked = isChecked };
            entry.Click += (_, _) => act();
            menu.Items.Add(entry);
        }
    }

    /// <summary>条件を 1 つ変えて、その一覧を 1 ページ目から開く。</summary>
    internal void PickFilter(string key, string value)
    {
        if (filters.FirstOrDefault(f => f.Key == key) is not { } filter || filter.Value == value || filter.Choices.FirstOrDefault(c => c.Value == value) is not { } choice)
            return;
        if (key == SiteFilters.Language)
            store.SetSetting(SettingKeys.HitomiLanguage, value);
        Navigate(choice.Url);
    }

    /// <summary>今の条件を、このサイトで最初に開くページにする（もうそうなら、はじめの条件に戻す）。</summary>
    internal void KeepFilters()
    {
        if (filters.Count == 0)
            return;
        var url = filters[0].Current.Url;
        var undo = url == Home && Home != home;
        store.SetSetting(SettingKeys.SiteHome(source), undo || url == home ? null : url);
        status(undo ? $"次から、{Sources.DisplayName(source)} は、はじめの条件で開きます。" : $"次から、{Sources.DisplayName(source)} はこの条件で開きます。");
    }

    // ───────────── 「全部保存」の言語（hitomi.la） ─────────────

    /// <summary>
    /// 「全部保存」で集める作者のページ。作品のページにある作者のリンクは、いつも全部の言語（「-all.html」）なので、選んでいる言語に替える。
    /// 作者のページそのものを開いているときは、見えているとおりにする。
    /// </summary>
    internal string? BulkUrl(string? url)
    {
        if (url is null || SiteFilters.LanguageOf(source, url) != "all" || url == Address)
            return url;
        var here = BulkCollect.IsUserUrl(source, Address) ? "all" : SiteFilters.LanguageOf(source, Address) ?? store.GetSetting(SettingKeys.HitomiLanguage) ?? "japanese";
        return SiteFilters.WithLanguage(url, here);
    }

    /// <summary>確かめる窓に出す言語（「日本語」など。言語のないサイトでは空）。</summary>
    string LanguageNote(string url) => SiteFilters.LanguageOf(source, url) is { } language ? SiteFilters.LanguageName(language) : "";
}
