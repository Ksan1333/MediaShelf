using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Collect.Creators;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 作品の並びの上の絞り込み（2026-12-30 ユーザー希望「Pawchive や hitomi.la、rule34video でフィルタ条件を変えられるようにしたい」）。
/// 選ぶと、その条件の URL を開くだけ（<see cref="SiteFilters"/>）。いつもこの条件で開くようにもできる。Pawchive の人気の投稿には、前の日・次の日（週・月）のボタンも並ぶ。
/// </summary>
internal sealed partial class SitePage
{
    readonly StackPanel filterRow = new() { Orientation = Orientation.Horizontal };
    IReadOnlyList<SiteFilter> filters = [];
    IReadOnlyList<SiteStep> steps = [];
    IReadOnlyList<SiteOffer> offers = [];

    /// <summary>見本の画面で、開いていることにする URL。</summary>
    string? demoAddress;

    /// <summary>今のページの絞り込み（一覧でないページでは空）。</summary>
    internal IReadOnlyList<SiteFilter> Filters => filters;

    /// <summary>前の日・次の日などのボタン（Pawchive の人気の投稿だけ）。</summary>
    internal IReadOnlyList<SiteStep> Steps => steps;

    /// <summary>段の左のボタンと、見ている日（テスト用）。</summary>
    internal IReadOnlyList<UIElement> FilterButtons => [.. filterRow.Children.OfType<UIElement>()];

    /// <summary>最初に開くページ。「いつもこの条件で開く」「いつもこの検索で開く」で変えられる。</summary>
    string Home => store.GetSetting(SettingKeys.SiteHome(site)) is { } own && (SiteFilters.Of(site, own).Count > 0 || IsSearch(own)) ? own : home;

    bool IsSearch(string url) => SiteQueries.Read(site, url) is { IsEmpty: false };

    /// <summary>言葉かジャンルで探した一覧を開いているか（「いつもこの検索で開く」を押せる）。</summary>
    public bool ShowsSearch => IsSearch(Address);

    /// <summary>開いている検索が、このサイトで最初に開くページか。</summary>
    public bool KeepsSearch => ShowsSearch && Address == Home;

    void ShowFilters()
    {
        var url = demoAddress ?? Address;
        var (now, moves) = (SiteFilters.Of(site, url, offers), SiteFilters.Steps(site, url, DateOnly.FromDateTime(DateTime.UtcNow), offers));
        var same = now.Select(f => (f.Key, f.Current.Url)).SequenceEqual(filters.Select(f => (f.Key, f.Current.Url))) && moves.SequenceEqual(steps);
        (filters, steps) = (now, moves);
        if (same)
            return;
        filterRow.Children.Clear();
        foreach (var filter in now)
        {
            var key = filter.Key;
            var chip = new Chip(filter.IsSet ? filter.Current.Name : filter.Label, glyphAfter: "\uE70D") { IsOn = filter.IsSet, Margin = new Thickness(0, 0, 8, 0), ToolTip = $"{filter.Label}：{filter.Current.Name}" };
            AutomationProperties.SetName(chip, $"{filter.Label}：{filter.Current.Name}");
            chip.Click += (_, _) => OpenFilterMenu(key, chip);
            filterRow.Children.Add(chip);
        }
        foreach (var step in moves)
        {
            if (!step.IsBack && SiteFilters.DayOf(site, url) is { } day)
                filterRow.Children.Add(new TextBlock { Text = DayText(day), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 10, 0) });
            var button = new Chip(step.Name, glyph: step.IsBack ? "\uE76B" : null, glyphAfter: step.IsBack ? null : "\uE76C") { IsEnabled = step.Url is not null, Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetName(button, step.Name);
            button.Click += (_, _) => TakeStep(step);
            filterRow.Children.Add(button);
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
            Add("いつもこの条件で開く", SiteFilters.StartOf(site, filter.Current.Url) == Home, KeepFilters);
        }
        menu.IsOpen = true;

        void Add(string text, bool isChecked, Action act)
        {
            var entry = new MenuItem { Header = text.Replace("_", "__", StringComparison.Ordinal), IsChecked = isChecked };
            entry.Click += (_, _) => act();
            menu.Items.Add(entry);
        }
    }

