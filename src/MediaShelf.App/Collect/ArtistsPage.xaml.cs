using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Collect.Ui;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MediaShelf.App.Collect;

/// <summary>
/// アーティストの画面（MediaPick の統合の段階4。2026-11-11）。左の一覧の「作者別」で出す。
/// 左に作者の一覧（探す・お気に入り・新着あり・未登録で絞り込み、下にまだ登録していない @tmp の作者）、右に選んだ作者の詳しい欄
/// （アカウントごとの「サイトで開く」「全部保存」、メディア別（手元の作者のフォルダー）・サイトの作品のタブ）。
/// 作者は、集めるに登録した作者（collect.db）と、ライブラリの「作者^名前」のフォルダーを、名前でつないだもの（<see cref="ArtistLinks"/>）。
/// MediaPick の作者の画面でできたこと（登録・編集・削除・お気に入り・確認済み・名前で探す・アイコンの取り直し・X の再読み込み・
/// 全部保存・作品の一覧・並べ方と確かめる作業の絞り込み）は、すべてここでできる。
/// </summary>
public partial class ArtistsPage : UserControl
{
    /// <summary>一覧の 1 行（集めるの作者・フォルダーだけの作者）。</summary>
    public sealed class ArtistRow(Artist artist, AuthorItem? local) : CreatorFace(artist.Creator ?? Placeholder(artist.Name))
    {
        public Artist Artist { get; } = artist;
        public AuthorItem? Local { get; } = local;
        public string Key => Artist.Key;
        public string Name => Artist.Name;
        /// <summary>集めるに登録した作者（フォルダーだけの作者は null）。</summary>
        public CreatorSummary? Data => Artist.Creator;
        public bool IsRegistered => Data is not null;
        public int LocalCount => Local?.Count ?? 0;
        public int NewCount => Data is { } c ? Math.Max(0, c.KnownCount - c.SavedCount) : 0;
        public Visibility FavoriteVisibility => Data?.Favorite == true ? Visibility.Visible : Visibility.Collapsed;
        public Visibility NewVisibility => NewCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>2026-11-13 ユーザー指摘「作者一覧の+3は修正してください」: 「+3」では何の数か分からなかったので、「未保存 3」と書く。</summary>
        public string NewText => $"未保存 {NewCount:N0}";

        public string SubText
        {
            get
            {
                var parts = new List<string>();
                if (Data is null)
                    parts.Add("未登録");
                else if (Data.Kind is { Length: > 0 } kind)
                    parts.Add(kind);
                if (Local is { } l)
                    parts.Add($"{string.Join("・", l.MediaLabels.Take(2))}{(l.MediaLabels.Count > 2 ? "…" : "")} · {l.Count:N0} 件");
                else if (Data is { } c)
                    parts.Add(c.Accounts.Count == 0 ? "アカウントなし" : string.Join("・", c.Accounts.Select(a => CreatorAccounts.SiteName(a.Source)).Distinct()));
                return string.Join("　", parts);
            }
        }

        static CreatorSummary Placeholder(string name) => new(0, name, null, null, false, [], [], 0, 0, DateTimeOffset.MinValue);
    }

    public sealed class AccountRow(AccountRef a) : INotifyPropertyChanged
    {
        public AccountRef Data { get; } = a;
        public string Site => Data.Source == Sources.Web && Uri.TryCreate(Data.Url, UriKind.Absolute, out var u) ? u.Host.Replace("www.", "") : CreatorAccounts.SiteName(Data.Source);
        public string Url => Data.Url;
        public string AccountText => Data.Source == Sources.Web ? "" : Data.AccountId;
        ImageSource? siteIcon;
        public ImageSource? SiteIcon
        {
            get => siteIcon;
            set { siteIcon = value; PropertyChanged?.Invoke(this, new(nameof(SiteIcon))); PropertyChanged?.Invoke(this, new(nameof(GlobeVisibility))); }
        }
        public Visibility GlobeVisibility => siteIcon is null ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool CanCollect => BulkCollect.IsUserUrl(Data.Source, Data.Url);
        public Visibility BulkVisibility => CanCollect ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ReloadVisibility => Data.Source == Sources.X ? Visibility.Visible : Visibility.Collapsed;
    }

    const string AllTags = "すべてのタグ";

    readonly ShellViewModel shell;
    readonly Store store;
    readonly Action<string> status;
    readonly Action<string> openUrl;
    readonly Action<string, string, string> bulk;
    readonly CreatorAutoFill avatars;
    readonly SiteIconLoader siteIcons;
    readonly CreatorWorksMover mover;
    List<ArtistRow> all = [];
    bool loading;
    bool dirty = true;

    /// <param name="openUrl">URL を集めるの画面で開く（対応サイトはそのサイトの画面、ほかは「URL から保存」）。</param>
    /// <param name="bulk">サイトの画面の「全部保存」を呼ぶ（提供元・作者ページの URL・名前）。</param>
    public ArtistsPage(ShellViewModel shell, Store store, Action<string> status, Action<string> openUrl,
        Action<string, string, string> bulk, CreatorAutoFill avatars, SiteIconLoader siteIcons, CreatorWorksMover mover)
    {
        InitializeComponent();
        this.shell = shell;
        this.store = store;
        this.status = status;
        this.openUrl = openUrl;
        this.bulk = bulk;
        this.avatars = avatars;
        this.siteIcons = siteIcons;
        this.mover = mover;
        // 作品を移したら詳しい欄を出し直す（手元の作者の索引を裏で作り直しているときは、できたら AuthorsRebuilt で読み直すので、ここでは待たない）
        mover.Moved += id => { if (IsVisible && Selected?.Data?.Id == id && !shell.IsBuildingAuthors) ShowDetail(); };
        loading = true;
        SelectByTag(OrderBox, store.GetSetting(SettingKeys.CreatorSort) ?? nameof(CreatorSort.Name));
        SelectByTag(ReviewBox, store.GetSetting(SettingKeys.CreatorReview) ?? nameof(CreatorReviewFilter.All));
        loading = false;
        UpdatePills();
        // 作品を読み直したら（走査・保存したものの取り込み）、手元の作品の数を読み直す
        shell.AuthorsRebuilt += (_, _) => { if (IsVisible) ReloadInBackground(); else dirty = true; };
        // 開くたびに読み直す（サイトの画面で見つけた作品の新着の数など）。手元の作者の索引は ShellViewModel が使い回すので軽い
        IsVisibleChanged += (_, e) => { if (e.NewValue is false) dirty = true; else if (dirty) ReloadInBackground(); };
    }

    /// <summary>読み直しの番号（裏で読んでいるあいだに次の読み直しが始まったら、前の結果は使わない）。</summary>
    int reloadVersion;

    /// <summary>
    /// 一覧を読み直す（作者のカードを作り直したとき・画面に出たとき）。2026-11-20 フリーズ対策 #2（仕様書 11.7）: 集めるの作者とタグ（collect.db）は
    /// 裏で読んでから一覧を作る。前は画面のスレッドで読んでいて、作者別を開くと止まっていた（記録 2026-11-20 18:59 の 0.95 秒）。
    /// </summary>
    async void ReloadInBackground() => await ReloadInBackgroundAsync(); // 例外は今までどおり画面のスレッドに出す

