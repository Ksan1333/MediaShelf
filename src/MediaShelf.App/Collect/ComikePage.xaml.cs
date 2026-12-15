using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Collect.Ui;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MediaShelf.App.Collect;

/// <summary>日・ホールのタブ（数は絞り込みに合わせて変わる）。</summary>
public sealed partial class ComikeTab(int day, string key, string text) : ObservableObject
{
    public int Day { get; } = day;
    public string Key { get; } = key;
    public string Text { get; } = text;

    [ObservableProperty]
    public partial int Count { get; set; }
}

/// <summary>カットのカードの 1 段。</summary>
public sealed record ComikeCardRow(IReadOnlyList<ComikeEntry> Entries);

/// <summary>サークルのページ（公式カタログ・コミケラボ・pixiv など）。</summary>
public sealed record ComikeSite(string Kind, string Label, string Url, bool IsCurrent = false);

/// <summary>
/// コミケモード（2026-12-15 ユーザー希望。ツール › コミケモード）。コミケに行く前に、行きたいサークルの場所・サークルカット・作品を見て準備する画面。
/// サークルの一覧・配置図・作品はコミケラボ（非公式）の公開データ、サークルカットは公式の Web カタログを画面の中で開いて保存したもの。
/// お気に入りは、コミケラボの「お気に入り（PDF 出力）」から取り込むか、この画面で ◎○△ を付けて入れる。
/// </summary>
public partial class ComikePage : UserControl
{
    /// <summary>まだお気に入りがないときに見せる回。</summary>
    public const string DefaultEvent = "C109";

    const string Catalog = "catalog", Labo = "labo";

    /// <summary>カードの幅の目安と、絵の縦横の比（公式のサークルカットの形）。</summary>
    const double CardWidth = 148, CutRatio = 1.42;

