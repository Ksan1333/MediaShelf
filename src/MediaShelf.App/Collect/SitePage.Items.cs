using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Create;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトのページの代わりに、読み取った作品を並べて見せるところ（Rule34Video・hitomi.la・nhentai・e-hentai・Pawchive）。
/// サイトのページは画面の外で動かし続け（<see cref="BrowserFrame.IsAside"/>）、ログイン・戻る進む・次のページ・作者の記録は、そのページがこれまでどおり行う。
/// 作品が並ぶページのときだけ並べ、作品のページ・ログインや確認の画面では、サイトのページを出す。
/// </summary>
internal sealed partial class SitePage
{
    /// <summary>作品のないページが届いてから、サイトのページに替えるまで（一覧を入れ替える途中の、空の一瞬では替えない）。</summary>
    static readonly TimeSpan PlainAfter = TimeSpan.FromMilliseconds(700);

    /// <summary>「続きを読む」を待つ長さ。</summary>
    static readonly TimeSpan MoreLimit = TimeSpan.FromSeconds(20);

    /// <summary>続けて押した 2 回目を無視する長さ（ダブルクリックで、保存してすぐ取りやめないように）。</summary>
    const int PressGap = 800;

    /// <summary>作品を並べる画面（並べないサイトでは null）。</summary>
    SiteItemsView? items;

    /// <summary>今は、作品を並べるページか（サイトのページをそのまま見る設定とは別）。</summary>
    bool onList = true;

    readonly DispatcherTimer toPlain = new() { Interval = PlainAfter };
    readonly DispatcherTimer moreLimit = new() { Interval = MoreLimit };
    readonly Dictionary<bool, Button> modes = [];
    TextBlock? hint;

    /// <summary>絞り込みと、並べ方の切り替えの段。</summary>
    FrameworkElement? strip;

    /// <summary>作品を並べて見せているか。</summary>
    internal bool ShowsItems => items is not null && onList && !IsPlain && !IsList;

    internal SiteItemsView? ItemsView => items;

    /// <summary>絵のぼかし（設定の「ぼかし」。集めるの画面が入れる）。</summary>
    public (double Radius, bool RevealOnHover) Blur { set => items?.Blur = value; }

    /// <summary>このサイトは、作品を並べずにページをそのまま見せるか（サイトごとに覚える）。</summary>
    public bool IsPlain
    {
        get => PlainSites.Contains(site);
        set
        {
            var sites = PlainSites.Where(s => s != site).ToList();
            if (value)
                sites.Add(site);
            store.SetSetting(SettingKeys.PlainSites, sites.Count > 0 ? string.Join(',', sites) : null);
            UpdateItems();
            Changed?.Invoke();
            FocusPage();
        }
    }