    async Task ReloadInBackgroundAsync()
    {
        if (SynchronizationContext.Current is not System.Windows.Threading.DispatcherSynchronizationContext)
        {
            Reload(); // テスト（画面のスレッドでない。xUnit は自分の SynchronizationContext を置く）: その場で読む
            return;
        }
        var version = ++reloadVersion;
        dirty = false;
        var (creators, tags) = await Task.Run(() => (store.GetCreators(), store.GetCreatorTags()));
        // 手元の作者の索引を裏で作っていれば（作者別を開いた・作品が変わった）、できるまで待ってから一覧を作る
        // （詳しい欄のメディアが、画面のスレッドで索引を待たないように）。できたら AuthorsRebuilt でまた読み直すので、そのときはこちらはやめる
        while (shell.IsBuildingAuthors && version == reloadVersion)
            await shell.WhenAuthorsBuilt();
        if (version != reloadVersion)
            return;
        if (!shell.IsArtistsPage)
        {
            dirty = true; // 待っているあいだにほかの画面へ移った: 次に出たときに読み直す
            return;
        }
        Reload(null, creators, tags);
    }

    static void SelectByTag(ComboBox box, string tag) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == tag) ?? box.Items[0];

    static T TagOf<T>(ComboBox box) where T : struct, Enum =>
        box.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<T>(tag, out var value) ? value : default;

    ArtistRow? Selected => ArtistList.SelectedItem as ArtistRow ?? tmpSelected;

    /// <summary>
    /// 下の「未登録の作者」（@tmp名前）で選んだ作者（2026-11-12 ユーザー希望「未登録の作者をタップしたらその人の作品が見れるようにしてほしい。でないとどんな人か分からない」）。
    /// 一覧の行を選ぶと外す。キーは ShellViewModel.TmpAuthorKey で、手元の作品は作者のフォルダーと同じく詳しい欄のメディアのカードに出す。
    /// </summary>
    ArtistRow? tmpSelected;

    /// <summary>選んでいる作者が、まだ登録していない @tmp の作者か。</summary>
    bool SelectedIsTmp => Selected is { } row && ShellViewModel.IsTmpAuthorKey(row.Key);

    /// <summary>下の「未登録の作者」から名前で選ぶ（画面の書き出し・テスト用）。いなければ false。</summary>
    public bool SelectTmpAuthor(string name)
    {
        if (TmpList.ItemsSource is not IEnumerable<TmpAuthor> list || list.FirstOrDefault(t => t.Name == name) is not { } tmp)
            return false;
        TmpList.SelectedItem = tmp;
        return Selected?.Name == name;
    }

    /// <summary>詳しい欄に出しているメディアのカード（テスト用）。</summary>
    public IReadOnlyList<ArtistMediaFolder> DetailMedia => MediaList.ItemsSource as IReadOnlyList<ArtistMediaFolder> ?? [];

    void OnTmpSelected(object sender, SelectionChangedEventArgs e)
    {
        if (loading || TmpList.SelectedItem is not TmpAuthor tmp)
            return;
        tmpSelected = new ArtistRow(new Artist(ShellViewModel.TmpAuthorKey(tmp.Name), tmp.Name, null, null), null);
        if (ArtistList.SelectedItem is not null)
        {
            loading = true;
            ArtistList.SelectedItem = null;
            loading = false;
        }
        DetailScroll.ScrollToTop();
        ShowDetail();
        // どんな人か見たくて押すので、メディアが 1 つだけならカードを飛ばして作品をすぐ並べる
        if (DetailMedia is [{ } only])
            ShowMediaWorks(only.Label);
    }

    /// <summary>一覧を読み直す（選んでいた作者はそのまま）。</summary>
    public void Reload(string? select = null)
    {
        ++reloadVersion; // 裏で読んでいる読み直しの結果は使わない（こちらが新しい）
        Reload(select, store.GetCreators(), store.GetCreatorTags());
    }

    /// <summary>読んだ集めるの作者（creators）とタグ（creatorTags）で一覧を作り直す。</summary>
    void Reload(string? select, List<CreatorSummary> creators, List<string> creatorTags)
    {
        UiActivity.Mark("ArtistsPage.Reload"); // 2026-11-20 フリーズ対策の見張り（作者の一覧を作り直す。#2）
        dirty = false;
        loading = true;
        try
        {
            select ??= Selected?.Key;
            var local = shell.AuthorItems.ToDictionary(a => a.Key, StringComparer.Ordinal);
            all = ArtistLinks.Merge(creators, local.Values.Select(a => a.Name))
                .Select(a => new ArtistRow(a, local.GetValueOrDefault(a.Key)))
                .ToList();
            foreach (var row in all.Where(r => r.IsRegistered))
                avatars.Apply(row);
            var tag = TagBox.SelectedItem as string;
            var tags = new List<string> { AllTags };
            tags.AddRange(creatorTags);
            TagBox.ItemsSource = tags;
            TagBox.SelectedItem = tag != null && tags.Contains(tag) ? tag : AllTags;
            ShowAll.Content = $"すべて {all.Count:N0}";
            ShowFavorite.Content = $"お気に入り {all.Count(r => r.Data?.Favorite == true):N0}";
            ShowNew.Content = $"新着 {all.Count(r => r.NewCount > 0):N0}";
            ShowFolderOnly.Content = $"未登録 {all.Count(r => !r.IsRegistered):N0}";
        }
        finally { loading = false; }
        var tmp = shell.TmpAuthors(creators.Select(c => c.Name).Concat(all.Select(a => a.Name)));
        loading = true;
        TmpList.ItemsSource = tmp;
        // 選んでいた未登録の作者がまだいれば選んだままにする（登録したら一覧の行の方を選ぶ）
        TmpList.SelectedItem = tmpSelected is { } current ? tmp.FirstOrDefault(t => ShellViewModel.TmpAuthorKey(t.Name) == current.Key) : null;
        if (TmpList.SelectedItem is null)
            tmpSelected = null;
        loading = false;
        _tmpCount = tmp.Count;
        UpdateTmpHeader();
        TmpArea.Visibility = tmp.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyFilter(select);
    }

    void ApplyFilter(string? select = null)
    {
        UiActivity.Mark("ArtistsPage.ApplyFilter"); // 2026-11-20 フリーズ対策の見張り（#2）
        select ??= Selected?.Key;
        var text = SearchBox.Text.Trim();
        var tag = TagBox.SelectedItem as string is { } t && t != AllTags ? t : null;
        var age = AgeBox.SelectedIndex; // 0: すべて、1: 全年齢だけ、2: R-18 だけ
        var review = TagOf<CreatorReviewFilter>(ReviewBox);
        var registered = all.Where(r => r.IsRegistered).ToList();
        var same = review == CreatorReviewFilter.MaybeSame ? CreatorReview.SameGroups(registered.Select(r => r.Data!).ToList()) : null;
        var rows = all.Where(r =>
            (ShowFavorite.IsChecked != true || r.Data?.Favorite == true)
            && (ShowNew.IsChecked != true || r.NewCount > 0)
            && (ShowFolderOnly.IsChecked != true || !r.IsRegistered)
            && (age == 0 || (r.Data is { } c && (age == 1 ? !c.Adult : c.Adult)))
            && (tag is null || r.Data?.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) == true)
            && (text.Length == 0 || Matches(r, text))
            && (review == CreatorReviewFilter.All || r.Data is { } d && review switch
            {
                CreatorReviewFilter.Unchecked => !d.Checked,
                CreatorReviewFilter.Checked => d.Checked,
                CreatorReviewFilter.NoAvatar => !avatars.HasAvatar(d.Id), // アイコンは裏で読むので、ファイルがあるかで見る
                CreatorReviewFilter.FewAccounts => d.Accounts.Count <= 1,
                CreatorReviewFilter.MaybeSame => same!.ContainsKey(d.Id),
                _ => true,
            })).ToList();
        rows = Sort(rows, TagOf<CreatorSort>(OrderBox));
        if (same != null)
            rows = rows.OrderBy(r => same[r.Data!.Id]).ToList();
        ArtistList.ItemsSource = rows;
        // 2026-11-13: 人数はほかの画面と同じく題名の横に出す
        shell.ArtistsCountText = rows.Count == all.Count ? $"{all.Count:N0} 人" : $"{all.Count:N0} 人（表示 {rows.Count:N0} 人）";
        ArtistList.SelectedItem = rows.FirstOrDefault(r => r.Key == select) ?? (Selected is null ? rows.FirstOrDefault() : null);
        ListEmpty.Text = all.Count == 0
            ? "作者がいません。\n右上の ＋ か、サイトの作者ページで「作者に登録」を押してください。ライブラリの「作者^名前」のフォルダーも、ここに出ます。"
            : "条件に合う作者がいません。";
        ListEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowDetail();
    }

    /// <summary>
    /// 並べ方。名前順はフォルダーだけの作者も混ぜて並べる。ほかの並べ方は、登録した作者を集めるの記録で並べ、
    /// そのあとにフォルダーだけの作者（手元の作品の多い順）を並べる。
    /// </summary>
    static List<ArtistRow> Sort(List<ArtistRow> rows, CreatorSort sort)
    {
        if (sort == CreatorSort.Name)
            return rows.OrderByDescending(r => r.Data?.Favorite == true).ThenBy(r => r.Name, NaturalStringComparer.Instance).ToList();
        var byId = rows.Where(r => r.IsRegistered).ToDictionary(r => r.Data!.Id);
        return CreatorReview.Sort(byId.Values.Select(r => r.Data!), sort).Select(c => byId[c.Id])
            .Concat(rows.Where(r => !r.IsRegistered).OrderByDescending(r => r.LocalCount).ThenBy(r => r.Name, NaturalStringComparer.Instance))
            .ToList();
    }

    static bool Matches(ArtistRow r, string text) =>
        r.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
        || AuthorFolders.Key(r.Name).Contains(AuthorFolders.Key(text), StringComparison.Ordinal)
        || r.Data is { } c && ((c.Kind?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
            || (c.Memo?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
            || c.Tags.Any(t => t.Contains(text.TrimStart('#'), StringComparison.OrdinalIgnoreCase))
            || c.Accounts.Any(a => a.Url.Contains(text, StringComparison.OrdinalIgnoreCase)));

    // ───────────── 詳しい欄 ─────────────

    void ShowDetail()
    {
        if (Selected is not { } row)
        {
            DetailScroll.Visibility = Visibility.Collapsed;
            NoSelection.Visibility = Visibility.Visible;
            return;
        }
        DetailScroll.Visibility = Visibility.Visible;
        NoSelection.Visibility = Visibility.Collapsed;
        var c = row.Data;
        var registered = c is not null;
        DetailFace.DataContext = row;
        NameText.Text = row.Name;
        KindText.Text = c?.Kind ?? "";
        TagList.ItemsSource = c?.Tags ?? [];
        TagList.Visibility = c is { Tags.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        MemoText.Text = c?.Memo ?? "";
        MemoText.Visibility = c?.Memo is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        AdultBadge.Visibility = c?.Adult == true ? Visibility.Visible : Visibility.Collapsed;
        UncheckedBadge.Visibility = c is { Checked: false } ? Visibility.Visible : Visibility.Collapsed;
        FolderOnlyBadge.Visibility = registered ? Visibility.Collapsed : Visibility.Visible;
        FavoriteButton.Visibility = registered ? Visibility.Visible : Visibility.Collapsed;
        FavoriteButton.Icon = new SymbolIcon(c?.Favorite == true ? SymbolRegular.StarFilled24 : SymbolRegular.Star24)
        {
            Foreground = c?.Favorite == true ? (Brush)FindResource("Star") : (Brush)FindResource("TextFillColorSecondaryBrush"),
        };
        FavoriteButton.ToolTip = c?.Favorite == true ? "お気に入りから外す" : "お気に入りにする";
        RegisterButton.Visibility = registered ? Visibility.Collapsed : Visibility.Visible;
        foreach (var b in new UIElement[] { CheckButton, EditButton, DeleteButton, AddAccountButton })
            b.Visibility = registered ? Visibility.Visible : Visibility.Collapsed;
        if (c is not null)
        {
            CheckButton.Content = c.Checked ? "確認済み" : "確認済みにする";
            CheckButton.Icon = new SymbolIcon(SymbolRegular.Checkmark24);
            CheckButton.Appearance = c.Checked ? ControlAppearance.Secondary : ControlAppearance.Primary;
            CheckButton.ToolTip = c.Checked ? "確認済みを外す" : "登録内容を確かめたら押す（「未確認だけ」の一覧から外れる）";
        }
        DetailFace.ToolTip = registered ? "アイコンを取り直す（アカウントのページからもう一度探す）" : null;
        DetailFace.Cursor = registered ? Cursors.Hand : Cursors.Arrow;

        // 手元の作品（作者のフォルダー）。同じ作者を出し直すとき（一覧の読み直し・ビューアから戻った）は、開いていたメディアの中のまま
        // （2026-11-13 ユーザー指摘「ビュワーから戻った時にアーティストのメディア別じゃなくてアーティストページまで戻っちゃう」
        // 「たまに勝手にメディアからアーティストに戻っちゃう」）
        var keep = openMedia is { } open && detailKey == row.Key ? (Label: open, Shown: mediaWorksShown.Count, Offset: DetailScroll.VerticalOffset) : default;
        CloseMediaWorks();
        detailKey = row.Key;
        var media = shell.AuthorMedia(row.Key);
        MediaList.ItemsSource = media;
        LocalCount.Text = media.Sum(m => m.Count).ToString("N0");
        LocalSize.Text = FormatSize(media.Sum(m => m.Bytes));
        MediaHeader.Text = $"メディア（{media.Count}）"; // 左の一覧の「メディア別」と同じ名前にしない（2026-11-12）
        MediaEmpty.Text = SelectedIsTmp
            ? "この作者の作品は、ライブラリにまだ読み込まれていません（新着の整理のフォルダーを走査すると出ます）。"
            : "ライブラリに、この作者のフォルダー（作者^名前）はまだありません。集めるで保存すると、保存先の「作者^名前」のフォルダーに入ります。";
        MediaEmpty.Visibility = media.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var b in new UIElement[] { OpenAllButton, RevealButton, RescanButton })
            b.Visibility = media.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (SelectedIsTmp)
            OpenAllButton.Visibility = Visibility.Collapsed; // ギャラリー（作者別 › 名前）は作者^名前のフォルダーの作品だけ

        // アカウント
        var accounts = (c?.Accounts ?? []).Select(a => new AccountRow(a)).ToList();
        foreach (var a in accounts)
            siteIcons.Load(a.Data, image => a.SiteIcon = image);
        AccountList.ItemsSource = accounts;
        AccountsHeader.Text = accounts.Count == 0 ? "アカウント" : $"アカウント（{accounts.Count}）";
        NoAccounts.Text = registered
            ? "アカウントが登録されていません。「アカウントを足す」から作者のページの URL を足してください。"
            : "まだ作者に登録していません。「作者に登録」を押すと、X・pixiv などのアカウントを足して、サイトで開く・全部保存ができます。";
        NoAccounts.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        // サイトの作品
        NewStat.Visibility = registered ? Visibility.Visible : Visibility.Collapsed;
        NewCount.Text = row.NewCount.ToString("N0");

        if (keep.Label is { } label && media.Any(m => m.Label == label))
        {
            ShowMediaWorks(label, toTop: false);
            while (mediaWorksShown.Count < keep.Shown && mediaWorksShown.Count < mediaWorksAll.Count)
                ShowMoreMediaWorks();
            var offset = keep.Offset;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => DetailScroll.ScrollToVerticalOffset(offset));
        }
    }

    /// <summary>詳しい欄に出している作者（同じ作者の出し直しか、ほかの作者を選んだかを見分ける）。</summary>
    string? detailKey;

    static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 40 => $"{bytes / (double)(1L << 40):0.0} TB",
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} MB",
        > 0 => $"{Math.Max(1, bytes / 1024):0} KB",
        _ => "0",
    };

    // ───────────── 一覧の操作 ─────────────

    void OnSearchChanged(object sender, TextChangedEventArgs e) => OnFilterChanged(sender, e);

    void OnFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdatePills();
        OnFilterChanged(sender, e);
    }

    // ───────────── 上の段のボタン（2026-11-13 ユーザー希望「プルダウンメニューももっといい感じにしてください」）─────────────
    // 並べ方・年齢区分・タグ・作者の絞り込みは、一覧の画面の「年齢区分」と同じ丸いボタン。押すと暗いメニューで選ぶ。値は隠した ComboBox が持つ。

    (System.Windows.Controls.Button Pill, ComboBox Box, string? DefaultLabel)[] Pills => [(OrderPill, OrderBox, null), (AgePill, AgeBox, "年齢区分"), (TagPill, TagBox, null), (ReviewPill, ReviewBox, null)];

    static string ItemText(object? item) => item is ComboBoxItem { Content: var content } ? content?.ToString() ?? "" : item?.ToString() ?? "";

    /// <summary>ボタンの文字を選んだ値にし、絞り込んでいれば（最初の項目以外）青くする。</summary>
    void UpdatePills()
    {
        foreach (var (pill, box, defaultLabel) in Pills)
        {
            if (box is null || pill?.Content is not StackPanel { Children: [TextBlock label, ..] }) // 画面を作っている途中（まだない）
                continue;
            var index = Math.Max(box.SelectedIndex, 0);
            label.Text = index == 0 && defaultLabel is not null ? defaultLabel : ItemText(box.SelectedItem ?? (box.Items.Count > 0 ? box.Items[0] : null));
            pill.Tag = pill != OrderPill && index > 0; // 並べ方は絞り込みではないので青くしない
        }
    }

    void OnPillClick(object sender, RoutedEventArgs e)
    {
        if (Pills.FirstOrDefault(p => p.Pill == sender) is not { Pill: { } pill, Box: { } box })
            return;
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu"), PlacementTarget = pill, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, VerticalOffset = 4 };
        for (var i = 0; i < box.Items.Count; i++)
        {
            var index = i;
            var source = box.Items[i];
            var item = new MenuItem { Header = ItemText(source), IsChecked = index == box.SelectedIndex, ToolTip = (source as ComboBoxItem)?.ToolTip };
            item.Click += (_, _) => box.SelectedIndex = index;
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (loading)
            return;
        if (sender == OrderBox)
            store.SetSetting(SettingKeys.CreatorSort, TagOf<CreatorSort>(OrderBox).ToString());
        if (sender == ReviewBox)
            store.SetSetting(SettingKeys.CreatorReview, TagOf<CreatorReviewFilter>(ReviewBox).ToString());
        if (IsLoaded)
            ApplyFilter();
    }

    void OnArtistSelected(object sender, SelectionChangedEventArgs e)
    {
        if (loading)
            return;
        if (ArtistList.SelectedItem is not null && tmpSelected is not null)
        {
            tmpSelected = null;
            loading = true;
            TmpList.SelectedItem = null;
            loading = false;
        }
        if (Selected?.Key != detailKey)
            DetailScroll.ScrollToTop(); // 同じ作者のまま（一覧を読み直しただけ）なら、見ていた位置のまま
        ShowDetail();
    }

    // 作者の行のダブルクリックは何もしない（2026-11-13 ユーザー希望「作者をダブルクリックしたら変な画面に行っちゃうのでやめてほしい」。
    // 前は作者別のギャラリーへ移っていた。作品は右の欄のメディアから開く）

    void OnArtistRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(ArtistList, (DependencyObject)e.OriginalSource) is not ListBoxItem { DataContext: ArtistRow row } container)
            return;
        e.Handled = true;
        ArtistList.SelectedItem = row;
        // 2026-11-13 ユーザー希望「作者別とタグ別でも出るようにしてよ」: 手元に作品のある作者は、メディア別と同じメニュー（ShellView の CardMenu。
        // お気に入り・タグ・年齢区分・入れる先などをその作者の作品にまとめて行う）。その下に、登録した作者の操作を足す
        var menu = row is { LocalCount: > 0, Local: not null } && TryFindResource("CardMenu") is ContextMenu cardMenu ? cardMenu : null;
        if (menu is not null)
        {
            container.Tag = shell; // CardMenu は PlacementTarget.Tag（ShellViewModel）の操作を使う
            menu.PlacementTarget = container;
            menu.DataContext = row.Local;
            menu.Items.Add(new Separator());
        }
        else
            menu = new ContextMenu { PlacementTarget = container, Style = (Style)FindResource("DarkContextMenu") };
        if (row.Data is { } c)
        {
            menu.Items.Add(Item("作者の登録を編集", SymbolRegular.Edit24, EditSelected));
            menu.Items.Add(Item(c.Checked ? "確認済みを外す" : "確認済みにする", SymbolRegular.Checkmark24, () => ToggleChecked(row)));
            menu.Items.Add(Item(c.Favorite ? "作者をお気に入りから外す" : "作者をお気に入りにする", SymbolRegular.Star24, () => ToggleFavorite(row)));
            menu.Items.Add(SearchMenu(row));
            menu.Items.Add(Item("アイコンを取り直す", SymbolRegular.PersonSync24, () => RefetchAvatar(row)));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("作者の登録を削除", SymbolRegular.Delete24, DeleteSelected));
        }
        else
        {
            menu.Items.Add(Item("作者に登録", SymbolRegular.PersonAdd24, () => RegisterName(row.Name)));
            menu.Items.Add(SearchMenu(row));
        }
        menu.Items.Add(GlyphItem("ほかの作者と統合…", "\uE8AB", () => MergeWith(row)));
        menu.IsOpen = true;
    }

    // ───────────── 統合（2026-11-13 ユーザー希望「アーティストを統合できるようにしたい。（アーティストの紐づけも統合。）」）─────────────

    /// <summary>
    /// ほかの作者と 1 人にまとめる。確認画面で相手と向き（矢印のボタン）を選ぶ。まとめるのは:
    /// ライブラリの「作者^名前」のフォルダー（中の作品のタグ・お気に入りなどはそのまま）、集めるの登録（アカウント・タグ・メモ）、
    /// 保存先にある保存済みの作品（作者のフォルダーへ移す）。
    /// </summary>
    async void MergeWith(ArtistRow row)
    {
        var others = all.Where(r => r != row).OrderBy(r => r.Name, NaturalStringComparer.Instance).ToList();
        if (others.Count == 0)
            return;
        // 「同じ作者かも」の絞り込みで見ていれば、同じまとまりの作者を相手の候補にする
        ArtistRow? partner = null;
        if (row.Data is { } mine && CreatorReview.SameGroups(all.Where(r => r.IsRegistered).Select(r => r.Data!).ToList()) is { } groups
            && groups.TryGetValue(mine.Id, out var group))
            partner = others.FirstOrDefault(r => r.Data is { } d && groups.TryGetValue(d.Id, out var g) && g == group);
        if (ArtistMergeDialog.Show(Window.GetWindow(this), row, others, partner, DescribeMerge) is not { } choice)
            return;
        var (from, into) = choice;
        status($"「{from.Name}」を「{into.Name}」に統合しています…");
        var plan = shell.PlanAuthorFolderMerge(from.Local?.Key, into.Local?.Key, into.Name);
        var problems = new List<string>(await shell.MergeAuthorFoldersAsync(plan));
        foreach (var step in plan)
        {
            if (step.FromFull is { } fromFull && step.IntoFull is { } intoFull)
                store.MoveAssetFolder(fromFull, intoFull); // 保存した作品の場所の記録も書き換える
        }
        long? keptId = null;
        try
        {
            if (from.Data is { } a && into.Data is { } b)
            {
                store.MergeCreators(a.Id, b.Id);
                avatars.Forget(a.Id);
                keptId = b.Id;
            }
            else if (from.Data is { } only)
            {
                store.RenameCreator(only.Id, into.Name); // 先がフォルダーだけの作者: 登録を先の名前にしてつなぐ
                keptId = only.Id;
            }
            else
                keptId = into.Data?.Id;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            problems.Add($"登録をまとめられませんでした：{ex.Message}");
        }
        if (keptId is { } id)
            mover.Request(id); // ライブラリの外の保存先にある保存済みの作品も、残る作者のフォルダーへ移す
        Reload(AuthorFolders.Key(into.Name));
        if (problems.Count == 0)
        {
            status($"「{from.Name}」を「{into.Name}」に統合しました。");
            return;
        }
        status($"「{from.Name}」を「{into.Name}」に統合しました（一部できなかったことがあります）。");
        MessageBox.Show(Window.GetWindow(this), "統合しましたが、次のことはできませんでした。\n\n" + string.Join("\n", problems.Take(20)),
            "アーティストの統合", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>画面画像用（--dialog artist-merge）: name の作者を一覧の次の作者へまとめる確認画面を作る。flip なら向きを入れ替える。</summary>
    internal Window DemoMergeDialog(string name, bool flip)
    {
        var row = all.First(r => r.Name == name);
        var others = all.Where(r => r != row).OrderBy(r => r.Name, NaturalStringComparer.Instance).ToList();
        var window = ArtistMergeDialog.Create(null, row, others, others.FirstOrDefault(), DescribeMerge, out _, out var turn);
        if (flip)
            turn();
        return window;
    }

    /// <summary>確認画面に出す、統合で行うこと。</summary>
    IReadOnlyList<string> DescribeMerge(ArtistRow from, ArtistRow into)
    {
        var lines = new List<string>();
        if (from.Data is { } a)
            lines.Add(into.Data is not null
                ? $"登録：「{from.Name}」のアカウント {a.Accounts.Count:N0} 件・タグ・メモを「{into.Name}」へ移し、「{from.Name}」の登録を消します（アカウントにつながる作品の記録も一緒に移ります）"
                : $"登録：「{from.Name}」の登録の名前を「{into.Name}」にします（アカウント {a.Accounts.Count:N0} 件はそのまま）");
        foreach (var step in shell.PlanAuthorFolderMerge(from.Local?.Key, into.Local?.Key, into.Name))
            lines.Add("フォルダー：" + step.Text + (step.RootPath is null ? "（ドライブが接続されていないので、今回はできません）" : ""));
        if (from.LocalCount > 0)
            lines.Add($"手元の作品 {from.LocalCount:N0} 件は、タグ・お気に入りなどをそのままに「{into.Name}」の作品になります");
        if (from.Data is { SavedCount: > 0 } saved)
            lines.Add($"保存先にある保存済みの作品（{saved.SavedCount:N0} 件）は、「{into.Name}」の作者のフォルダーへ移します");
        if (lines.Count == 0)
            lines.Add("まとめるものはありません（一覧から「" + from.Name + "」がなくなるだけです）");
        lines.Add("ファイルは消しません。先に同じ名前のファイル・フォルダーがあるものは、移さずに残します");
        return lines;
    }

    /// <summary>一覧の画面のメニューと同じアイコン（IconFont の字）の項目。</summary>
    MenuItem GlyphItem(string header, string glyph, Action click)
    {
        var m = new MenuItem { Header = header, Icon = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont") } };
        m.Click += (_, _) => click();
        return m;
    }

    static MenuItem Item(string header, SymbolRegular icon, Action click)
    {
        var m = new MenuItem { Header = header, Icon = new SymbolIcon(icon) };
        m.Click += (_, _) => click();
        return m;
    }

    void OnTagClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag })
            return;
        if (TagBox.Items.Contains(tag))
            TagBox.SelectedItem = tag;
        status($"タグ「{tag}」の作者を出しています。");
    }

    // ───────────── 登録・編集・削除 ─────────────

    void OnAdd(object sender, RoutedEventArgs e)
    {
        if (CreatorDialog.Add(Window.GetWindow(this), store) is { } id)
            Registered(id, "作者を登録しました。");
    }

    void OnRegisterSelected(object sender, RoutedEventArgs e)
    {
        if (Selected is { IsRegistered: false } row)
            RegisterName(row.Name);
    }

    void OnRegisterTmp(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TmpAuthor tmp)
            RegisterName(tmp.Name);
    }

    /// <summary>フォルダーだけの作者・@tmp の作者を、その名前で登録する（アカウントは登録の窓で足す）。</summary>
    void RegisterName(string name)
    {
        if (CreatorDialog.Add(Window.GetWindow(this), store, null, name) is { } id)
            Registered(id, $"「{name}」を作者に登録しました。");
    }

    void Registered(long id, string message)
    {
        var name = store.GetCreators().FirstOrDefault(c => c.Id == id)?.Name;
        ClearFilterFor(name);
        status(message);
        mover.Request(id); // 集めるで保存した作品を、作者のフォルダーへ移す
    }

    /// <summary>
    /// サイトの作者ページから登録する。登録済みのアカウントならその作者を出し、未登録なら登録の窓を出す。
    /// 登録済みで作者の画面に移ってほしいときは <paramref name="showExisting"/> が呼ばれる。
    /// </summary>
    public void RegisterFromPage(string url, string? title, Action showExisting)
    {
        if (CreatorAccounts.Parse(url) is not { } account)
        {
            status("作者のページを開いてから押してください。");
            return;
        }
        if (store.FindCreatorByAccount(account.Source, account.AccountId) is { } found)
        {
            status($"このアカウントは「{found.Name}」に登録済みです。");
            Reload();
            ClearFilterFor(found.Name);
            showExisting();
            return;
        }
        if (account.Source == Sources.Web
            && MessageBox.Show(Window.GetWindow(this), $"このページは、対応しているサイトの作者ページとして見分けられませんでした。\n\n{account.Url}\n\nこのページの URL をそのままアカウントとして登録しますか？",
                "MediaShelf - 作者に登録", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        if (CreatorDialog.Add(Window.GetWindow(this), store, account, CreatorAccounts.GuessName(title, account)) is { } id)
        {
            var name = store.GetCreators().FirstOrDefault(c => c.Id == id)?.Name;
            dirty = true;
            ClearFilterFor(name);
            status($"「{name}」を作者に登録しました。左の一覧の「作者別」で確認できます。");
            mover.Request(id);
        }
    }

    /// <summary>登録・選んだ作者が絞り込みで隠れないよう、絞り込みを外して選ぶ。</summary>
    void ClearFilterFor(string? name)
    {
        loading = true;
        SearchBox.Text = "";
        ShowAll.IsChecked = true;
        TagBox.SelectedItem = AllTags;
        AgeBox.SelectedIndex = 0;
        SelectByTag(ReviewBox, nameof(CreatorReviewFilter.All));
        loading = false;
        Reload(name is null ? null : ArtistKey(name));
        if (ArtistList.SelectedItem is { } item)
            ArtistList.ScrollIntoView(item);
    }

    /// <summary>作者の名前から、一覧の行のキー（フォルダーとつながっていればフォルダーの名前のキー）を求める。</summary>
    string ArtistKey(string name) =>
        all.FirstOrDefault(r => r.Data?.Name == name)?.Key ?? AuthorFolders.Key(name);

    void OnEdit(object sender, RoutedEventArgs e) => EditSelected();

    void EditSelected()
    {
        if (Selected is not { Data: { } c })
            return;
        if (CreatorDialog.Edit(Window.GetWindow(this), store, c) is { } id)
        {
            Reload(ArtistKey(store.GetCreators().FirstOrDefault(x => x.Id == id)?.Name ?? c.Name));
            status("作者の登録内容を保存しました。");
            mover.Request(id); // 名前やアカウントが変わったら、作品を作者のフォルダーへ移し直す
        }
    }

    void OnDelete(object sender, RoutedEventArgs e) => DeleteSelected();

    void DeleteSelected()
    {
        if (Selected is not { Data: { } c } row)
            return;
        if (MessageBox.Show(Window.GetWindow(this), $"「{c.Name}」の作者の登録を削除しますか？\n（アカウントの登録が消えます。保存した作品・作者のフォルダー・保存の記録は消えません）",
                "MediaShelf", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        store.DeleteCreator(c.Id);
        avatars.Forget(c.Id);
        Reload(row.LocalCount > 0 ? row.Key : null);
        status($"「{c.Name}」の登録を削除しました。");
    }

    void OnToggleFavorite(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
            ToggleFavorite(row);
    }

    void ToggleFavorite(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        store.SetCreatorFavorite(c.Id, !c.Favorite);
        Reload(row.Key);
    }

    void OnToggleChecked(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
            ToggleChecked(row);
    }

    /// <summary>確認済みを付け外しする。今の一覧から外れるとき（「未確認だけ」など）は、次の作者を選んで続けて確かめられるようにする。</summary>
    void ToggleChecked(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        var value = !c.Checked;
        store.SetCreatorChecked(c.Id, value);
        var rows = ArtistList.ItemsSource as List<ArtistRow> ?? [];
        var i = rows.IndexOf(row);
        var next = i >= 0 && i + 1 < rows.Count ? rows[i + 1] : i > 0 ? rows[i - 1] : null;
        var leaves = TagOf<CreatorReviewFilter>(ReviewBox) is CreatorReviewFilter.Unchecked or CreatorReviewFilter.Checked;
        Reload(leaves && next != null ? next.Key : row.Key);
        status(value ? $"「{c.Name}」を確認済みにしました。" : $"「{c.Name}」の確認済みを外しました。");
    }

    void OnRefetchAvatar(object sender, RoutedEventArgs e)
    {
        if (Selected is { IsRegistered: true } row)
            RefetchAvatar(row);
    }

    void RefetchAvatar(ArtistRow row)
    {
        if (row.Data is not { } c)
            return;
        if (c.Accounts.Count == 0)
        {
            status("アカウントが登録されていないので、アイコンを探せません。「アカウントを足す」から URL を足してください。");
            return;
        }
        avatars.Refetch(c);
        status($"「{c.Name}」のアイコンを、アカウントのページから探しています…（見つかると一覧に出ます。サイトの画面を一度開いておく必要があります）");
    }

    // ───────────── 名前で探す ─────────────

    void OnSearchClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
            return;
        var menu = new ContextMenu { PlacementTarget = SearchButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var item in SearchItems(row))
            menu.Items.Add(item);
        menu.IsOpen = true;
    }

    MenuItem SearchMenu(ArtistRow row)
    {
        var m = new MenuItem { Header = "名前で探す", Icon = new SymbolIcon(SymbolRegular.Search24) };
        foreach (var item in SearchItems(row))
            m.Items.Add(item);
        return m;
    }

    /// <summary>Google（主要なサイトにしぼる・すべて）と各サイトの検索。R-18 の作者なら成人向けのサイトも出す。</summary>
    List<object> SearchItems(ArtistRow row)
    {
        var links = CreatorSearch.Links(row.Name, row.Data?.Adult == true);
        var items = new List<object>();
        foreach (var link in links)
        {
            if (items.Count == 2 || (link.Adult && links.TakeWhile(l => l != link).All(l => !l.Adult)))
                items.Add(new Separator());
            var url = link.Url;
            items.Add(Item(link.Label, link.Label.StartsWith("Google", StringComparison.Ordinal) ? SymbolRegular.Search24 : SymbolRegular.Globe24, () =>
            {
                openUrl(url);
                status($"「{row.Name}」を {link.Label} で探しています。");
            }));
        }
        return items;
    }

    // ───────────── アカウント ─────────────

    static AccountRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as AccountRow;

    /// <summary>アカウントの札（アイコン＋▾）を押した: 札の下にメニューを開く（2026-11-13）。</summary>
    void OnAccountChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { ContextMenu: { } menu } chip)
        {
            menu.PlacementTarget = chip;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.VerticalOffset = 4;
            menu.DataContext = chip.DataContext;
            menu.IsOpen = true;
        }
    }

    void OnCopyAccountUrl(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } a)
            return;
        try
        {
            Clipboard.SetText(a.Url);
            status($"{a.Site} の URL をコピーしました。");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            status("URL をコピーできませんでした（ほかのアプリがクリップボードを使っています）。");
        }
    }

    void OnOpenAccount(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } a)
            openUrl(a.Url);
    }

    void OnBulkAccount(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { CanCollect: true } a && Selected is { Data: { } c })
            bulk(a.Data.Source, a.Url, c.Name);
    }

    /// <summary>X のアカウントの「再読み込み」。プロフィールのリンクから、まだないアカウントを足し、アイコンを取り直す（上書き）。</summary>
    async void OnReloadAccount(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } a || a.Data.Source != Sources.X || Selected is not { Data: { } c } row)
            return;
        var button = sender as UIElement;
        if (button != null)
            button.IsEnabled = false;
        try
        {
            status($"「{c.Name}」の X のプロフィールから、リンクとアイコンを読み直しています…（サイトの画面を一度開いておく必要があります）");
            var result = await avatars.ReloadX(c, a.Data);
            var parts = new List<string>
            {
                result.Added.Count > 0
                    ? $"{string.Join("・", result.Added.Select(x => CreatorAccounts.SiteName(x.Source) is "Web" ? new Uri(x.Url).Host : CreatorAccounts.SiteName(x.Source)))} のアカウントを足しました"
                    : "新しいリンクはありませんでした",
                result.Avatar ? "アイコンを取り直しました" : "アイコンは取れませんでした（いまのアイコンのまま）",
            };
            status($"「{c.Name}」：{string.Join("。", parts)}。");
            if (result.Added.Count > 0 && IsVisible)
                Reload(row.Key);
        }
        finally
        {
            if (button != null)
                button.IsEnabled = true;
        }
    }

    // ───────────── 手元の作品 ─────────────

    void OnOpenAll(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
            shell.OpenAuthorMedia(row.Key, row.Name);
    }

    void OnReveal(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
            shell.RevealAuthorFolders(row.Key, row.Name);
    }

    void OnRescan(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
            _ = shell.RescanAuthorFoldersAsync(row.Key, row.Name);
    }

    static ArtistMediaFolder? MediaOf(object sender) =>
        sender switch
        {
            FrameworkElement { DataContext: ArtistMediaFolder m } => m,
            MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: ArtistMediaFolder m } } } => m,
            _ => null,
        };

    void OnMediaClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && MediaOf(sender) is { } media)
        {
            ShowMediaWorks(media.Label);
            e.Handled = true;
        }
    }

    /// <summary>
    /// メディアのカードの右クリック: メディア別のカードと同じメニュー（ShellView の CardMenu。お気に入り・タグ・年齢区分・入れる先などを
    /// このメディアの作品にまとめて行う。2026-11-13 ユーザー指摘「タグ別とアーティスト別がまだ置き換わってない」「メディアの枠」）。
    /// </summary>
    void OnMediaRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement card || MediaOf(sender) is not { } media || Selected is not { } row
            || TryFindResource("CardMenu") is not ContextMenu menu)
            return;
        e.Handled = true;
        card.Tag = shell; // CardMenu は PlacementTarget.Tag（ShellViewModel）の操作を使う
        menu.PlacementTarget = card;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.DataContext = new AuthorMediaCard(row.Key, row.Name, media);
        menu.IsOpen = true;
    }

    // ── 詳しい欄の中の、メディアの作品（2026-11-12） ──

    string? openMedia;

    /// <summary>
    /// 欄に並べる作品は、最初はこれだけ出し、下までスクロールしたら足す
    /// （2026-11-12 ユーザー希望「最初からすべてのアイテムを読み込むのではなく、スクロールするたびに次の要素を読み込む」）。
    /// </summary>
    public const int MediaWorksPage = 60;

    /// <summary>そのメディアの作品すべて（ビューアの左の一覧もこの並び）。</summary>
    IReadOnlyList<WorkRow> mediaWorksAll = [];

    /// <summary>欄に出している作品（mediaWorksAll の先頭から）。</summary>
    readonly System.Collections.ObjectModel.ObservableCollection<WorkRow> mediaWorksShown = [];

    /// <summary>メディアのカードに入っているか（作品を並べている）。</summary>
    public bool ShowsMediaWorks => openMedia is not null;

    /// <summary>選んだ作者の、そのメディアの作品を詳しい欄の中に並べる。テストからも呼ぶ。</summary>
    public void ShowMediaWorks(string label) => ShowMediaWorks(label, toTop: true);

    void ShowMediaWorks(string label, bool toTop)
    {
        if (Selected is not { } row)
            return;
        var works = shell.AuthorMediaWorks(row.Key, label);
        openMedia = label;
        MediaWorksTitle.Text = label;
        MediaWorksCount.Text = $"{works.Count:N0} 件 · {FormatSize(works.Sum(w => w.Work.SizeBytes))}";
        mediaWorksAll = works;
        mediaWorksShown.Clear();
        MediaWorksList.ItemsSource = mediaWorksShown;
        ShowMoreMediaWorks();
        MediaList.Visibility = Visibility.Collapsed;
        MediaEmpty.Visibility = Visibility.Collapsed;
        MediaWorksPanel.Visibility = Visibility.Visible;
        OpenAllButton.Visibility = Visibility.Collapsed;
        MediaWorksGalleryButton.Visibility = SelectedIsTmp ? Visibility.Collapsed : Visibility.Visible;
        if (toTop)
            DetailScroll.ScrollToTop();
    }

    /// <summary>メディアのカードに戻る。</summary>
    public void CloseMediaWorks()
    {
        if (openMedia is null)
            return;
        openMedia = null;
        mediaWorksAll = [];
        mediaWorksShown.Clear();
        MediaWorksList.ItemsSource = null;
        MediaWorksPanel.Visibility = Visibility.Collapsed;
        MediaList.Visibility = Visibility.Visible;
        var any = MediaList.Items.Count > 0;
        MediaEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        OpenAllButton.Visibility = any && !SelectedIsTmp ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>並べている作品すべて（まだ欄に出していないものも。テスト用）。</summary>
    public IReadOnlyList<WorkRow> MediaWorks => mediaWorksAll;

    /// <summary>次の分を欄に足す。テストからも呼ぶ。</summary>
    public void ShowMoreMediaWorks()
    {
        foreach (var work in mediaWorksAll.Skip(mediaWorksShown.Count).Take(MediaWorksPage))
            mediaWorksShown.Add(work);
    }

    /// <summary>
    /// 2026-11-13: 欄が狭いと、右の数（手元の作品・容量・サイトの未保存）が場所を取り、名前・ボタン・メモが 1 文字の幅に押しつぶされていた
    /// （幅 1024 の窓でメモが縦に 1 文字ずつ並んだ）。狭いときは数を下の段に回す。
    /// </summary>
    void OnHeaderCardSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var narrow = e.NewSize.Width < 640;
        DockPanel.SetDock(StatsPanel, narrow ? Dock.Bottom : Dock.Right);
        StatsPanel.Margin = narrow ? new Thickness(0, 14, 0, 0) : new Thickness(12, 0, 0, 0);
    }

    void OnDetailScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 下の端まであと 1 画面ぶりになったら足す（足して伸びたらまた呼ばれ、画面が埋まるまで足す）
        if (openMedia is not null && mediaWorksShown.Count < mediaWorksAll.Count
            && DetailScroll.VerticalOffset + DetailScroll.ViewportHeight * 2 >= DetailScroll.ExtentHeight)
            ShowMoreMediaWorks();
    }

    void OnMediaWorksBack(object sender, RoutedEventArgs e) => CloseMediaWorks();

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // Backspace・Alt+← でメディアのカードに戻る（文字を入れているときは除く）
        if (openMedia is not null && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase
            && (e.Key == Key.Back || (e.SystemKey == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)))
        {
            CloseMediaWorks();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    void OnMediaWorksInShell(object sender, RoutedEventArgs e)
    {
        if (openMedia is { } label && Selected is { } row)
            shell.OpenAuthorMedia(row.Key, row.Name, label);
    }

    static WorkRow? MediaWorkOf(object sender) =>
        sender switch
        {
            FrameworkElement { DataContext: WorkRow w } => w,
            MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkRow w } } } => w,
            _ => null,
        };

    void OnMediaWorkClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && MediaWorkOf(sender) is { } work)
        {
            OpenMediaWork(work);
            e.Handled = true;
        }
    }

    // 右クリックは一覧の作品と同じメニュー（WorkMenu。2026-11-13 ユーザー希望「アーティストのメディアギャラリーでの右クリックメニューを合わせてほしい」）。
    // メニューは PlacementTarget.Tag（ShellViewModel）の操作を使う。「開く」だけは、ダブルクリックと同じく欄の並びで開く。
    void OnMediaWorkRightDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement card)
            card.Tag = shell;
    }

    void OnMediaWorkMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { ContextMenu: { } menu } card)
            return;
        card.Tag = shell;
        menu.Opened -= OnMediaWorkMenuOpened;
        menu.Opened += OnMediaWorkMenuOpened;
        menu.Closed -= OnMediaWorkMenuClosed;
        menu.Closed += OnMediaWorkMenuClosed;
    }

    /// <summary>開いたときの相手（閉じたときに忘れる相手。閉じるまでに欄が作り直されても、開いたときの作品で忘れる）。</summary>
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContextMenu, WorkRow> menuWorks = new();

    void OnMediaWorkMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: WorkRow work } } menu)
            return;
        // 「入れる先」・削除・タグなども、一覧で選んでいる作品ではなく、右クリックした欄の作品を相手にする（2026-12-01 ユーザー指摘）
        menuWorks.AddOrUpdate(menu, work);
        shell.PrepareWorkMenu(work);
        foreach (var item in menu.Items.OfType<MenuItem>())
            if (ReferenceEquals(item.Command, shell.OpenCommand) || ReferenceEquals(item.Tag, MediaWorkOpenMark))
            {
                item.Tag = MediaWorkOpenMark;
                item.Command = new CommunityToolkit.Mvvm.Input.RelayCommand(() => OpenMediaWork(work));
            }
    }

    /// <summary>閉じた: 項目の実行（閉じたあとに動く）が済んでから、相手を忘れる（カードのメニューと同じ）。</summary>
    void OnMediaWorkMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu || !menuWorks.TryGetValue(menu, out var work))
            return;
        menuWorks.Remove(menu);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => shell.EndCardMenu(work));
    }

    static readonly object MediaWorkOpenMark = new();

    /// <summary>欄に並べた作品を開く。ビューアの左の一覧と前後の作品は、欄と同じ並び。</summary>
    void OpenMediaWork(WorkRow work) =>
        _ = shell.OpenWorkAsync(work, MediaWorks, Selected is { } row && openMedia is { } label ? $"{row.Name} · {label}" : "");

    /// <summary>今の一覧の行（テスト用）。</summary>
    public IReadOnlyList<ArtistRow> Rows => ArtistList.ItemsSource as List<ArtistRow> ?? [];

    /// <summary>選んでいる作者（テスト用）。</summary>
    public ArtistRow? SelectedArtist => Selected;

    /// <summary>作者を選ぶ（見本の画面・テスト用）。</summary>
    public void SelectArtist(string name)
    {
        if (all.Count == 0 || dirty)
            Reload();
        ClearFilterFor(name);
    }

    /// <summary>
    /// 2026-11-27 ユーザー希望「作者別のレイアウトが大きく違うのが少し気になる。どうにかして統一できないだろうか？作者一覧をサイドバーに移してしまうとか」:
    /// 上の段（検索・並べ方・絞り込み・作者を登録）を MediaShelf の画面の検索バーの場所へ、左の作者の一覧をサイドバーの下の段へ移す。
    /// この画面には選んだ作者の詳細だけが残る（一覧の列の幅は 0 にする）。何度呼んでもよい（別の窓へ移すときも）。
    /// </summary>
    public void PlaceParts(ContentControl searchHost, ContentControl listHost)
    {
        MoveInto(TopBar, searchHost);
        TopBar.Margin = new Thickness(0);
        MoveInto(ListPane, listHost);
        ListPane.Background = Brushes.Transparent;
        ListPane.BorderThickness = new Thickness(0);
        ListPane.Padding = new Thickness(0);
        PageGrid.ColumnDefinitions[0].Width = new GridLength(0);
        PageGrid.ColumnDefinitions[1].Width = new GridLength(0);
        NoSelection.Text = "サイドバーの一覧から作者を選んでください。";
        // サイドバーは低いので、未登録の作者は見出しを押して開く（はじめは閉じる。開いても 2 行ぶん）
        if (!_tmpFoldable)
        {
            _tmpFoldable = true;
            TmpList.Visibility = Visibility.Collapsed;
            TmpList.MaxHeight = 110;
            TmpHeader.Cursor = Cursors.Hand;
            TmpHeader.ToolTip = "押すと開く・閉じる";
            TmpHeader.MouseLeftButtonUp += (_, _) =>
            {
                TmpList.Visibility = TmpList.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
                UpdateTmpHeader();
            };
            UpdateTmpHeader();
        }
    }

    private bool _tmpFoldable;
    private int _tmpCount;

    private void UpdateTmpHeader()
    {
        var mark = !_tmpFoldable ? "" : TmpList.Visibility == Visibility.Visible ? "▾ " : "▸ ";
        TmpHeader.Text = $"{mark}未登録の作者（{ShellViewModel.CollectTmpFolder}）· {_tmpCount:N0}";
    }

    private static void MoveInto(FrameworkElement element, ContentControl host)
    {
        if (ReferenceEquals(host.Content, element))
            return;
        switch (element.Parent)
        {
            case Panel panel:
                panel.Children.Remove(element);
                break;
            case ContentControl control:
                control.Content = null;
                break;
            case Decorator decorator:
                decorator.Child = null;
                break;
        }
        host.Content = element;
    }
}

