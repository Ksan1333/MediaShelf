using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 画面の中のタブ（v0.66.0。2026-11-04 ユーザー希望「仕分けがややこしすぎるので、１個か２個だけにしたい」）。
/// 仕分けは左の一覧では「受信箱」と「整理」の 2 つだけにし、要確認は受信箱の、一括命名は整理の中のタブにする。
/// タブの項目（NavItem.Host がある）も SelectedNav に入る。左の一覧の選択は SidebarNav（タブなら持ち主の項目）。
/// </summary>
public sealed record PageTab(NavItem Nav, string Text);

public partial class ShellViewModel
{
    /// <summary>左の一覧で選ばれて見える項目。タブの画面のときは持ち主（受信箱・整理）。</summary>
    public NavItem? SidebarNav
    {
        // 下の段（ガイド・設定）と、左の一覧にない画面（タグの一覧・タグの画面）を開いているときは、左の一覧では何も選ばない（選んだままに見えないように）
        get => SelectedNav is { IsFooter: true } or { IsHome: true } || SidebarOf(SelectedNav) is { IsTags: true } ? null : SidebarOf(SelectedNav);
        set
        {
            // 一覧を作り直したとき（項目を隠したなど）に null が来ることがある。タブの中にいるときに持ち主を選び直しても、タブは変えない
            if (value is null || ReferenceEquals(value, SidebarOf(SelectedNav)))
                return;
            SelectedNav = value;
        }
    }

    /// <summary>
    /// 左の一覧の、選ばれて見えている「メディア別」を押した: メディアの中（カードから入った・メディアの項目を開いた）にいるなら、メディアのカードへ戻る。
    /// タグの一覧にいるときに「設定」を押したら、設定へ戻る。
    /// </summary>
    public void ReturnToSidebarItem(NavItem item)
    {
        if (item.IsSettings && IsTagsPage)
        {
            OpenTagSettings();
            return;
        }
        if ((item.IsCare || item.IsCreate) && ReferenceEquals(item, SidebarOf(SelectedNav)))
        {
            SelectedNav = item; // 中の画面から、カードへ戻る
            return;
        }
        if (item.Label != MediaHubLabel || !ReferenceEquals(item, SidebarOf(SelectedNav)))
            return;
        if (SelectedNav is { IsMedia: true })
            SelectedNav = item;
        else if (LeaveGroups())
        {
            ResetShown();
            SelectedItem = null;
            ApplyFilter();
        }
    }

    /// <summary>左の一覧で選んで見せる項目: タブなら持ち主、メディアならメディア別（2026-11-11 からメディアは左の一覧に出さない）。</summary>
    private NavItem SidebarOf(NavItem item) =>
        item is { IsMedia: true } && _nav.FirstOrDefault(n => n.Label == MediaHubLabel) is { } hub ? hub : HostOf(item);

    /// <summary>画面の題名に出す項目（タブの画面なら持ち主）。</summary>
    public NavItem PageTitleNav => HostOf(SelectedNav);

    /// <summary>サイドバーのいちばん上（ホーム）。</summary>
    public IReadOnlyList<NavItem> HomeNavs => _nav.Where(n => n.IsHome).ToList();

    public NavItem? HomeNav
    {
        get => SelectedNav is { IsHome: true } home ? home : null;
        set
        {
            if (value is not null && !ReferenceEquals(value, SelectedNav))
                SelectedNav = value;
        }
    }

    /// <summary>左の一覧の下の段の項目（ガイド・設定。2026-11-10 ユーザー「サイドバーがごちゃついてるので直してほしい」）。</summary>
    public IReadOnlyList<NavItem> FooterNavs => _nav.Where(n => n.IsFooter).ToList();

    /// <summary>下の段で選ばれて見える項目（設定と、設定から開くタグの一覧を開いているときだけ）。</summary>
    public NavItem? FooterNav
    {
        get => SelectedNav is { IsFooter: true } ? SelectedNav : IsTagsPage ? _nav.First(n => n.IsSettings) : null;
        set
        {
            if (value is null || ReferenceEquals(value, SelectedNav))
                return;
            SelectedNav = value;
        }
    }

    /// <summary>今の画面のタブ（持ち主＋中のタブ）。タブのない画面では空。</summary>
    public IReadOnlyList<PageTab> PageTabs
    {
        get
        {
            var host = HostOf(SelectedNav);
            if (host.IsCare || host.IsCreate)
                return []; // お手入れの中はカードから、生成の中の画面はサイドバーのカードなどから入る（タブは出さない。2026-12-16）
            var children = _nav.Where(n => n.Host == host.Label).ToList();
            if (children.Count == 0)
                return [];
            return [new PageTab(host, TabText(host)), .. children.Select(c => new PageTab(c, TabText(c)))];
        }
    }

    public bool HasPageTabs => PageTabs.Count > 0;

    /// <summary>選んでいるタブ（PageTabs の中の SelectedNav）。</summary>
    public PageTab? SelectedPageTab
    {
        get => PageTabs.FirstOrDefault(t => ReferenceEquals(t.Nav, SelectedNav));
        set
        {
            if (value is not null && !ReferenceEquals(value.Nav, SelectedNav))
                SelectedNav = value.Nav;
        }
    }

    private NavItem HostOf(NavItem item) =>
        item?.Host is { } host && _nav.FirstOrDefault(n => n.Label == host) is { } owner ? owner : item!;

    private string TabText(NavItem item)
    {
        if (item.IsPhotos || item.IsPhotoMap)
            return item.IsPhotos ? "流れ" : HasPhotoMap ? "地図" : "場所"; // 枚数は、画面の右上に出す
        var text = item.TabLabel ?? item.Label;
        if (item.Filter is { } filter && _allWorks.Count > 0)
            text += $"  {TabCount(item, filter):N0}";
        return text;
    }

    // 2026-11-19: タブの件数は、PageTabs を読むたび（HasPageTabs・SelectedPageTab でも）に 28 万件を数え直していた。
    // 作品の一覧が同じあいだは覚えておき、一覧が変わった・RaisePageTabs で出し直すときに数え直す
    private readonly Dictionary<NavItem, int> _tabCounts = new(ReferenceEqualityComparer.Instance);
    private IReadOnlyList<WorkSummary>? _tabCountsWorks;

    private int TabCount(NavItem item, Func<WorkSummary, bool> filter)
    {
        if (!ReferenceEquals(_tabCountsWorks, _allWorks))
        {
            _tabCounts.Clear();
            _tabCountsWorks = _allWorks;
        }
        if (!_tabCounts.TryGetValue(item, out var count))
            _tabCounts[item] = count = _allWorks.Count(filter);
        return count;
    }

    /// <summary>左の一覧の項目でも、タブでも、選んで開ける項目か（隠したメディアは開けない）。</summary>
    private bool IsNavReachable(NavItem item) => item.Media is not { Hidden: true } && (FeatureOf(item.Label) is not { } feature || _features.IsOn(feature));

    private void RaisePageTabs()
    {
        _tabCounts.Clear(); // メディアを隠したなど、一覧が同じでも件数が変わることがある
        OnPropertyChanged(nameof(SidebarNav));
        OnPropertyChanged(nameof(HomeNav));
        OnPropertyChanged(nameof(FooterNav));
        OnPropertyChanged(nameof(PageTitleNav));
        RaiseTopBar();
        OnPropertyChanged(nameof(PageTabs));
        OnPropertyChanged(nameof(HasPageTabs));
        OnPropertyChanged(nameof(SelectedPageTab));
    }
}