    readonly ShellViewModel shell;
    readonly Store store;
    readonly string root;
    readonly Action<string> status;
    readonly Action<string> openInCollect;
    readonly Action<string> openArtist;
    readonly Func<ComikeFiles, ComikeThumbnails> createThumbnails;
    readonly ComikeBrowser browser;
    readonly DispatcherTimer searchTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };

    readonly IReadOnlyList<ComikeTab> days;
    readonly IReadOnlyList<ComikeTab> halls = [new(0, "", "すべて"), .. Comike.Halls.Select(h => new ComikeTab(0, h.Key, h.Name.Replace("ホール", "")))];

    ComikeEvent comike;
    ComikeFiles files;
    ComikeThumbnails thumbnails;

    IReadOnlyList<ComikeCircle> circles = [];
    Dictionary<long, ComikeCircle> byId = [];
    ILookup<string, ComikeCircle>? byPlaceText;
    readonly Dictionary<long, ComikeEntry> entries = [];
    List<ComikeEntry> favorites = [], known = [];
    List<ComikeEntry> shown = [];
    readonly Dictionary<string, ComikeMap?> maps = [];
    ComikeEntry? selected;
    string siteKind = Catalog;
    bool loading, loaded, registerBarHidden;
    int reloadVersion;

    /// <param name="root">回ごとのフォルダーを置く場所（collect\comike）。</param>
    /// <param name="environment">「集める」のブラウザの環境（ログインを一緒に使う）。</param>
    /// <param name="openInCollect">URL を「集める › サイト」で開く。</param>
    /// <param name="openArtist">作者別でその名前の作者を出す。</param>
    /// <param name="thumbnails">作品のサムネイルの取り方（見本の画面・テストでは、外へ取りに行かないものに替える）。</param>
    public ComikePage(ShellViewModel shell, Store store, string root, Action<string> status, Func<Task<CoreWebView2Environment?>> environment,
        Action<string> openInCollect, Action<string> openArtist, Func<ComikeFiles, ComikeThumbnails>? thumbnails = null)
    {
        this.shell = shell;
        this.store = store;
        this.root = root;
        this.status = status;
        this.openInCollect = openInCollect;
        this.openArtist = openArtist;
        createThumbnails = thumbnails ?? ComikeThumbnails.For;
        comike = Comike.Event(store.GetComikeEvents().FirstOrDefault() ?? DefaultEvent);
        files = new ComikeFiles(root, comike.Id);
        this.thumbnails = createThumbnails(files);
        days = DayTabsOf(comike);

        loading = true;
        InitializeComponent();
        DayTabs.ItemsSource = days;
        DayTabs.SelectedIndex = 0;
        HallTabs.ItemsSource = halls;
        HallTabs.SelectedIndex = 0;
        loading = false;

        browser = new ComikeBrowser(status, environment);
        BrowserHost.Child = browser;
        browser.PageChanged += UpdateSiteBar;
        browser.ImagePicked += image => { if (selected is { } entry) SetCut(entry.Circle, image); else status("先にサークルを選んでください。"); };
        Map.CircleClicked += entry => Select(entry);
        Map.CircleOpened += entry => { Select(entry); Map.ZoomTo(entry); };
        Map.MouseRightButtonUp += (_, e) => { if (Map.EntryAt(e.GetPosition(Map)) is { } entry) { Select(entry); OpenMenu(entry, Map); e.Handled = true; } };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); ShowCircles(); };
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.BlurStrength) or nameof(ShellViewModel.RevealOnHover))
                OnBlurChanged();
        };
        // 開くたびに読み直す（作者別で登録を変えたあとなど）
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) _ = ReloadAsync(); else SaveMemo(); };
        ShowDetail();
    }

    static IReadOnlyList<ComikeTab> DayTabsOf(ComikeEvent comike) =>
        [.. Enumerable.Range(1, Comike.DayCount).Select(d => new ComikeTab(d, "", comike.DateText(d) is { } date ? $"{ComikeEvent.DayName(d)}　{date}" : ComikeEvent.DayName(d)))];

    // ───────────── 部品の置き場所（作者別と同じ） ─────────────

    /// <summary>上の段（検索・絞り込み）を画面の検索バーの場所へ、サークルの一覧をサイドバーの下の段へ移す。</summary>
    public void PlaceParts(ContentControl searchHost, ContentControl listHost)
    {
        Move(TopBar, searchHost);
        TopBar.Margin = new Thickness(0);
        Move(ListPane, listHost);
        PageGrid.ColumnDefinitions[0].Width = PageGrid.ColumnDefinitions[1].Width = new GridLength(0);

        static void Move(FrameworkElement element, ContentControl host)
        {
            if (ReferenceEquals(host.Content, element))
                return;
            if (element.Parent is Panel panel)
                panel.Children.Remove(element);
            else if (element.Parent is ContentControl old)
                old.Content = null;
            host.Content = element;
        }
    }

    // ───────────── カードの大きさ ─────────────

    public static readonly DependencyProperty CardColumnsProperty = DependencyProperty.Register(nameof(CardColumns), typeof(int), typeof(ComikePage), new PropertyMetadata(4));

    /// <summary>カードの列の数（幅に合わせる。広い窓では列が増える）。</summary>
    public int CardColumns { get => (int)GetValue(CardColumnsProperty); private set => SetValue(CardColumnsProperty, value); }

    public static readonly DependencyProperty CardImageHeightProperty = DependencyProperty.Register(nameof(CardImageHeight), typeof(double), typeof(ComikePage), new PropertyMetadata(CardWidth * CutRatio));

    public double CardImageHeight { get => (double)GetValue(CardImageHeightProperty); private set => SetValue(CardImageHeightProperty, value); }

    public static readonly DependencyProperty RevealOnHoverProperty = DependencyProperty.Register(nameof(RevealOnHover), typeof(bool), typeof(ComikePage), new PropertyMetadata(false));

    public bool RevealOnHover { get => (bool)GetValue(RevealOnHoverProperty); private set => SetValue(RevealOnHoverProperty, value); }

    void OnCenterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(0, Center.ActualWidth - SystemParameters.VerticalScrollBarWidth);
        var columns = Math.Max(1, (int)((width + 10) / (CardWidth + 10)));
        CardImageHeight = Math.Round((width / columns - 14) * CutRatio); // カードの右の余白 10 と枠 4
        if (columns == CardColumns)
            return;
        CardColumns = columns;
        ShowCards();
    }

    /// <summary>狭い窓では詳しい欄を細くする。</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (!info.WidthChanged)
            return;
        var narrow = ActualWidth < 900;
        DetailColumn.Width = new GridLength(narrow ? 296 : ActualWidth < 1500 ? 340 : 400);
        CutFrame.Width = narrow ? 112 : 132;
        CutFrame.Height = Math.Round(CutFrame.Width * CutRatio);
    }

    // ───────────── 読み込み ─────────────

    /// <summary>お気に入り・作者・コミケラボのデータを裏で読み、画面に出す。</summary>
    public async Task ReloadAsync()
    {
        var version = ++reloadVersion;
        var (current, needCircles) = (files, circles.Count == 0);
        Loading.Text = "読み込んでいます…";
        Loading.IsActive = !loaded;
        (List<ComikeFavorite> Favorites, List<CreatorSummary> Creators, IReadOnlyList<ComikeCircle> Circles) data;
        try
        {
            data = await Run(() => (store.GetComikeFavorites(current.EventId), store.GetCreators(), needCircles && current.HasData ? current.LoadCircles() : circles));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (version == reloadVersion)
            {
                Loading.IsActive = false;
                status("コミケモードのデータを読めません：" + ex.Message);
            }
            return;
        }
        if (version != reloadVersion || !ReferenceEquals(current, files))
            return;
        Apply(data.Favorites, data.Creators, data.Circles);
        Loading.IsActive = false;
    }

    /// <summary>裏で読む（画面のスレッドでないテストでは、その場で）。</summary>
    static Task<T> Run<T>(Func<T> read) => SynchronizationContext.Current is DispatcherSynchronizationContext ? Task.Run(read) : Task.FromResult(read());

    void Apply(List<ComikeFavorite> saved, List<CreatorSummary> creators, IReadOnlyList<ComikeCircle> all)
    {
        if (!ReferenceEquals(all, circles))
        {
            circles = all;
            byId = all.ToDictionary(c => c.Id);
            byPlaceText = null;
        }
        var byCreator = creators.ToDictionary(c => c.Id);
        foreach (var entry in favorites.Concat(known))
            (entry.Priority, entry.Creator, entry.Memo) = (null, null, null);
        favorites = [];
        foreach (var favorite in saved)
        {
            var entry = EntryOf(favorite.Circle);
            (entry.Priority, entry.Memo) = (favorite.Priority, favorite.Memo);
            entry.Creator = favorite.CreatorId is { } id ? byCreator.GetValueOrDefault(id) : null;
            favorites.Add(entry);
        }
        known = [];
        foreach (var (creator, circle) in ComikeCreators.Attending(creators, circles.Count > 0 ? circles : saved.Select(f => f.Circle)))
        {
            var entry = EntryOf(circle);
            entry.Creator ??= creator;
        }
        known = [.. entries.Values.Where(e => e.IsKnown).OrderBy(e => e.Circle, ComikeCircleOrder.Instance)];
        if (!loaded)
        {
            loaded = true;
            SelectFirstDay();
            ShowCircles();
            if (selected is null && Mode == View.Cuts)
                Select(shown.FirstOrDefault()); // 右の詳しい欄を空のままにしない
        }
        else
            ShowCircles();
        ShowDetail();
        if (Mode == View.Map)
            ShowMap();
    }

    ComikeEntry EntryOf(ComikeCircle circle)
    {
        if (!entries.TryGetValue(circle.Id, out var entry))
            entries[circle.Id] = entry = new ComikeEntry(circle, LoadImage);
        return entry;
    }

    /// <summary>初めて開いたとき：開催中ならその日、ふだんはお気に入りのある最初の日。</summary>
    void SelectFirstDay()
    {
        var today = comike.Days.ToList().IndexOf(DateOnly.FromDateTime(DateTime.Today)) + 1;
        var first = today > 0 ? today : favorites.Select(f => f.Circle.Day).DefaultIfEmpty(1).Min();
        loading = true;
        DayTabs.SelectedIndex = Math.Clamp(first, 1, days.Count) - 1;
        loading = false;
    }

    // ───────────── 絞り込みと一覧 ─────────────

    enum View { Cuts, Map, Site }

    View Mode => MapMode.IsChecked == true ? View.Map : SiteMode.IsChecked == true ? View.Site : View.Cuts;

    int Day => (DayTabs.SelectedItem as ComikeTab)?.Day ?? 1;

    string Hall => (HallTabs.SelectedItem as ComikeTab)?.Key ?? "";

    IEnumerable<ComikeEntry> Source => ShowEverything.IsChecked == true ? circles.Select(EntryOf) : ShowKnown.IsChecked == true ? known : favorites;

    bool PassesMark(ComikeEntry entry)
    {
        var (must, want, maybe) = (OnlyMust.IsChecked == true, OnlyWant.IsChecked == true, OnlyMaybe.IsChecked == true);
        return !(must || want || maybe) || entry.Priority switch { ComikePriority.Must => must, ComikePriority.Want => want, ComikePriority.Maybe => maybe, _ => false };
    }

    /// <summary>絞り込みに合うサークルを、日・ホールの数と一覧・カード・配置図に出す。</summary>
    void ShowCircles()
    {
        var words = ComikeEntry.WordsOf(SearchBox.Text);
        var matched = Source.Where(e => PassesMark(e) && e.Matches(words)).ToList();
        ShowFavorites.Content = $"お気に入り {favorites.Count:N0}";
        ShowKnown.Content = $"作者別の人 {known.Count:N0}";
        ShowEverything.Content = circles.Count > 0 ? $"すべて {circles.Count:N0}" : "すべて";
        ShowEverything.IsEnabled = circles.Count > 0;
        foreach (var tab in days)
            tab.Count = matched.Count(e => e.Circle.Day == tab.Day);
        var today = matched.Where(e => e.Circle.Day == Day).ToList();
        foreach (var tab in halls)
            tab.Count = tab.Key.Length == 0 ? today.Count : today.Count(e => e.Circle.Hall == tab.Key);

        shown = Hall.Length == 0 ? today : [.. today.Where(e => e.Circle.Hall == Hall)];
        var wasLoading = loading;
        loading = true;
        CircleList.ItemsSource = shown;
        CircleList.SelectedItem = selected is not null && shown.Contains(selected) ? selected : null;
        loading = wasLoading;
        ShowCards();
        ShowEmpty();
        ShowRegisterBar();
        ShowCount();
        if (Mode == View.Map)
            ShowMap();
    }

    void ShowCards() => Cards.ItemsSource = Mode == View.Cuts ? shown.Chunk(CardColumns).Select(row => new ComikeCardRow(row)).ToList() : null;

    /// <summary>左下の数（お気に入りと、カットを保存した数）。</summary>
    void ShowCount() => shell.ComikeCountText = favorites.Count == 0 ? comike.Id
        : $"{comike.Id}　お気に入り {favorites.Count:N0}・カット {favorites.Count(f => files.HasCut(f.Circle.Id)):N0}";

    void ShowEmpty()
    {
        var mode = Mode;
        var needsMap = mode == View.Map && !files.HasData;
        var nothing = loaded && favorites.Count == 0 && circles.Count == 0;
        var none = loaded && mode == View.Cuts && shown.Count == 0;
        EmptyPane.Visibility = loaded && (nothing || needsMap || none) && mode != View.Site ? Visibility.Visible : Visibility.Collapsed;
        Cards.Visibility = mode == View.Cuts && shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MapPane.Visibility = mode == View.Map && !needsMap ? Visibility.Visible : Visibility.Collapsed;
        SitePane.Visibility = mode == View.Site ? Visibility.Visible : Visibility.Collapsed;
        SiteButtons.Visibility = mode == View.Site ? Visibility.Collapsed : Visibility.Visible; // 同じ切り替えが、開いたページの上にある
        DetailPane.Visibility = TabsRow.Visibility = FilterPanel.Visibility = nothing ? Visibility.Collapsed : Visibility.Visible;
        EmptyImport.Visibility = nothing ? Visibility.Visible : Visibility.Collapsed;
        EmptyFetch.Visibility = !nothing && needsMap ? Visibility.Visible : Visibility.Collapsed;
        EmptyLabo.Visibility = nothing ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) =
            nothing ? ("行きたいサークルを取り込みます", "コミケラボ（非公式）で入れたお気に入りの PDF を選ぶと、日とホールごとに並べ、配置図に場所を出します。")
            : needsMap ? ("配置図のデータがまだありません", "コミケラボから、配置図とサークルの一覧を取ります。1 回だけで、あとはこの PC のものを使います。")
            : SearchBox.Text.Trim().Length > 0 ? ("見つかりません", $"{ComikeEvent.DayName(Day)}に「{SearchBox.Text.Trim()}」に合うサークルはありません。ほかの日の数は上のタブに出ています。")
            : ("サークルがありません", $"{ComikeEvent.DayName(Day)}に、この絞り込みに合うサークルはありません。");
    }

    void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (loading)
            return;
        searchTimer.Stop();
        searchTimer.Start();
    }

    void OnScopeChanged(object sender, RoutedEventArgs e) => FilterChanged();

    void OnMarkFilter(object sender, RoutedEventArgs e) => FilterChanged();

    void OnDayChanged(object sender, SelectionChangedEventArgs e) => FilterChanged();

    void OnHallChanged(object sender, SelectionChangedEventArgs e) => FilterChanged();

    void FilterChanged()
    {
        if (loading || !IsInitialized)
            return;
        ShowCircles();
        if (Cards.Visibility == Visibility.Visible && shown.Count > 0)
            Cards.ScrollIntoView(Cards.Items[0]);
        // 別の日・ホールへ移ったら、右の詳しい欄も今の一覧のものにする（サイトでは、押していないのにページを開かないよう、そのまま）
        if (selected is not null && Mode != View.Site && !shown.Contains(selected))
            Select(Mode == View.Cuts ? shown.FirstOrDefault() : null);
    }

    void OnModeChanged(object sender, RoutedEventArgs e)
    {
        if (loading || !IsInitialized)
            return;
        ShowCards();
        ShowEmpty();
        switch (Mode)
        {
            case View.Map:
                ShowMap();
                break;
            case View.Site:
                OpenSite(selected);
                break;
            case View.Cuts when selected is not null:
                ScrollToCard(selected);
                break;
        }
    }

    // ───────────── 配置図 ─────────────

    /// <summary>配置図を出すホール（「すべて」のときは、選んだサークルのホールか、その日のお気に入りがいちばん多いホール）。</summary>
    string MapHall()
    {
        if (Hall.Length > 0)
            return Hall;
        if (selected?.Circle is { } circle && circle.Day == Day)
            return circle.Hall;
        return shown.GroupBy(e => e.Circle.Hall).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? Comike.Halls[0].Key;
    }

    void ShowMap()
    {
        if (!files.HasData)
            return;
        var hall = MapHall();
        if (Hall != hall)
        {
            // 1 枚の図は 1 つのホールなので、タブも合わせる
            HallTabs.SelectedItem = halls.First(h => h.Key == hall);
            return; // タブが変わると、もう一度ここに来る
        }
        if (!maps.TryGetValue(hall, out var map))
        {
            try { map = files.LoadMap(hall); }
            catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
            {
                map = null;
                status("配置図を読めません：" + ex.Message);
            }
            maps[hall] = map;
        }
        var byPlace = new Dictionary<string, ComikeEntry>(StringComparer.Ordinal);
        foreach (var circle in circles)
            if (circle.Day == Day && circle.Hall == hall)
                byPlace.TryAdd(circle.Place, EntryOf(circle));
        Map.Show(map, Day, byPlace, selected);
    }

    void OnMapZoomIn(object sender, RoutedEventArgs e) => Map.ZoomBy(1.5);

    void OnMapZoomOut(object sender, RoutedEventArgs e) => Map.ZoomBy(1 / 1.5);

    void OnMapFit(object sender, RoutedEventArgs e) => Map.FitAll();

    /// <summary>選んだサークルの場所を、配置図で大きく見せる。</summary>
    void OnShowOnMap(object sender, RoutedEventArgs e) => ShowOnMap(selected);

    void ShowOnMap(ComikeEntry? entry)
    {
        if (entry is null)
            return;
        Select(entry);
        loading = true;
        DayTabs.SelectedItem = days.First(d => d.Day == entry.Circle.Day);
        HallTabs.SelectedItem = halls.First(h => h.Key == entry.Circle.Hall);
        MapMode.IsChecked = true;
        loading = false;
        ShowCircles();
        Map.UpdateLayout(); // 隠れていた図の大きさを決めてから寄る
        Map.ZoomTo(entry);
    }

    // ───────────── 選ぶ ─────────────

    /// <summary>選んでいるサークル（テスト用）。</summary>
    internal ComikeEntry? Selected => selected;

    internal IReadOnlyList<ComikeEntry> Shown => shown;

    /// <summary>サークルを選ぶ（一覧・カード・配置図・詳しい欄で同じものを選んだ状態にする）。</summary>
    internal void Select(ComikeEntry? entry)
    {
        if (ReferenceEquals(entry, selected))
            return;
        SaveMemo();
        if (selected is not null)
            selected.IsSelected = false;
        selected = entry;
        if (entry is not null)
            entry.IsSelected = true;
        var wasLoading = loading;
        loading = true;
        CircleList.SelectedItem = entry is not null && shown.Contains(entry) ? entry : null;
        loading = wasLoading;
        if (CircleList.SelectedItem is { } item)
            CircleList.ScrollIntoView(item);
        ShowDetail();
        switch (Mode)
        {
            case View.Map:
                Map.Select(entry);
                break;
            case View.Site:
                OpenSite(entry);
                break;
            case View.Cuts when entry is not null:
                ScrollToCard(entry);
                break;
        }
    }

    void ScrollToCard(ComikeEntry entry)
    {
        if (shown.IndexOf(entry) is var index and >= 0 && Cards.Items.Count > index / CardColumns)
            Cards.ScrollIntoView(Cards.Items[index / CardColumns]);
    }

    void OnListSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!loading && CircleList.SelectedItem is ComikeEntry entry)
            Select(entry);
    }

    /// <summary>一覧のダブルクリック：配置図で場所を見る。</summary>
    void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (EntryAt(e.OriginalSource) is { } entry)
            ShowOnMap(entry);
    }

    void OnListRightClick(object sender, MouseButtonEventArgs e)
    {
        if (EntryAt(e.OriginalSource) is not { } entry)
            return;
        e.Handled = true;
        Select(entry);
        OpenMenu(entry, CircleList);
    }

    static ComikeEntry? EntryAt(object source) => (source as FrameworkElement)?.DataContext as ComikeEntry ?? (source as FrameworkContentElement)?.DataContext as ComikeEntry;

    void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        Cards.Focus();
        Select(entry);
        if (e.ClickCount == 2)
            ShowOnMap(entry);
        e.Handled = true;
    }

    void OnCardRightClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        e.Handled = true;
        Select(entry);
        OpenMenu(entry, (FrameworkElement)sender);
    }

    /// <summary>カードの一覧のキー：矢印で選ぶサークルを動かし、Enter で配置図の場所を見る。</summary>
    void OnCardsKeyDown(object sender, KeyEventArgs e)
    {
        var step = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -CardColumns, Key.Down => CardColumns, Key.Home => -shown.Count, Key.End => shown.Count, _ => 0 };
        if (e.Key == Key.Enter && selected is not null)
        {
            ShowOnMap(selected);
            e.Handled = true;
        }
        else if (step != 0 && shown.Count > 0)
        {
            var at = selected is null ? -1 : shown.IndexOf(selected);
            Select(shown[at < 0 ? 0 : Math.Clamp(at + step, 0, shown.Count - 1)]);
            e.Handled = true;
        }
    }

    /// <summary>右クリックのメニュー（カード・一覧・配置図で同じ）。</summary>
    void OpenMenu(ComikeEntry entry, FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Style = (Style)FindResource("DarkContextMenu") };
        foreach (var priority in new[] { ComikePriority.Must, ComikePriority.Want, ComikePriority.Maybe })
            menu.Items.Add(Item($"{Comike.MarkOf(priority)} {Comike.NameOf(priority)}", () => SetPriority(entry, priority), isChecked: entry.Priority == priority));
        if (entry.IsFavorite)
            menu.Items.Add(Item("お気に入りから外す", () => SetPriority(entry, null)));
        menu.Items.Add(new Separator());
        if (files.HasData)
            menu.Items.Add(Item("配置図で場所を見る", () => ShowOnMap(entry)));
        foreach (var site in SitesOf(entry))
            menu.Items.Add(Item($"{site.Label} を開く", () => OpenPage(site)));
        menu.Items.Add(new Separator());
        AddCutItems(menu, entry);
        menu.Items.Add(new Separator());
        menu.Items.Add(entry.Creator is { } creator ? Item($"作者別で「{creator.Name}」を開く", () => openArtist(creator.Name))
            : Item("作者別に登録", () => Register([entry])));
        menu.IsOpen = true;
    }

    static MenuItem Item(string header, Action action, bool isChecked = false)
    {
        var item = new MenuItem { Header = header, IsChecked = isChecked };
        item.Click += (_, _) => action();
        return item;
    }

    // ───────────── 詳しい欄 ─────────────

    void ShowDetail()
    {
        var entry = selected;
        NoSelection.Visibility = entry is null ? Visibility.Visible : Visibility.Collapsed;
        DetailScroll.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        if (entry is null)
            return;
        var circle = entry.Circle;
        DayText.Text = comike.DateText(circle.Day) is { } date ? $"{ComikeEvent.DayName(circle.Day)}　{date}" : ComikeEvent.DayName(circle.Day);
        PlaceText.Text = circle.Place;
        HallButton.Content = Comike.Halls.FirstOrDefault(h => h.Key == circle.Hall)?.Name ?? "";
        NameText.Text = circle.Name;
        AuthorText.Text = circle.Author;
        AuthorText.Visibility = circle.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GenreText.Text = string.Join("　", new[] { circle.Genre, string.Join("・", circle.Originals.Where(o => o != circle.Genre)), circle.Adult ? "R-18" : "" }.Where(t => t.Length > 0));
        ShowMark(entry);
        ShowCut(entry);
        SiteButtons.ItemsSource = SitesOf(entry);
        ArtistText.Text = entry.Creator is { } creator ? $"作者別で「{creator.Name}」を開く" : "作者別に登録";
        var blur = WorkBlur;
        Works.ItemsSource = circle.Works.Select(w => new ComikeWorkTile(w, blur, LoadTile)).ToList();
        WorksHeader.Visibility = Works.Visibility = circle.Works.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoWorks.Visibility = circle.Works.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        Menus.ItemsSource = circle.Menus.Select((url, i) => new ComikeSite("x", circle.Menus.Count > 1 ? $"X の投稿 {i + 1}" : "X の投稿を開く", url)).ToList();
        MenuPane.Visibility = circle.Menus.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MemoBox.Text = entry.Memo ?? "";
        DetailScroll.ScrollToTop();
    }

    void ShowMark(ComikeEntry entry)
    {
        (MarkMust.IsChecked, MarkWant.IsChecked, MarkMaybe.IsChecked) =
            (entry.Priority == ComikePriority.Must, entry.Priority == ComikePriority.Want, entry.Priority == ComikePriority.Maybe);
        MarkText.Text = entry.Priority is { } p ? Comike.NameOf(p) : "押すとお気に入りに入れます";
        MemoPane.Visibility = entry.IsFavorite ? Visibility.Visible : Visibility.Collapsed; // メモはお気に入りに付ける
    }

    void OnSetMark(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        ComikePriority? next = ReferenceEquals(sender, MarkMust) ? ComikePriority.Must : ReferenceEquals(sender, MarkWant) ? ComikePriority.Want : ComikePriority.Maybe;
        SetPriority(entry, next == entry.Priority ? null : next); // 付いている印をもう一度押すと外す
        ShowMark(entry);
    }

    /// <summary>行きたさを付ける（null はお気に入りから外す）。</summary>
    internal void SetPriority(ComikeEntry entry, ComikePriority? priority)
    {
        if (entry.Priority == priority)
            return;
        SaveMemo();
        if (priority is { } p)
        {
            var isNew = !entry.IsFavorite;
            store.SaveComikeFavorites(comike.Id, [(entry.Circle, p)]);
            if (isNew && entry.Creator is { } creator)
                store.SetComikeCreator(comike.Id, entry.Circle.Id, creator.Id);
            entry.Priority = p;
            if (isNew)
                favorites = [.. favorites.Append(entry).OrderBy(e => e.Circle, ComikeCircleOrder.Instance)];
            status($"「{entry.Name}」を {Comike.MarkOf(p)} {Comike.NameOf(p)} にしました。");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(entry.Memo) && MessageBox.Show(Window.GetWindow(this), $"「{entry.Name}」をお気に入りから外すと、メモも消えます。外しますか？",
                    "コミケモード", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            store.DeleteComikeFavorite(comike.Id, entry.Circle.Id);
            (entry.Priority, entry.Memo) = (null, null);
            favorites.Remove(entry);
            status($"「{entry.Name}」をお気に入りから外しました。");
        }
        if (ReferenceEquals(entry, selected))
        {
            ShowMark(entry);
            MemoBox.Text = entry.Memo ?? "";
        }
        ShowCircles();
        Map.Refresh();
    }

    void OnMemoLostFocus(object sender, KeyboardFocusChangedEventArgs e) => SaveMemo();

    void SaveMemo()
    {
        if (selected is not { IsFavorite: true } entry || MemoBox.Text.Trim() == (entry.Memo ?? ""))
            return;
        entry.Memo = MemoBox.Text.Trim();
        store.SetComikeMemo(comike.Id, entry.Circle.Id, entry.Memo);
    }

    void OnWorkClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeWorkTile { Work: var work })
            OpenPage(new(work.Site, Comike.SiteName(work.Site), work.Url));
    }

    void OnArtist(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        if (entry.Creator is { } creator)
            openArtist(creator.Name);
        else
            Register([entry]);
    }

    // ───────────── 絵 ─────────────

    /// <summary>R-18 の作品の絵のぼかし（設定の「ぼかし」に従う）。</summary>
    double WorkBlur => shell.BlurEnabled && shell.BlurFrom <= AgeRating.R18 ? shell.BlurRadius : 0;

    void OnBlurChanged()
    {
        RevealOnHover = shell.RevealOnHover;
        foreach (var entry in entries.Values.Where(e => e.HasImage && !e.IsCut))
            entry.SetImage(entry.Image, false, entry.Circle.Works.FirstOrDefault()?.Adult == true ? WorkBlur : 0);
        ShowDetail();
    }

    /// <summary>カードの絵：保存したカット、なければ最初の作品のサムネイル。</summary>
    async void LoadImage(ComikeEntry entry)
    {
        RevealOnHover = shell.RevealOnHover;
        var circle = entry.Circle;
        var path = files.CutPath(circle.Id);
        var width = (int)Math.Ceiling(220 * VisualTreeHelper.GetDpi(this).DpiScaleX);
        if (await Run(() => ComikeCuts.Load(path, width)) is { } cut)
        {
            entry.SetImage(cut, true, 0);
            Keep(entry);
            return;
        }
        if (circle.Works.FirstOrDefault() is not { } work)
            return;
        var (image, dropped) = await thumbnails.GetAsync(work);
        if (dropped)
            entry.AskAgain();
        else if (!entry.IsCut) // 待っている間にカットを保存していなければ
        {
            entry.SetImage(image, false, work.Adult ? WorkBlur : 0);
            if (image is not null)
                Keep(entry);
        }
    }

    /// <summary>絵を持っておくカードの数。「すべて」（1 日 1 万サークル）を送っても、絵がたまり続けないようにする。</summary>
    internal const int MostPictures = 300;

    readonly LinkedList<ComikeEntry> pictured = [];

    /// <summary>いちばん前に読んだ絵を手放す（また画面に出たら読み直す。今見えているものなら、すぐ読み直す）。</summary>
    void Keep(ComikeEntry entry)
    {
        pictured.AddLast(entry);
        while (pictured.Count > MostPictures)
        {
            var oldest = pictured.First!.Value;
            pictured.RemoveFirst();
            if (!pictured.Contains(oldest)) // 保存し直して、あとでもう一度読んだもの
                oldest.ForgetImage();
        }
    }

    async void LoadTile(ComikeWorkTile tile) => tile.Image = (await thumbnails.GetAsync(tile.Work)).Image;

    // ───────────── サークルカット ─────────────

    void ShowCut(ComikeEntry entry)
    {
        var image = ComikeCuts.Load(files.CutPath(entry.Circle.Id), 400);
        CutImage.Source = image;
        NoCut.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>カットを保存して、カードと詳しい欄に出す。</summary>
    internal void SetCut(ComikeCircle circle, BitmapSource image, bool quiet = false)
    {
        try
        {
            ComikeCuts.Save(files, circle.Id, image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status("サークルカットを保存できませんでした：" + ex.Message);
            return;
        }
        if (entries.TryGetValue(circle.Id, out var entry))
        {
            entry.ForgetImage();
            if (ReferenceEquals(entry, selected))
                ShowCut(entry);
        }
        ShowCount();
        if (!quiet)
            status($"「{circle.Name}」のサークルカットを保存しました。");
    }

    void OnCutClick(object sender, MouseButtonEventArgs e) => OpenCutMenu();

    void OnCutRightClick(object sender, MouseButtonEventArgs e) => OpenCutMenu();

    void OpenCutMenu()
    {
        if (selected is not { } entry)
            return;
        var menu = new ContextMenu { PlacementTarget = CutFrame, Placement = PlacementMode.MousePoint, Style = (Style)FindResource("DarkContextMenu") };
        AddCutItems(menu, entry);
        menu.IsOpen = true;
    }

    void AddCutItems(ContextMenu menu, ComikeEntry entry)
    {
        var has = files.HasCut(entry.Circle.Id);
        menu.Items.Add(Item("公式カタログを開いてカットを保存", () => OpenPage(SitesOf(entry)[0])));
        menu.Items.Add(Item("カットに使う画像を選ぶ…", () => PickCut(entry)));
        menu.Items.Add(Item("コピーした画像をカットにする", () =>
        {
            if (ComikeCuts.FromClipboard() is { } image)
                SetCut(entry.Circle, image);
            else
                status("クリップボードに画像がありません。");
        }));
        if (has)
            menu.Items.Add(Item("保存したカットを消す", () =>
            {
                try { File.Delete(files.CutPath(entry.Circle.Id)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { status("カットを消せませんでした：" + ex.Message); return; }
                entry.ForgetImage();
                if (ReferenceEquals(entry, selected))
                    ShowCut(entry);
                ShowCount();
            }));
    }

    void PickCut(ComikeEntry entry)
    {
        var dialog = new OpenFileDialog { Title = $"「{entry.Name}」のサークルカットに使う画像", Filter = "画像|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|すべてのファイル|*.*" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        if (ComikeCuts.FromFile(dialog.FileName) is { } image)
            SetCut(entry.Circle, image);
        else
            status("この画像は読めませんでした。");
    }

    /// <summary>PDF を落とすとお気に入りの取り込み、画像を落とすと選んでいるサークルのカット。</summary>
    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Dropped(e) is { } files && (files.Any(IsPdf) || selected is not null) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (Dropped(e) is not { } dropped)
            return;
        e.Handled = true;
        if (dropped.Where(IsPdf).ToList() is { Count: > 0 } pdfs)
            _ = ImportAsync(pdfs);
        else if (selected is { } entry && ComikeCuts.FromFile(dropped[0]) is { } image)
            SetCut(entry.Circle, image);
        else
            status("コミケラボのお気に入りの PDF か、サークルカットの画像を落としてください。");
    }

    static string[]? Dropped(DragEventArgs e) => e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files ? files : null;

    static bool IsPdf(string path) => path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    // ───────────── サイト ─────────────

    /// <summary>そのサークルのページ（公式カタログ・コミケラボはいつもある。ほかは分かるものだけ）。</summary>
    List<ComikeSite> SitesOf(ComikeEntry entry) => SitesOf(comike.Id, entry.Circle);

    /// <summary>スマホから見る画面（MediaShelf Go）にも同じ並びで出す。</summary>
    internal static List<ComikeSite> SitesOf(string eventId, ComikeCircle c) =>
    [
        .. new ComikeSite[]
        {
            new(Catalog, "公式カタログ", Comike.CatalogPage(c.Id)),
            new(Labo, "コミケラボ", Comike.CirclePage(eventId, c.Id)),
            new(Sources.Pixiv, "pixiv", c.PixivUrl),
            new(Sources.X, "X", c.XUrl),
            new(Sources.Dlsite, "DLsite", c.DlsiteUrl),
            new(CreatorAccounts.Fanza, "FANZA", c.FanzaUrl),
        }.Where(s => s.Url.Length > 0),
    ];

    /// <summary>「サイト」で、選んだサークルの前と同じ種類のページを開く（なければコミケラボのページ）。</summary>
    void OpenSite(ComikeEntry? entry)
    {
        if (entry is not null)
        {
            var sites = SitesOf(entry);
            browser.Open((sites.FirstOrDefault(s => s.Kind == siteKind) ?? sites.First(s => s.Kind == Labo)).Url);
        }
        else if (browser.Url is null)
            browser.Open(Comike.CatalogRoot);
        UpdateSiteBar();
    }

    /// <summary>ページを「サイト」で開く。</summary>
    void OpenPage(ComikeSite site)
    {
        if (new[] { Catalog, Labo, Sources.Pixiv, Sources.X, Sources.Dlsite, CreatorAccounts.Fanza }.Contains(site.Kind))
            siteKind = site.Kind;
        loading = true;
        SiteMode.IsChecked = true;
        loading = false;
        ShowCards();
        ShowEmpty();
        browser.Open(site.Url);
        UpdateSiteBar();
    }

    void OnSiteButton(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeSite site)
            OpenPage(site);
    }

    void OnSiteTab(object sender, RoutedEventArgs e) => OnSiteButton(sender, e);

    void OnSiteBack(object sender, RoutedEventArgs e) => browser.GoBack();

    void OnSiteForward(object sender, RoutedEventArgs e) => browser.GoForward();

    void OnSiteReload(object sender, RoutedEventArgs e) => browser.Reload();

    void OnOpenInCollect(object sender, RoutedEventArgs e)
    {
        if (browser.Url is { } url)
            openInCollect(url);
    }

    void UpdateSiteBar()
    {
        var url = browser.Url;
        var catalog = url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.EndsWith("circle.ms", StringComparison.OrdinalIgnoreCase);
        SiteTabs.ItemsSource = selected is { } entry ? SitesOf(entry).Select(s => s with { IsCurrent = catalog ? s.Kind == Catalog : s.Kind == siteKind }).ToList() : null;
        SiteBack.IsEnabled = browser.CanGoBack;
        SiteForward.IsEnabled = browser.CanGoForward;
        SiteLoading.IsActive = browser.IsLoading;
        SaveCutButton.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
        SaveNextButton.Visibility = catalog && Comike.CatalogCircle(url) is not null ? Visibility.Visible : Visibility.Collapsed;
        OpenInCollectButton.Visibility = !catalog && url is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    async void OnSaveCut(object sender, RoutedEventArgs e) => await SaveCutsAsync(next: false);

    async void OnSaveCutAndNext(object sender, RoutedEventArgs e) => await SaveCutsAsync(next: true);

    /// <summary>
    /// 公式カタログの、今出ているカットを保存する。サークルのページならその 1 枚（next なら、まだカットのない次のサークルのページへ）、
    /// 一覧のページなら、どのサークルか分かったものを全部。
    /// </summary>
    internal async Task SaveCutsAsync(bool next)
    {
        if (browser.Url is not { } url)
            return;
        SaveCutButton.IsEnabled = SaveNextButton.IsEnabled = false;
        try
        {
            if (Comike.CatalogCircle(url) is { } id)
            {
                var circle = byId.GetValueOrDefault(id) ?? entries.GetValueOrDefault(id)?.Circle;
                if (circle is null)
                {
                    status("このページのサークルは、取り込んだ一覧にありません。");
                    return;
                }
                if (await browser.ReadCutsAsync(onlyLargest: true) is not [var cut, ..])
                {
                    status("カットが見つかりません。公式カタログにログインすると出ます（登録は無料）。出ている絵は、右クリックの「この画像をサークルカットにする」でも選べます。");
                    return;
                }
                SetCut(circle, cut.Image);
                if (next)
                    GoToNextWithoutCut();
                return;
            }
            var cuts = await browser.ReadCutsAsync(onlyLargest: false);
            byPlaceText ??= ComikeBrowser.ByPlace(circles.Count > 0 ? circles : favorites.Select(f => f.Circle));
            var saved = 0;
            foreach (var cut in cuts)
                if (ComikeBrowser.CircleOf(cut, byId, byPlaceText) is { } circle)
                {
                    SetCut(circle, cut.Image, quiet: true);
                    saved++;
                }
            status(cuts.Count == 0 ? "このページにはサークルカットがありません。サークルのページか、一覧のページを開いてください。"
                : $"このページのカット {cuts.Count:N0} 枚のうち、{saved:N0} 枚を保存しました。" + (saved < cuts.Count ? "残りは、どのサークルのものか分かりませんでした。" : ""));
        }
        finally { SaveCutButton.IsEnabled = SaveNextButton.IsEnabled = true; }
    }

    /// <summary>一覧の次の、まだカットのないサークルへ（最後まで行ったら頭から）。</summary>
    void GoToNextWithoutCut()
    {
        var at = selected is null ? -1 : shown.IndexOf(selected);
        if (shown.Skip(at + 1).Concat(shown).FirstOrDefault(e => !files.HasCut(e.Circle.Id)) is not { } entry)
        {
            status("この一覧のサークルカットは全部そろいました。");
            return;
        }
        siteKind = Catalog;
        Select(entry);
    }

    // ───────────── 取り込みとデータ ─────────────

    void OnMore(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MoreButton, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };
        menu.Items.Add(Item("お気に入りの PDF を取り込む…", Import));
        menu.Items.Add(Item(files.FetchedAt is { } at ? $"コミケラボのデータを取り直す（前回 {at:M/d H:mm}）" : "コミケラボからデータを取る", () => _ = FetchAsync(refresh: true)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("コミケラボを開く", () => OpenPage(new(Labo, "", $"{Comike.SiteRoot}/{comike.Id.ToLowerInvariant()}/"))));
        menu.Items.Add(Item("公式カタログを開く", () => OpenPage(new(Catalog, "", Comike.CatalogRoot))));
        if (store.GetComikeEvents() is { Count: > 1 } events)
        {
            menu.Items.Add(new Separator());
            foreach (var id in events)
                menu.Items.Add(Item(id, () => { SwitchTo(id); _ = ReloadAsync(); }, isChecked: id == comike.Id));
        }
        menu.IsOpen = true;
    }

    void OnOpenLabo(object sender, RoutedEventArgs e) => OpenPage(new(Labo, "", $"{Comike.SiteRoot}/{comike.Id.ToLowerInvariant()}/"));

    void OnImport(object sender, RoutedEventArgs e) => Import();

    void Import()
    {
        var dialog = new OpenFileDialog { Title = "コミケラボのお気に入りの PDF を選ぶ（複数選べます）", Filter = "PDF|*.pdf", Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            _ = ImportAsync(dialog.FileNames);
    }

    /// <summary>コミケラボのお気に入りの PDF を読み、お気に入りに入れる（データがまだなら先に取る）。</summary>
    internal async Task ImportAsync(IReadOnlyList<string> paths)
    {
        Loading.Text = "PDF を読んでいます…";
        Loading.IsActive = true;
        try
        {
            var list = await Run(() => ComikePdf.Read(paths));
            if (list.Circles.Count == 0)
            {
                status("コミケラボのお気に入りの PDF ではないようです（サークルのページへのリンクが見つかりません）。");
                return;
            }
            if (list.Event is { } id && id != comike.Id)
                SwitchTo(id);
            if (!files.HasData && !await FetchAsync(refresh: false))
                return;
            if (circles.Count == 0)
            {
                circles = await Run(files.LoadCircles);
                byId = circles.ToDictionary(c => c.Id);
            }
            var found = list.Circles.Where(byId.ContainsKey).Select(c => byId[c]).ToList();
            var added = store.SaveComikeFavorites(comike.Id, found.Select(c => (c, list.PriorityOf(c))));
            registerBarHidden = false;
            loaded = false; // 取り込んだ日から見せる
            ShowFavorites.IsChecked = true;
            await ReloadAsync();
            var missing = list.Circles.Count - found.Count;
            status($"{comike.Id} のサークルを {found.Count:N0} 件読みました（新しく入れたもの {added:N0} 件）。"
                + (missing > 0 ? $"{missing:N0} 件は今の一覧にありません（取りやめたサークルなど）。" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MediaShelf.Reading.ReadingException or FormatException or System.Text.Json.JsonException)
        {
            status("PDF を読めませんでした：" + ex.Message);
        }
        finally { Loading.IsActive = false; }
    }

    /// <summary>別の回に切り替える。</summary>
    void SwitchTo(string eventId)
    {
        SaveMemo();
        comike = Comike.Event(eventId);
        files = new ComikeFiles(root, comike.Id);
        thumbnails = createThumbnails(files);
        (circles, byId, byPlaceText, favorites, known, shown, loaded) = ([], [], null, [], [], [], false);
        entries.Clear();
        pictured.Clear();
        maps.Clear();
        selected = null;
        ShowDetail();
    }

    void OnFetch(object sender, RoutedEventArgs e) => _ = FetchAsync(refresh: false);

    bool fetching;

    /// <summary>コミケラボから配置図とサークルの一覧を取る。取れたら true。</summary>
    async Task<bool> FetchAsync(bool refresh)
    {
        if (fetching)
            return false;
        fetching = true;
        var current = files;
        Loading.Text = "コミケラボからデータを取っています…";
        Loading.IsActive = true;
        try
        {
            var progress = new Progress<(int Done, int Total)>(p => Loading.Text = $"コミケラボからデータを取っています… {p.Done} / {p.Total}");
            await current.FetchAsync(refresh, progress, CancellationToken.None);
            if (!ReferenceEquals(current, files))
                return false;
            maps.Clear();
            circles = await Run(current.LoadCircles);
            byId = circles.ToDictionary(c => c.Id);
            byPlaceText = null;
            // 前から入っているお気に入りの中身（作品・お品書き・場所）も新しくする
            var updated = circles.Where(c => entries.ContainsKey(c.Id)).ToList();
            store.UpdateComikeCircles(comike.Id, updated);
            foreach (var circle in updated)
                entries[circle.Id].Update(circle);
            await ReloadAsync();
            status($"コミケラボから {comike.Id} のデータを取りました（{circles.Count:N0} サークル）。");
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            status("コミケラボのデータを取れませんでした：" + ex.Message);
            return false;
        }
        finally
        {
            fetching = false;
            Loading.IsActive = false;
        }
    }

    // ───────────── 作者別への登録 ─────────────

    void ShowRegisterBar()
    {
        var count = favorites.Count(f => !f.IsKnown);
        RegisterBar.Visibility = count > 0 && !registerBarHidden ? Visibility.Visible : Visibility.Collapsed;
        RegisterText.Text = $"お気に入りのうち {count:N0} サークルの作者は、まだ作者別に登録していません。";
    }

    void OnHideRegisterBar(object sender, RoutedEventArgs e)
    {
        registerBarHidden = true;
        ShowRegisterBar();
    }

    void OnRegister(object sender, RoutedEventArgs e) => Register([.. favorites.Where(f => !f.IsKnown)]);

    /// <summary>作者別に登録した・アカウントを足した（作者の ID）。集めるで保存した作品を、作者のフォルダーへ移すのに使う。</summary>
    public event Action<IReadOnlyList<long>>? Registered;

    /// <summary>サークルの作者を作者別に登録する（日とジャンルのタグ・pixiv や X のアカウントを付ける。お気に入りのサークルなら、作者もお気に入りにする）。</summary>
    async void Register(IReadOnlyList<ComikeEntry> list)
    {
        if (list.Count == 0)
            return;
        RegisterButton.IsEnabled = false;
        try
        {
            var id = comike.Id;
            var items = list.Select(e => new ComikeFavorite(id, e.Circle, e.Priority ?? ComikePriority.Want, e.Memo, e.Creator?.Id, DateTimeOffset.Now)).ToList();
            var favorite = list.All(e => e.IsFavorite); // お気に入りでないサークルから 1 人だけ登録したときは、作者もお気に入りにしない
            var result = await Run(() => ComikeCreators.Register(store, id, items, favorite));
            await ReloadAsync();
            status($"作者別に {result.Added:N0} 人を登録しました" + (result.Updated > 0 ? $"（前から登録していた {result.Updated:N0} 人には、足りないタグとアカウントを足しました）。" : "。"));
            Registered?.Invoke(result.Creators);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            status("作者別に登録できませんでした：" + ex.Message);
        }
        finally { RegisterButton.IsEnabled = true; }
    }

    // ───────────── 見本とテスト ─────────────

    /// <summary>見本の画面・テスト：真ん中の表示（cuts・map・site）と、選ぶサークルの場所。</summary>
    internal void ShowSample(string mode, string? place)
    {
        if (place is not null && (entries.Values.FirstOrDefault(e => e.IsFavorite && e.Circle.Place == place)
                ?? circles.Where(c => c.Place == place).Select(EntryOf).FirstOrDefault()) is { } entry)
        {
            if (mode == "map-zoom")
            {
                ShowOnMap(entry);
                return;
            }
            Select(entry);
        }
        (mode switch { "map" or "map-zoom" => MapMode, "site" => SiteMode, _ => CutsMode }).IsChecked = true;
    }

    internal ComikeBrowser Browser => browser;
}