    static string DayText(DateOnly day) => day.ToString(day.Year == DateTime.Now.Year ? "M/d（ddd）" : "yyyy/M/d（ddd）", CultureInfo.GetCultureInfo("ja-JP"));

    /// <summary>前の日・次の日など。</summary>
    internal void TakeStep(SiteStep step)
    {
        if (step.Url is { } url)
            Navigate(url);
    }

    /// <summary>条件を 1 つ変えて、その一覧を 1 ページ目から開く。</summary>
    internal void PickFilter(string key, string value)
    {
        if (filters.FirstOrDefault(f => f.Key == key) is not { } filter || filter.Value == value || filter.Choices.FirstOrDefault(c => c.Value == value) is not { } choice)
            return;
        if (key == SiteFilters.Language)
            store.SetSetting(SettingKeys.LanguageOf(site), value);
        Navigate(choice.Url);
    }

    /// <summary>今の条件を、このサイトで最初に開くページにする（もうそうなら、はじめの条件に戻す）。</summary>
    internal void KeepFilters()
    {
        if (filters.Count > 0)
            KeepHome(SiteFilters.StartOf(site, filters[0].Current.Url));
    }

    /// <summary>開いている検索を、このサイトで最初に開くページにする（もうそうなら、はじめのページに戻す）。</summary>
    public void KeepSearch()
    {
        if (ShowsSearch)
            KeepHome(Address);
    }

    void KeepHome(string url)
    {
        var undo = url == Home && Home != home;
        store.SetSetting(SettingKeys.SiteHome(site), undo || url == home ? null : url);
        status(undo ? $"次から、{Sources.DisplayName(site)} は、はじめの条件で開きます。" : $"次から、{Sources.DisplayName(site)} はこの条件で開きます。");
    }

    // ───────────── 「全部保存」の言語（hitomi.la・nhentai） ─────────────

    /// <summary>「全部保存」で集める言語のうち、作者のページの URL では決まらないもの（nhentai。選んだことがなければ日本語）。ほかのサイトは null。</summary>
    internal string? BulkLanguage => source == Sources.Nhentai ? store.GetSetting(SettingKeys.LanguageOf(source)) ?? "japanese" : null;

    /// <summary>
    /// 「全部保存」で集める作者のページ。作品のページにある作者のリンクは、いつも全部の言語（「-all.html」）なので、選んでいる言語に替える。
    /// 作者のページそのものを開いているときは、見えているとおりにする。e-hentai では、hitomi.la の同じ作者の、選んでいる言語のページから集める。
    /// </summary>
    internal string? BulkUrl(string? url)
    {
        if (site == Sources.EHentai)
            return CreatorAccounts.Parse(url) is { Source: Sources.Hitomi } author && IsSiteUrl(url) ? SiteFilters.WithLanguage(author.Url, store.GetSetting(SettingKeys.LanguageOf(site)) ?? "japanese") : null;
        if (url is null || SiteFilters.LanguageOf(source, url) != "all" || url == Address)
            return url;
        var here = BulkCollect.IsUserUrl(source, Address) ? "all" : SiteFilters.LanguageOf(source, Address) ?? store.GetSetting(SettingKeys.HitomiLanguage) ?? "japanese";
        return SiteFilters.WithLanguage(url, here);
    }

    /// <summary>確かめる窓に出す言語（「日本語」など。言語のないサイトでは空）。</summary>
    string LanguageNote(string url) => (BulkLanguage ?? SiteFilters.LanguageOf(source, url)) is { } language ? SiteFilters.LanguageName(language) : "";
}