    string[] PlainSites => store.GetSetting(SettingKeys.PlainSites)?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];

    void InitItems()
    {
        StripHost.Content = search = MakeSearch();
        if (!CanHide)
        {
            ShowSearch();
            return;
        }
        items = new SiteItemsView(wide: source == Sources.Rule34Video, fits: source is Sources.Hitomi or Sources.Nhentai or Sources.Pawchive, authors: source is Sources.Hitomi or Sources.Nhentai or Sources.Pawchive)
        {
            Hide = Hides, FetchPicture = FetchPictureAsync, FillMenu = FillItemMenu,
            FetchTeaser = source == Sources.Rule34Video ? (item, ct) => downloads.Thumbs.Browsing.FetchTeaserAsync(source, item.Id, item.Preview, RefererOf(item), ct) : null,
            FetchPages = source == Sources.Hitomi ? FetchPagesAsync : null,
            FetchGallery = source == Sources.Hitomi ? FetchGalleryAsync : null,
        };
        items.Pressed += PressListed;
        items.Opened += item => Navigate(item.Url);
        items.MoreRequested += () =>
        {
            moreLimit.Stop();
            moreLimit.Start();
            GoNextPage();
        };
        items.Changed += () => { UpdateHint(); Changed?.Invoke(); };
        toPlain.Tick += (_, _) =>
        {
            toPlain.Stop();
            if (page is { Kind: SitePageKind.None })
                SetOnList(false);
        };
        moreLimit.Tick += (_, _) =>
        {
            moreLimit.Stop();
            if (!items.IsReadingMore)
                return;
            items.StopReading();
            status("続きのページが届きませんでした。もう一度「続きを読む」を押すか、「サイトのページ」で確かめてください。");
        };
        ContentHost.Children.Add(items);
        strip = MakeStrip();
        finder = source == Sources.Pawchive ? MakeFinder() : null;
        StripHost.Content = finder is null ? strip : new StackPanel { Children = { finder, strip } };
        UpdateItems();
    }

    // ───────────── 出し分け ─────────────

    /// <summary>ほかのページへ移り始めた。作品のページか、ほかのサイトのページなら、すぐサイトのページに替える。</summary>
    void OnLeaving(string url)
    {
        if (gate.IsAway(url) || Sources.TryParseUrl(url, out var s, out _) && s == source)
            SetOnList(false);
    }

    /// <summary>ページの中身が分かった。</summary>
    void OnPageShown(PageBarState now)
    {
        if (items is null)
            return;
        toPlain.Stop();
        items.HasNext = now.Next > 0;
        if (now.Kind is SitePageKind.List or SitePageKind.Creator)
            SetOnList(true);
        else
        {
            if (now.Kind == SitePageKind.Item)
                SetOnList(false);
            else if (onList)
                toPlain.Start();
            else
                UpdateItems();
        }
    }

    void SetOnList(bool value)
    {
        if (items is null)
            return;
        onList = value;
        if (!value)
            items.StopReading();
        UpdateItems();
    }

    /// <summary>作品の並びとサイトのページの、どちらを出すか。</summary>
    void UpdateItems()
    {
        ShowSearch();
        if (items is null)
            return;
        var shows = ShowsItems;
        frame.IsAside = shows;
        items.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        items.IsLoading = IsLoading || page is null || items.IsEmpty;
        ShowFilters();
        // 切り替えの段は、作品の並ぶページと、絞り込みで 1 つもなくなったページだけ。読み込みの間は、ページの高さが変わらないようにそのまま
        if (IsList || !onList && filters.Count == 0)
            strip!.Visibility = Visibility.Collapsed;
        else if (shows || filters.Count > 0 || page is { Kind: SitePageKind.List or SitePageKind.Creator })
            strip!.Visibility = Visibility.Visible;
        // 調べる欄は、作品のページ・作者の一覧など、どのページでも出す（ほかのサイトへ出ている間だけ隠す）
        finder?.Visibility = IsList || IsAway ? Visibility.Collapsed : Visibility.Visible;
        StripHost.Visibility = strip!.Visibility == Visibility.Visible || finder is { Visibility: Visibility.Visible } ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (plain, button) in modes)
            button.Tag = plain == IsPlain;
        UpdateHint();
    }

    FrameworkElement MakeStrip()
    {
        var theme = items!;
        hint = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 0, 0, 0) };
        foreach (var (text, plain, tip) in new[] { ("作品を並べる", false, "読み取った作品だけを並べる"), ("サイトのページ", true, "サイトのページをそのまま見る（分類・並べ替え・ログインなど）") })
        {
            var button = modes[plain] = new Button
            {
                Content = text, ToolTip = tip, Style = (Style)theme.FindResource("SegmentButton"), FontFamily = (FontFamily)theme.FindResource("UiFont"), FontSize = 13, Width = double.NaN, MinWidth = 108,
            };
            AutomationProperties.SetName(button, text);
            button.Click += (_, _) => IsPlain = plain;
            buttons.Children.Add(button);
        }
        DockPanel.SetDock(buttons, Dock.Right);
        DockPanel.SetDock(filterRow, Dock.Left);
        return new DockPanel { Margin = new Thickness(0, 0, 0, 8), Children = { buttons, filterRow, hint }, Visibility = Visibility.Collapsed };
    }

    void UpdateHint()
    {
        if (hint is null)
            return;
        hint.Text = !ShowsItems || items!.IsEmpty ? "" : "押すと保存、もう一度押すと取りやめ。作品のページは、左上のボタンか右クリックから。" + (items.HiddenCount > 0 ? $"　見たもの {items.HiddenCount}件を隠しています" : "");
        hint.ToolTip = hint.Text.Length > 0 ? hint.Text : null; // 狭い窓では途中で切れる
    }

    // ───────────── 作品 ─────────────

    /// <summary>ページから読み取った作品が届いた。</summary>
    void ShowItems(List<SiteFound> found)
    {
        if (items is null || found.Count == 0)
            return;
        moreLimit.Stop();
        items.Show([.. found.Select(WithLocalTitle)], made => SetStates(made));
        UpdateItems();
        if (source == Sources.Nhentai)
            _ = ReadLocalTitlesAsync(items);
        if (source == Sources.Pawchive)
            _ = NameAuthorsAsync(items);
    }

    /// <summary>Pawchive の作者の一覧（true なら、1 日より古い控えを取り直す）。</summary>
    public Func<bool, Task<PawchiveCreators?>>? PawchiveNames { get; init; }

    /// <summary>Pawchive の投稿の一覧には作者の番号しかないので、名前を作者の一覧から引く。控えに載っていない作者がいるときだけ、控えを新しくする。</summary>
    async Task NameAuthorsAsync(SiteItemsView view)
    {
        foreach (var fresh in new[] { false, true })
        {
            var nameless = view.Items.Where(i => i.Author is null).ToList();
            if (nameless.Count == 0 || PawchiveNames is null || await PawchiveNames(fresh) is not { } names)
                return;
            foreach (var item in nameless)
                if (names.NameOf(item.Id) is { } name)
                    item.Learn(name);
            view.Refresh([.. nameless.Where(i => i.Author is not null)]);
        }
    }

    List<SiteItem> SetStates(IReadOnlyList<SiteItem> list)
    {
        var states = store.GetStates(source, list.Select(i => i.Id).ToList());
        return [.. list.Where(i =>
        {
            states.TryGetValue(i.Id, out var state);
            return i.SetState(state?.Reviewed ?? false, state?.Saved ?? false, downloads.Find(source, i.Id));
        })];
    }

    void RefreshItems(IReadOnlyCollection<string> ids)
    {
        if (items is null)
            return;
        var wanted = ids.ToHashSet();
        items.Refresh(SetStates([.. items.Items.Where(i => wanted.Contains(i.Id))]));
    }

    /// <summary>帯の数を、並べた作品の数にする。</summary>
    PageBarState? Counted(PageBarState? page)
    {
        if (page is not { Kind: SitePageKind.List or SitePageKind.Creator } || !ShowsItems || items!.IsEmpty)
            return page;
        var all = items.Items.ToList();
        return page with { Shown = all.Count, Fresh = all.Count(i => i.IsFresh), Seen = all.Count(i => i.IsSeen && !i.IsTouched) };
    }

    static SiteFound AsPageItem(SiteItem item) => new(item.Id, item.Url, item.Title, item.Thumb, item.Preview, item.Time, Pages: item.Pages);

    IEnumerable<SiteFound> ListedItems() => ShowsItems ? items!.Items.Select(AsPageItem) : [];

    /// <summary>見終わった作品は、並びが動かないように、隠さずに薄くする。</summary>
    void MarkDone(IEnumerable<string> ids)
    {
        if (items is null)
            return;
        var done = ids.ToHashSet();
        foreach (var item in items.Items.Where(i => done.Contains(i.Id)))
            item.IsDone = true;
    }

    /// <summary>並べた作品を押した: 保存、待っている・保存している間なら取りやめ。</summary>
    void PressListed(SiteItem item)
    {
        var now = Environment.TickCount64;
        if (item.PressedAt != long.MinValue && now - item.PressedAt < PressGap)
            return;
        if (item.IsSaved && SavesAgain)
        {
            _ = SaveAsync([AsPageItem(item)]); // 手元のものと比べて聞く
            return;
        }
        if (item.IsSaved)
        {
            status($"もう保存してあります：{item.Name}");
            return;
        }
        item.PressedAt = now;
        item.IsTouched = true;
        if (item.IsBusy)
        {
            Withdraw(AsPageItem(item));
            return;
        }
        LearnAuthors(item);
        _ = SaveAsync([AsPageItem(item)]);
    }

    /// <summary>作品の作者を、頼む前に分かる分だけ記録する（作者のページのユーザーと、hitomi.la の作品の記録）。よく消す作者なら、作品のページを開かずに止められる。</summary>
    void LearnAuthors(SiteItem item)
    {
        _ = RecordAuthorsAsync([AsPageItem(item)]);
        if (item.Gallery?.Accounts is { Count: > 0 } accounts)
            store.RecordItemAccounts(source, accounts.Select(a => (item.Id, a, item.Title, (string?)UrlOf(item.Id, item.Url), item.Thumb)));
    }

    /// <summary>作品の作者（作者のページなら、そのページの作者）。分からないときと、登録した作者なら null。</summary>
    AuthorVerdict? AuthorOf(SiteItem item)
    {
        LearnAuthors(item);
        var author = store.AuthorsOf(source, item.Id, item.Url, pageRead: true).FirstOrDefault();
        if (author is not null && author.Name == author.AccountId)
        {
            if (page is { Kind: SitePageKind.Creator, Bulk: { Length: > 0 } name } && name != PageBarState.ThisUser)
                author = author with { Name = name };
            else if (source == Sources.Pawchive && item.Author is { } listed)
                author = author with { Name = listed };
        }
        return author is { IsRegistered: false } ? author : null;
    }

    void FillItemMenu(SiteItem item, ContextMenu menu)
    {
        Add(item.IsSaved ? "保存済み" : item.IsBusy ? "保存を取りやめる" : item.IsStopped ? "それでも保存する" : "保存する", () => { item.PressedAt = long.MinValue; PressListed(item); }, !item.IsSaved);
        Add("確認済みにする", () => Confirm([AsPageItem(item)]), !item.IsReviewed);
        menu.Items.Add(new Separator());
        Add("作品のページを開く", () => Navigate(item.Url));
        if (source == Sources.Pawchive && CreatorAccounts.AccountOfItem(source, item.Id, item.Url) is { } by && CreatorAccounts.FromId(source, by) is { } account)
            Add("この作者の投稿を見る", () => Navigate(account.Url));
        Add("既定のブラウザーで開く", () => CreatePages.OpenUrl(item.Url));
        Add("URL をコピー", () => status(CreatePages.Copy(item.Url) ? "URL をコピーしました。" : "URL をコピーできませんでした。"));
        if (store.StopsOftenDeleted && AuthorOf(item) is { } author)
        {
            menu.Items.Add(new Separator());
            var label = (author with { Name = author.Name.Length > 24 && author.Name != author.AccountId ? author.Name.Cut(24) + "…" : author.Name }).Label.Replace("_", "__");
            Add(label + (author.Stops ? "の作品を止めない" : "の作品は保存しない"), () => ChooseAuthor(author, !author.Stops));
        }

        void Add(string text, Action act, bool isEnabled = true)
        {
            var entry = new MenuItem { Header = text, IsEnabled = isEnabled };
            entry.Click += (_, _) => act();
            menu.Items.Add(entry);
        }
    }

    /// <summary>この作者の作品を保存しない（止めない）と決める。止めないと決めたら、止めていたものを保存する。</summary>
    void ChooseAuthor(AuthorVerdict author, bool stop)
    {
        var started = downloads.SetAuthorRule(author, stop);
        status(stop ? $"{author.Label}の作品は、これから保存しません（設定の「集める」で戻せます）。" : AllowedText(author, started));
    }

    /// <summary>「この作者は止めない」と決めたときの知らせ。</summary>
    internal static string AllowedText(AuthorVerdict? author, int started) =>
        (author is null ? "" : $"{author.Label}の作品は、これから止めずに保存します。") + (started > 0 ? $"止めていた {started}件の保存を予約しました。" : "");

    /// <summary>絵のファイル。保存した作品の控えがあればそれを、なければサイトで見えている絵を取ってくる。</summary>
    async Task<string?> FetchPictureAsync(SiteItem item, bool again)
    {
        var saved = downloads.Thumbs.PathFor(source, item.Id);
        if (!again && File.Exists(saved))
            return saved;
        if (again)
            downloads.Thumbs.Browsing.Forget(source, item.Id);
        return await downloads.Thumbs.Browsing.FetchAsync(source, item.Id, item.Thumb, RefererOf(item));
    }

    string RefererOf(SiteItem item) => IsSiteUrl(Address) ? Address : item.Url;

    /// <summary>乗せたときに見せるページの絵の数（hitomi.la）。</summary>
    const int HoverPages = 6;

    const string HitomiReferer = "https://hitomi.la/";

    /// <summary>hitomi.la の作品の記録（ページ数・作者・表紙の形）。読めなければ null。e-hentai の一覧はローマ字の題名なので、題名も hitomi.la のものにする。</summary>
    async Task<HitomiGallery?> FetchGalleryAsync(SiteItem item, CancellationToken ct) =>
        await downloads.ReadHitomiAsync(item.Id, item.Thumb, ct) is { } gallery ? site == Sources.EHentai ? gallery : gallery with { Title = null } : null;

    /// <summary>hitomi.la の作品の中から、何ページかの小さい絵を取ってくる。</summary>
    async IAsyncEnumerable<(string Path, string Label)> FetchPagesAsync(SiteItem item, [EnumeratorCancellation] CancellationToken ct)
    {
        // 並べたときに読んであれば、もう一度は取りに行かない
        if ((item.Gallery ?? await FetchGalleryAsync(item, ct)) is not { } gallery)
            yield break;
        item.Learn(gallery);
        var pages = gallery.Pages;
        foreach (var page in HitomiPages.Pick(pages.Count, HoverPages))
        {
            ct.ThrowIfCancellationRequested();
            if (await downloads.Thumbs.Browsing.FetchAsync(source, $"{item.Id}-p{page + 1}", HitomiPages.ThumbUrl(pages[page], item.Thumb), HitomiReferer) is { } path)
                yield return (path, $"{page + 1} / {pages.Count}");
        }
    }

    /// <summary>見本の画面: 架空の作品を並べる。</summary>
    internal void ShowDemoItems(IReadOnlyList<SiteFound> found)
    {
        items?.Show(found, made => SetStates(made));
        UpdateItems();
    }
}
