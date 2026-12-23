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

/// <summary>「すべての日」で、日の変わり目に置く見出し。</summary>
public sealed record ComikeDayRow(string Text);

/// <summary>カットのカードの 1 段。</summary>
public sealed record ComikeCardRow(IReadOnlyList<ComikeEntry> Entries);

/// <summary>お品書きの画像 1 枚。</summary>
public sealed record ComikeMenuShot(string Path, ImageSource? Image);

/// <summary>サークルのページ（公式カタログ・コミケラボ・pixiv など）。</summary>
public sealed record ComikeSite(string Kind, string Label, string Url, bool IsCurrent = false);

/// <summary>
/// 即売会（イベント › 即売会。2026-12-15 に「コミケモード」として作り、2026-12-23 にコミティア・例大祭など、どの催しも見られるようにした）。行く前に、行きたいサークルの場所・サークルカット・作品を見て準備する画面。
/// サークルの一覧・配置図・作品はコミケラボ（非公式）の公開データ、サークルカットは公式の Web カタログを画面の中で開いて保存したもの。
/// お気に入りは、コミケラボの「お気に入り（PDF 出力）」から取り込むか、この画面で ◎○△ を付けて入れる。
/// </summary>
public partial class ComikePage : UserControl
{
    /// <summary>まだお気に入りがないときに見せる回。</summary>
    public const string DefaultEvent = "C109";

    const string Catalog = "catalog", Labo = "labo", MenuSearch = "menu", Home = "home";

    /// <summary>カードの幅の目安と、絵の縦横の比（公式のサークルカットの形）。コミケ以外は、カットがないので、文字を主にした横長の札。</summary>
    const double CardWidth = 148, CutRatio = 1.42, LineWidth = 250;

    readonly ShellViewModel shell;
    readonly Store store;
    readonly string root;
    readonly Action<string> status;
    readonly Action<string> openInCollect;
    readonly Action<string> openArtist;
    readonly Func<ComikeFiles, ComikeThumbnails> createThumbnails;
    readonly ComikeBrowser browser;
    readonly DispatcherTimer searchTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };

    IReadOnlyList<ComikeTab> days = [];
    IReadOnlyList<ComikeTab> halls = [];
    string? genre;

    ComikeEvent comike;
    ComikeFiles files;
    ComikeThumbnails thumbnails;

    IReadOnlyList<ComikeCircle> circles = [];
    DateTime? circlesAt; // 出している一覧を取った日時（裏の見張りが取り直したら、次に開いたとき読み直す）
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
        comike = FirstEvent();
        files = new ComikeFiles(root, comike.Id);
        this.thumbnails = createThumbnails(files);

        loading = true;
        InitializeComponent();
        loading = false;

        browser = new ComikeBrowser(status, environment);
        BrowserHost.Child = browser;
        browser.PageChanged += UpdateSiteBar;
        browser.ImagePicked += (image, asMenu) =>
        {
            if (selected is not { } entry)
                status("先にサークルを選んでください。");
            else if (asMenu)
                AddMenu(entry, image);
            else
                SetCut(entry.Circle, image);
        };
        Map.MenuOf = entry => files.MenusOf(entry.Circle.Id) is [var first, ..] ? ComikeCuts.Load(first, 320) : null;
        PreviewKeyDown += OnPageKeyDown;
        Map.CircleClicked += entry => Select(entry);
        Map.CircleOpened += entry => { Select(entry); Map.ZoomTo(entry); };
        Map.MouseRightButtonUp += (_, e) => { if (Map.EntryAt(e.GetPosition(Map)) is { } entry) { Select(entry); OpenMenu(entry, Map); e.Handled = true; } };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); ShowCircles(); };
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.BlurStrength) or nameof(ShellViewModel.RevealOnHover))
                OnBlurChanged();
            else if (e.PropertyName == nameof(ShellViewModel.WantedEvent) && shell.WantedEvent is not null && IsVisible)
                _ = ReloadAsync();
        };
        // 開くたびに読み直す（作者別で登録を変えたあとなど）
        IsVisibleChanged += (_, e) => { if (e.NewValue is true) _ = ReloadAsync(); else SaveMemo(); };
        ShowEventParts();
        ShowDetail();
    }

    // ───────────── 催し ─────────────

    /// <summary>選べる催し（この PC にある回と、お気に入りのある回。これから開かれるものが先）。</summary>
    internal IReadOnlyList<ComikeEvent> EventsNow()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var events = ComikeFiles.EventsIn(root, today).ToList();
        foreach (var id in store.GetComikeEvents().Append(DefaultEvent))
            if (!events.Exists(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                events.Add(new ComikeFiles(root, id).Info);
        return ComikeFiles.Sorted(events, today);
    }

    /// <summary>はじめに見せる回: これから開かれる、一覧かお気に入りのあるもののうち、いちばん近い回。なければ、いちばん最近の回。</summary>
    ComikeEvent FirstEvent()
    {
        var saved = store.GetComikeEvents().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return EventsNow().FirstOrDefault(e => saved.Contains(e.Id) || new ComikeFiles(root, e.Id).HasData) ?? Comike.Event(DefaultEvent);
    }

    /// <summary>回の名前・日とホールのタブ・コミケだけの部品を、今の回に合わせる。</summary>
    void ShowEventParts()
    {
        loading = true;
        days = [new(0, "", "すべての日"), .. Enumerable.Range(1, comike.DayCount).Select(d => new ComikeTab(d, "", comike.DayText(d)))];
        halls = [new(0, "", "すべて"), .. comike.Halls.Select(h => new ComikeTab(0, h.Key, h.Name.Replace("ホール", "")))];
        DayTabs.ItemsSource = days;
        DayTabs.SelectedIndex = 1; // 0 は「すべての日」
        backToAllDays = false;
        HallTabs.ItemsSource = halls;
        HallTabs.SelectedIndex = 0;
        genre = original = null;
        loading = false;
        EventText.Text = comike.Title;
        EventNote.Text = comike.DayCount == 1 ? string.Join("　", new[] { comike.DateText(1), comike.Venue }.Where(t => !string.IsNullOrEmpty(t))) : "";
        EventNote.Visibility = EventNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CutsMode.Content = comike.IsComike ? "カット" : "一覧";
        MapMode.Content = comike.IsComike ? "配置図" : "地図";
        MapNote.Visibility = OfficialMap.Visibility = comike.IsComike ? Visibility.Collapsed : Visibility.Visible;
        browser.OffersCut = comike.IsComike;
        PlacePane.Margin = new Thickness(comike.IsComike ? 14 : 0, 0, 0, 0);
        SaveCutButton.Visibility = SaveNextButton.Visibility = comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        CutFrame.Visibility = comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        NoWorks.Text = comike.IsComike ? "コミケラボの一覧に作品がありません。上のボタンから各サイトを開けます。" : "";
        Cards.Resources[new DataTemplateKey(typeof(ComikeCardRow))] = Resources[comike.IsComike ? "CutRow" : "LineRow"];
        OnCenterSizeChanged(this, null);
    }

    /// <summary>回の名前を押した: ほかの催しへ切り替える・催しを足す。</summary>
    void OnEvents(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = EventButton, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var (last, over) = (false, false);
        foreach (var item in EventsNow())
        {
            over = item.IsOver(today);
            if (over && !last)
            {
                if (menu.Items.Count > 0)
                    menu.Items.Add(new Separator());
                menu.Items.Add(new MenuItem { Header = "終わったイベント", IsEnabled = false });
            }
            last = over;
            var note = new ComikeFiles(root, item.Id).HasData ? "" : "（一覧はまだ）";
            menu.Items.Add(Item($"{item.Title}　{item.DateSpan}{note}".TrimEnd('　'), () => ChangeEvent(item.Id), isChecked: item.Id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("イベントを足す…", () => EditEvent(null)));
        menu.Items.Add(Item("コミティア・例大祭の新しい回を今すぐ調べる", () => _ = LookForEventsAsync()));
        menu.IsOpen = true;
    }

    void ChangeEvent(string id)
    {
        if (!id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase))
            SwitchTo(id);
        _ = ReloadAsync();
    }

    /// <summary>見本の画面・テスト：その回に切り替える。</summary>
    internal Task ShowEventAsync(string id)
    {
        SwitchTo(id);
        return ReloadAsync();
    }

    async Task LookForEventsAsync()
    {
        status("コミティアと例大祭の、新しい回を調べています…");
        var check = await shell.LookForEventsAsync(force: true, CancellationToken.None);
        status((check.Listed.Count > 0 ? $"{string.Join("・", check.Listed.Select(e => $"{e.Title}（{e.CircleCount:N0} サークル）"))}の一覧を取りました。" : check.Failed.Count == 0 ? "新しい一覧は、まだ公開されていません。" : "")
            + (check.Failed.Count > 0 ? $"{string.Join("・", check.Failed)}は調べられませんでした。" : ""));
        if (check.Listed.FirstOrDefault(e => e.Id == comike.Id) is not null)
        {
            SwitchTo(comike.Id);
            await ReloadAsync();
        }
    }

    /// <summary>催しを足す・直す窓を出し、保存したらその催しを見せる。</summary>
    void EditEvent(ComikeEvent? info)
    {
        if (EventDialog.Show(Window.GetWindow(this), new EventFinder(root), info) is not { } saved)
            return;
        SwitchTo(saved.Id);
        ShowEverything.IsChecked = true;
        _ = ReloadAsync();
        status($"「{saved.Title}」に {saved.CircleCount:N0} サークルを入れました。登録した作者を探しています。");
        shell.RestartEvents();
    }

    void DeleteEvent()
    {
        if (MessageBox.Show(Window.GetWindow(this), $"「{comike.Title}」の一覧と、このイベントで付けたお気に入り・メモ・お品書きを消します。消しますか？\n\n作者の登録とタグは残ります。",
                "即売会", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        var (id, title, folder) = (comike.Id, comike.Title, files.Folder);
        try
        {
            Directory.Delete(folder, recursive: true);
            store.DeleteEvent(id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            status("消せませんでした：" + ex.Message);
            return;
        }
        SwitchTo(FirstEvent().Id);
        _ = ReloadAsync();
        status($"「{title}」を消しました。");
        shell.RestartEvents();
    }

    /// <summary>公式の配置図か、公式のページ・一覧のページ。</summary>
    string? OfficialPage => comike.MapUrl ?? comike.Site ?? comike.ListUrl;

    void OnOfficialMap(object sender, RoutedEventArgs e)
    {
        if (OfficialPage is { } url)
            OpenPage(new(Home, "", url));
        else
            status("このイベントには、公式のページの URL が入っていません。右上の「…」の「このイベントを直す」で入れられます。");
    }

    // ───────────── 部品の置き場所（作者別と同じ） ─────────────

    /// <summary>上の段（検索・絞り込み）を画面の検索バーの場所へ移す。</summary>
    public void PlaceParts(ContentControl boxHost, ContentControl searchHost)
    {
        SearchBox.SetResourceReference(StyleProperty, "BarSearch");
        SearchBox.Width = double.NaN;
        SearchBox.Margin = new Thickness(0);
        Move(SearchBox, boxHost);
        Move(TopBar, searchHost);
        TopBar.Margin = new Thickness(0);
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

    void OnCenterSizeChanged(object sender, SizeChangedEventArgs? e)
    {
        var width = Math.Max(0, Center.ActualWidth - SystemParameters.VerticalScrollBarWidth);
        var columns = Math.Max(1, (int)((width + 10) / ((comike.IsComike ? CardWidth : LineWidth) + 10)));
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
        SaveMemo(); // 書いている途中のメモを、読み直した中身で消さない
        var version = ++reloadVersion;
        var wanted = shell.TakeWantedEvent();
        if (wanted is { Event: var id } && !id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase))
            SwitchTo(id);
        var (current, have, haveAt) = (files, circles, circlesAt);
        Loading.Text = "読み込んでいます…";
        Loading.IsActive = !loaded;
        (List<ComikeFavorite> Favorites, List<CreatorSummary> Creators, IReadOnlyList<ComikeCircle> Circles, DateTime? At, List<(CreatorSummary Creator, ComikeCircle Circle)> Attending) data;
        try
        {
            data = await Run(() =>
            {
                var at = current.FetchedAt;
                var (saved, creators, all) = (store.GetComikeFavorites(current.EventId), store.GetCreators(), at is not null && (have.Count == 0 || at != haveAt) ? current.LoadCircles() : have);
                return (saved, creators, all, at, ComikeCreators.Attending(creators, all.Count > 0 ? all : [.. saved.Select(f => f.Circle)], store.GetWrongEventLinks(current.EventId)));
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (version == reloadVersion)
            {
                Loading.IsActive = false;
                status("即売会のデータを読めません：" + ex.Message);
            }
            return;
        }
        if (version != reloadVersion || !ReferenceEquals(current, files))
            return;
        if (wanted is not null)
            (ShowKnown.IsChecked, SearchBox.Text) = (true, "");
        circlesAt = data.At;
        Apply(data.Favorites, data.Creators, data.Circles, data.Attending);
        Loading.IsActive = false;
        if (wanted is { Circle: { } circle } && circles.FirstOrDefault(c => c.Id == circle) is { } found)
            ShowPlace(EntryOf(found));
    }

    /// <summary>裏で読む（画面のスレッドでないテストでは、その場で）。</summary>
    static Task<T> Run<T>(Func<T> read) => SynchronizationContext.Current is DispatcherSynchronizationContext ? Task.Run(read) : Task.FromResult(read());

    /// <summary>作者のページの札から来た: 場所が決まっていれば地図の机、まだなら一覧で見せる。</summary>
    void ShowPlace(ComikeEntry entry)
    {
        if (files.HasData && ComikePlace.Parse(entry.Circle.Place) is not null)
        {
            ShowOnMap(entry);
            return;
        }
        CutsMode.IsChecked = true;
        Select(entry);
    }

    void Apply(List<ComikeFavorite> saved, List<CreatorSummary> creators, IReadOnlyList<ComikeCircle> all, List<(CreatorSummary Creator, ComikeCircle Circle)> attending)
    {
        if (!ReferenceEquals(all, circles))
        {
            circles = all;
            HasGenres = all.Any(c => c.Genre.Length > 0);
            byId = all.ToDictionary(c => c.Id);
            byPlaceText = null;
            maps.Clear();
            foreach (var (id, entry) in entries)
                if (byId.TryGetValue(id, out var circle) && !ReferenceEquals(circle, entry.Circle))
                    entry.Update(circle);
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
        foreach (var (creator, circle) in attending)
        {
            var entry = EntryOf(circle);
            entry.Creator ??= creator;
        }
        known = [.. entries.Values.Where(e => e.IsKnown).OrderBy(e => e.Circle, ComikeCircleOrder.Instance)];
        if (!loaded)
        {
            loaded = true;
            if (favorites.Count == 0 && ShowFavorites.IsChecked == true && !comike.IsComike)
            {
                loading = true;
                (known.Count > 0 ? ShowKnown : ShowEverything).IsChecked = true; // お気に入りのない回で、空の一覧から始めない
                loading = false;
            }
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
        DayTabs.SelectedIndex = Math.Clamp(first, 1, comike.DayCount); // 0 は「すべての日」
        loading = false;
    }

    // ───────────── 絞り込みと一覧 ─────────────

    enum View { Cuts, Map, Site, Genres }

    View Mode => MapMode.IsChecked == true ? View.Map : SiteMode.IsChecked == true ? View.Site : GenreMode.IsChecked == true ? View.Genres : View.Cuts;

    /// <summary>選んでいる日（0 は、すべての日）。</summary>
    int Day => (DayTabs.SelectedItem as ComikeTab)?.Day ?? 1;

    /// <summary>「すべての日」から配置図へ移った（図は 1 日ずつなので日を選び、戻ったら「すべての日」に返す）。</summary>
    bool backToAllDays;

    string Hall => (HallTabs.SelectedItem as ComikeTab)?.Key ?? "";

    IEnumerable<ComikeEntry> Source => ShowEverything.IsChecked == true ? circles.Select(EntryOf) : ShowKnown.IsChecked == true ? known : favorites;

    bool PassesMark(ComikeEntry entry)
    {
        var (must, want, maybe) = (OnlyMust.IsChecked == true, OnlyWant.IsChecked == true, OnlyMaybe.IsChecked == true);
        if (genre is not null && entry.Circle.Genre != genre || original is not null && !entry.Circle.Originals.Contains(original))
            return false;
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
        GenreButton.Visibility = GenreMode.Visibility = HasGenres ? Visibility.Visible : Visibility.Collapsed;
        GenreText.Text = genre ?? original ?? "ジャンル";
        GenreButton.Tag = genre is not null || original is not null; // 絞り込んでいるときは、青い枠
        foreach (var tab in days)
            tab.Count = tab.Day == 0 ? matched.Count : matched.Count(e => e.Circle.Day == tab.Day);
        var today = Day == 0 ? [.. matched.OrderBy(e => e.Circle.Day)] : matched.Where(e => e.Circle.Day == Day).ToList();
        foreach (var tab in halls)
            tab.Count = tab.Key.Length == 0 ? today.Count : today.Count(e => e.Circle.Hall == tab.Key);

        shown = Hall.Length == 0 ? today : [.. today.Where(e => e.Circle.Hall == Hall)];
        ShowCards();
        ShowEmpty();
        ShowRegisterBar();
        ShowCount();
        if (Mode == View.Map)
            ShowMap();
        ShowGenres();
    }

    void ShowCards() => Cards.ItemsSource = Mode != View.Cuts ? null
        : Day != 0 || comike.DayCount == 1 ? Rows(shown).ToList<object>()
        : shown.GroupBy(e => e.Circle.Day).SelectMany(day => Rows(day).Prepend<object>(new ComikeDayRow($"{comike.DayText(day.Key)}　{day.Count():N0} サークル"))).ToList();

    IEnumerable<ComikeCardRow> Rows(IEnumerable<ComikeEntry> list) => list.Chunk(CardColumns).Select(row => new ComikeCardRow(row));

    /// <summary>左下の数（お気に入りと、カットを保存した数）。</summary>
    void ShowCount() => shell.ComikeCountText = favorites.Count == 0 ? comike.Title
        : !comike.IsComike ? $"{comike.Title}　お気に入り {favorites.Count:N0}" : $"{comike.Id}　お気に入り {favorites.Count:N0}・カット {favorites.Count(f => files.HasCut(f.Circle.Id)):N0}";

    void ShowEmpty()
    {
        var mode = Mode;
        var noPlaces = !comike.IsComike && circles.Count > 0 && mode == View.Map && MapOf(MapHall()) is null;
        var needsMap = mode == View.Map && (!files.HasData || noPlaces);
        var nothing = loaded && favorites.Count == 0 && circles.Count == 0;
        var none = loaded && mode == View.Cuts && shown.Count == 0;
        EmptyPane.Visibility = loaded && (nothing || needsMap || none) && mode is not (View.Site or View.Genres) ? Visibility.Visible : Visibility.Collapsed;
        Cards.Visibility = mode == View.Cuts && shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MapPane.Visibility = mode == View.Map && !needsMap ? Visibility.Visible : Visibility.Collapsed;
        SitePane.Visibility = mode == View.Site ? Visibility.Visible : Visibility.Collapsed;
        GenrePane.Visibility = mode == View.Genres ? Visibility.Visible : Visibility.Collapsed;
        // ジャンルの表は、この回の全部を数える。日・ホールと絞り込みは効かないので、淡色にして残す
        FilterPanel.IsEnabled = mode != View.Genres;
        GenreButton.Opacity = DayTabs.Opacity = HallTabs.Opacity = mode == View.Genres ? 0.45 : 1; // 絞り込みの札は、使えないときの形を自分で持っている
        foreach (var tabs in new[] { DayTabs, HallTabs }) // ListBox は、使えなくすると地が白くなる
        {
            tabs.IsHitTestVisible = mode != View.Genres;
            KeyboardNavigation.SetTabNavigation(tabs, mode == View.Genres ? KeyboardNavigationMode.None : KeyboardNavigationMode.Once);
        }
        SearchBox.Tag = mode == View.Genres ? "ジャンルや原作の名前" : "サークル・作者・場所";
        SiteButtons.Visibility = mode == View.Site ? Visibility.Collapsed : Visibility.Visible; // 同じ切り替えが、開いたページの上にある
        FilterPanel.Visibility = ModeButtons.Visibility = nothing && mode != View.Site ? Visibility.Collapsed : Visibility.Visible;
        DetailPane.Visibility = mode == View.Genres ? Visibility.Collapsed : ModeButtons.Visibility; // 表は、右の欄まで広く使う
        DayTabs.Visibility = comike.DayCount > 1 && !nothing ? Visibility.Visible : Visibility.Collapsed;
        HallTabs.Visibility = comike.Halls.Count > 1 && !nothing ? Visibility.Visible : Visibility.Collapsed;
        EmptyImport.Visibility = nothing && comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        EmptyFetch.Visibility = comike.IsComike && !nothing && needsMap ? Visibility.Visible : Visibility.Collapsed;
        EmptyLabo.Visibility = nothing && comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        EmptyOfficial.Visibility = !comike.IsComike && (nothing || needsMap) && OfficialPage is not null ? Visibility.Visible : Visibility.Collapsed;
        (EmptyTitle.Text, EmptyText.Text) =
            nothing && !comike.IsComike ? ("サークルの一覧は、まだありません", comike.Series is null ? "右上の「…」の「このイベントを直す」で、一覧のページの URL か、写した文字を入れてください。"
                : "主催者のページに公開されたら、自動で取ります。1 日に 1 回調べます。")
            : noPlaces ? ("場所は、まだ決まっていません", "一覧に場所（A01a など）が入ったら、地図を描きます。")
            : nothing ? ("行きたいサークルを取り込みます", "コミケラボ（非公式）で入れたお気に入りの PDF を選ぶと、日とホールごとに並べ、配置図に場所を出します。")
            : needsMap ? ("配置図のデータがまだありません", "コミケラボから、配置図とサークルの一覧を取ります。1 回だけで、あとはこの PC のものを使います。")
            : SearchBox.Text.Trim().Length > 0 ? ("見つかりません", comike.DayCount == 1 || Day == 0 ? $"「{SearchBox.Text.Trim()}」に合うサークルはありません。" : $"{ComikeEvent.DayName(Day)}に「{SearchBox.Text.Trim()}」に合うサークルはありません。ほかの日の数は上のタブに出ています。")
            : ("サークルがありません", (comike.DayCount == 1 || Day == 0 ? "" : $"{ComikeEvent.DayName(Day)}に、") + "この絞り込みに合うサークルはありません。");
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

    void OnDayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!loading)
            backToAllDays = false; // 自分で日を選んだ
        FilterChanged();
    }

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
        if (Mode != View.Map && backToAllDays)
        {
            PickDay(0);
            backToAllDays = false;
            ShowCircles();
        }
        ShowCards();
        ShowEmpty();
        ShowRegisterBar();
        switch (Mode)
        {
            case View.Genres:
                ShowGenres();
                break;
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
        return shown.GroupBy(e => e.Circle.Hall).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? comike.Halls[0].Key;
    }

    void ShowMap()
    {
        if (!files.HasData)
            return;
        if (Day == 0)
        {
            // 1 枚の図は 1 日のものなので、選んだサークルの日か、出しているサークルのいちばん多い日にする
            var day = selected?.Circle.Day ?? shown.GroupBy(e => e.Circle.Day).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 1;
            backToAllDays = true;
            PickDay(day);
            ShowCircles(); // もう一度ここに来る
            return;
        }
        var hall = MapHall();
        if (comike.Halls.Count > 1 && Hall != hall)
        {
            // 1 枚の図は 1 つのホールなので、タブも合わせる
            HallTabs.SelectedItem = halls.First(h => h.Key == hall);
            return; // タブが変わると、もう一度ここに来る
        }
        var map = MapOf(hall);
        var byPlace = new Dictionary<string, ComikeEntry>(StringComparer.Ordinal);
        foreach (var circle in circles)
            if (circle.Day == Day && circle.Hall == hall)
                byPlace.TryAdd(circle.Place, EntryOf(circle));
        Map.Show(map, Day, byPlace, selected);
    }

    /// <summary>日のタブだけを替える（一覧は描き直さない）。</summary>
    void PickDay(int day)
    {
        var before = loading;
        loading = true;
        DayTabs.SelectedItem = days.First(d => d.Day == day);
        loading = before;
    }

    ComikeMap? MapOf(string hall)
    {
        if (maps.TryGetValue(hall, out var map))
            return map;
        try { map = comike.IsComike ? files.LoadMap(hall) : EventMap.Of(circles); }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            status("配置図を読めません：" + ex.Message);
        }
        return maps[hall] = map;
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
        backToAllDays |= Day == 0;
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
        if (Cards.Items.OfType<ComikeCardRow>().FirstOrDefault(r => r.Entries.Contains(entry)) is { } row)
            Cards.ScrollIntoView(row);
    }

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
        var step = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => Beside(-1), Key.Down => Beside(+1), Key.Home => -shown.Count, Key.End => shown.Count, _ => 0 };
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

    /// <summary>選んだカードの、すぐ上・すぐ下までの数（日の変わり目の段は短いので、段ごとに数える）。</summary>
    int Beside(int by)
    {
        var rows = Cards.Items.OfType<ComikeCardRow>().ToList();
        var at = selected is null ? -1 : rows.FindIndex(r => r.Entries.Contains(selected));
        if (at < 0 || at + by < 0 || at + by >= rows.Count)
            return at < 0 ? by : 0;
        var column = rows[at].Entries.ToList().IndexOf(selected!);
        return shown.IndexOf(rows[at + by].Entries[Math.Min(column, rows[at + by].Entries.Count - 1)]) - shown.IndexOf(selected!);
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
        if (comike.IsComike)
            AddCutItems(menu, entry);
        AddMenuItems(menu, entry);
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
        DayText.Text = comike.DayText(circle.Day) is { Length: > 0 } day ? day : comike.Title;
        PlaceText.Text = circle.Place.Length > 0 ? circle.Place : "場所は未定";
        HallButton.Content = comike.IsComike ? comike.Halls.FirstOrDefault(h => h.Key == circle.Hall)?.Name ?? "" : circle.Place.Length > 0 ? "地図で見る" : "";
        NameText.Text = circle.Name;
        AuthorText.Text = circle.Author;
        AuthorText.Visibility = circle.Author.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        KindText.Text = string.Join("　", new[] { circle.Genre, string.Join("・", circle.Originals.Where(o => o != circle.Genre)), circle.Adult ? "R-18" : "" }.Where(t => t.Length > 0));
        KindText.Visibility = KindText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowMark(entry);
        ShowCut(entry);
        SiteButtons.ItemsSource = SitesOf(entry).Where(s => s.Kind != MenuSearch).ToList(); // お品書きは、下の欄のボタンから
        ArtistText.Text = entry.Creator is { } creator ? $"作者別で「{creator.Name}」を開く" : "作者別に登録";
        var blur = WorkBlur;
        Works.ItemsSource = circle.Works.Select(w => new ComikeWorkTile(w, blur, LoadTile)).ToList();
        WorksHeader.Visibility = Works.Visibility = circle.Works.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoWorks.Visibility = circle.Works.Count > 0 || !comike.IsComike ? Visibility.Collapsed : Visibility.Visible;
        Menus.ItemsSource = circle.Menus.Select((url, i) => new ComikeSite("x", circle.Menus.Count > 1 ? $"X の投稿 {i + 1}" : "X の投稿を開く", url)).ToList();
        ShowMenus(entry);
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
                    "即売会", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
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
        if (files.MenusOf(circle.Id) is [var menu, ..] && await Run(() => ComikeCuts.Load(menu, width)) is { } shot)
        {
            entry.SetImage(shot, true, 0);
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
        if (comike.IsComike)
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

    // ───────────── お品書き（2026-12-23） ─────────────

    /// <summary>選んだサークルのお品書き。X の投稿は自動では読まず、X の画面で選んだ絵か、手元の画像を入れる。</summary>
    void ShowMenus(ComikeEntry entry)
    {
        MenuShots.ItemsSource = files.MenusOf(entry.Circle.Id).Select(p => new ComikeMenuShot(p, ComikeCuts.Load(p, 340))).ToList();
        FindMenuButton.Visibility = entry.Circle.X is not null ? Visibility.Visible : Visibility.Collapsed;
        MenuHint.Visibility = MenuShots.Items.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        MenuHint.Text = entry.Circle.X is not null ? "「X で探す」で投稿を開き、画像の右クリックで「お品書きにする」を選ぶと、ここと地図に出ます。画像を落とす・Ctrl+V でも入ります。"
            : "画像を選ぶか、ここへ落とすか、Ctrl+V で入れると、ここと地図に出ます。";
    }

    /// <summary>お品書きを足す。</summary>
    internal void AddMenu(ComikeEntry entry, BitmapSource image)
    {
        try
        {
            ComikeCuts.SaveMenu(files, entry.Circle.Id, image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            status("お品書きを保存できませんでした：" + ex.Message);
            return;
        }
        MenusChanged(entry);
        status($"「{entry.Name}」のお品書きに入れました。");
    }

    void MenusChanged(ComikeEntry entry)
    {
        entry.ForgetImage();
        if (ReferenceEquals(entry, selected))
            ShowMenus(entry);
        Map.ForgetTip();
    }

    void AddMenuItems(ContextMenu menu, ComikeEntry entry)
    {
        menu.Items.Add(Item("お品書きに使う画像を選ぶ…", () => PickMenus(entry)));
        menu.Items.Add(Item("コピーした画像をお品書きにする", () => PasteMenu(entry)));
    }

    void PickMenus(ComikeEntry entry)
    {
        var dialog = new OpenFileDialog { Title = $"「{entry.Name}」のお品書きの画像（複数選べます）", Filter = "画像|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|すべてのファイル|*.*", Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            AddMenuFiles(entry, dialog.FileNames);
    }

    void AddMenuFiles(ComikeEntry entry, IReadOnlyList<string> paths)
    {
        var images = paths.Select(ComikeCuts.FromFile).OfType<BitmapSource>().ToList();
        foreach (var image in images)
            AddMenu(entry, image);
        if (images.Count < paths.Count)
            status(images.Count == 0 ? "この画像は読めませんでした。" : $"{paths.Count:N0} 枚のうち {images.Count:N0} 枚を入れました。残りは画像として読めませんでした。");
    }

    void PasteMenu(ComikeEntry entry)
    {
        if (ComikeCuts.FromClipboard() is { } image)
            AddMenu(entry, image);
        else
            status("クリップボードに画像がありません。");
    }

    void OnFindMenu(object sender, RoutedEventArgs e)
    {
        if (selected is { Circle: var circle } && Comike.MenuSearchUrl(comike.Id, circle) is { Length: > 0 } url)
            OpenPage(new(MenuSearch, "", url));
    }

    void OnPickMenu(object sender, RoutedEventArgs e)
    {
        if (selected is { } entry)
            PickMenus(entry);
    }

    void OnMenuShot(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeMenuShot shot)
            return;
        e.Handled = true;
        if (e.ChangedButton == MouseButton.Left)
        {
            ShowLarge(shot.Path);
            return;
        }
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Style = (Style)FindResource("DarkContextMenu") };
        menu.Items.Add(Item("大きく見る", () => ShowLarge(shot.Path)));
        menu.Items.Add(Item("お品書きから消す", () =>
        {
            try { File.Delete(shot.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { status("消せませんでした：" + ex.Message); return; }
            if (selected is { } entry)
                MenusChanged(entry);
        }));
        menu.IsOpen = true;
    }

    /// <summary>お品書きを、画面いっぱいに見せる（もう一度押すか Esc で閉じる）。</summary>
    internal void ShowLarge(string? path)
    {
        LargeImage.Source = path is null ? null : ComikeCuts.Load(path, 2400);
        LargePane.Visibility = LargeImage.Source is null ? Visibility.Collapsed : Visibility.Visible;
        BrowserHost.Visibility = LargeImage.Source is null ? Visibility.Visible : Visibility.Hidden; // ブラウザーは、いつもいちばん手前に出る
    }

    void OnLargeClick(object sender, MouseButtonEventArgs e) => ShowLarge(null);

    void OnPageKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && LargePane.Visibility == Visibility.Visible)
        {
            ShowLarge(null);
            e.Handled = true;
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && selected is { } entry && e.OriginalSource is not TextBoxBase && ComikeCuts.FromClipboard() is { } image)
        {
            AddMenu(entry, image);
            e.Handled = true;
        }
    }

    /// <summary>PDF を落とすとお気に入りの取り込み、画像を落とすとお品書き（カットの枠に落とすと、サークルカット）。</summary>
    void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Dropped(e) is { } files && (files.Any(IsPdf) && comike.IsComike || EntryUnder(e) is not null) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void OnDrop(object sender, DragEventArgs e)
    {
        if (Dropped(e) is not { } dropped)
            return;
        e.Handled = true;
        if (dropped.Where(IsPdf).ToList() is { Count: > 0 } pdfs && comike.IsComike)
            _ = ImportAsync(pdfs);
        else if (EntryUnder(e) is not { } entry)
            status("先にサークルを選んでください。");
        else if (CutFrame.IsVisible && CutFrame.IsAncestorOf(e.OriginalSource as DependencyObject ?? this) && ComikeCuts.FromFile(dropped[0]) is { } image)
            SetCut(entry.Circle, image);
        else
        {
            Select(entry);
            AddMenuFiles(entry, dropped);
        }
    }

    /// <summary>落とす先のサークル（カードの上ならその人、ほかなら選んでいる人）。</summary>
    ComikeEntry? EntryUnder(DragEventArgs e) => (e.OriginalSource as FrameworkElement)?.DataContext as ComikeEntry ?? selected;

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
            new(Catalog, "公式カタログ", Comike.IsComike(eventId) ? Comike.CatalogPage(c.Id) : ""),
            new(Labo, "コミケラボ", Comike.IsComike(eventId) ? Comike.CirclePage(eventId, c.Id) : ""),
            new(Sources.Pixiv, "pixiv", c.PixivUrl),
            new(Sources.X, "X", c.XUrl),
            new(MenuSearch, "お品書き（X）", Comike.MenuSearchUrl(eventId, c)),
            new(Home, "サイト", c.Url ?? ""),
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
            if ((sites.FirstOrDefault(s => s.Kind == siteKind) ?? sites.FirstOrDefault(s => s.Kind == Labo) ?? sites.FirstOrDefault())?.Url is { } url)
                browser.Open(url);
            else
                status($"「{entry.Name}」のサイトは、一覧に載っていません。");
        }
        else if (browser.Url is null && (comike.IsComike ? Comike.CatalogRoot : OfficialPage) is { } root)
            browser.Open(root);
        UpdateSiteBar();
    }

    /// <summary>ページを「サイト」で開く。</summary>
    void OpenPage(ComikeSite site)
    {
        if (new[] { Catalog, Labo, Sources.Pixiv, Sources.X, MenuSearch, Sources.Dlsite, CreatorAccounts.Fanza }.Contains(site.Kind) || site is { Kind: Home, Label.Length: > 0 })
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
        if (!comike.IsComike)
        {
            FillEventMenu(menu);
            menu.IsOpen = true;
            return;
        }
        menu.Items.Add(Item("お気に入りの PDF を取り込む…", Import));
        menu.Items.Add(Item(files.FetchedAt is { } at ? $"コミケラボのデータを取り直す（前回 {at:M/d H:mm}）" : "コミケラボからデータを取る", () => _ = FetchAsync(refresh: true)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("コミケラボを開く", () => OpenPage(new(Labo, "", $"{Comike.SiteRoot}/{comike.Id.ToLowerInvariant()}/"))));
        menu.Items.Add(Item("公式カタログを開く", () => OpenPage(new(Catalog, "", Comike.CatalogRoot))));
        menu.IsOpen = true;
    }

    /// <summary>コミケ以外の催しの「…」。</summary>
    void FillEventMenu(ContextMenu menu)
    {
        if (comike.ListUrl is not null)
            menu.Items.Add(Item(files.FetchedAt is { } at ? $"一覧を取り直す（前回 {at:M/d H:mm}）" : "一覧を今すぐ取る", () => _ = comike.Series is null ? RereadAsync() : LookForEventsAsync()));
        if (comike.Site is { } site)
            menu.Items.Add(Item("公式のページを開く", () => OpenPage(new(Home, "", site))));
        if (comike.MapUrl is { } map)
            menu.Items.Add(Item("公式の配置図を開く", () => OpenPage(new(Home, "", map))));
        if (comike.ListUrl is { } list)
            menu.Items.Add(Item("一覧のページを開く", () => OpenPage(new(Home, "", list))));
        if (comike.Series is not null)
            return;
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("このイベントを直す…", () => EditEvent(comike)));
        menu.Items.Add(Item("このイベントを消す…", DeleteEvent));
    }

    /// <summary>手で足した催しの一覧を、同じページから取り直す。</summary>
    async Task RereadAsync()
    {
        var current = comike;
        Loading.Text = "一覧を取っています…";
        Loading.IsActive = true;
        try
        {
            var saved = await Task.Run(() => new EventFinder(root).AddFromPageAsync(current, CancellationToken.None));
            if (current.Id == comike.Id)
            {
                SwitchTo(saved.Id);
                await ReloadAsync();
            }
            status($"「{saved.Title}」の一覧を取り直しました（{saved.CircleCount:N0} サークル）。");
            shell.RestartEvents();
        }
        catch (Exception ex) when (ex is HttpRequestException or FormatException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            status("一覧を取れませんでした：" + ex.Message);
        }
        finally { Loading.IsActive = false; }
    }

    // ───────────── ジャンル（コスプレなど。2026-12-23） ─────────────

    void OnGenre(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = GenreButton, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu"), MaxHeight = 560 };
        menu.Items.Add(Item("すべてのジャンル", () => PickGenre(null), isChecked: genre is null && original is null));
        menu.Items.Add(Item("表から選ぶ（原作も）", () => GenreMode.IsChecked = true));
        if (original is not null)
            menu.Items.Add(Item(original, () => { }, isChecked: true));
        menu.Items.Add(new Separator());
        foreach (var (name, count) in circles.Where(c => c.Genre.Length > 0).CountBy(c => c.Genre).OrderByDescending(g => g.Value).Select(g => (g.Key, g.Value)))
            menu.Items.Add(Item($"{name}　{count:N0}", () => PickGenre(name), isChecked: name == genre));
        menu.IsOpen = true;
    }

    /// <summary>ジャンルで絞る。今の範囲（お気に入りなど）に 1 つもなければ、すべてのサークルから見せる。</summary>
    internal void PickGenre(string? name)
    {
        (genre, original) = (name, null);
        if (name is not null && !Source.Any(PassesMark))
        {
            loading = true;
            ShowEverything.IsChecked = true;
            loading = false;
        }
        FilterChanged();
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
                var current = files;
                (circles, circlesAt) = await Run(() => (current.LoadCircles(), current.FetchedAt));
                HasGenres = circles.Any(c => c.Genre.Length > 0);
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
        ShowLarge(null);
        files = new ComikeFiles(root, eventId);
        comike = files.Info;
        thumbnails = createThumbnails(files);
        (circles, circlesAt, byId, byPlaceText, favorites, known, shown, loaded) = ([], null, [], null, [], [], [], false);
        entries.Clear();
        pictured.Clear();
        maps.Clear();
        selected = null;
        registerBarHidden = false;
        ShowEventParts();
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
            (circles, circlesAt) = await Run(() => (current.LoadCircles(), current.FetchedAt));
            HasGenres = circles.Any(c => c.Genre.Length > 0);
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
        RegisterBar.Visibility = count > 0 && !registerBarHidden && Mode != View.Genres ? Visibility.Visible : Visibility.Collapsed;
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

    /// <summary>サークルの作者を作者別に登録する（日とジャンルのタグ・pixiv や X のアカウントを付ける。作者のお気に入りは変えない）。</summary>
    async void Register(IReadOnlyList<ComikeEntry> list)
    {
        if (list.Count == 0)
            return;
        RegisterButton.IsEnabled = false;
        try
        {
            var id = comike.Id;
            var items = list.Select(e => new ComikeFavorite(id, e.Circle, e.Priority ?? ComikePriority.Want, e.Memo, e.Creator?.Id, DateTimeOffset.Now)).ToList();
            var result = await Run(() => ComikeCreators.Register(store, id, items));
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

    /// <summary>今見ている回。</summary>
    internal string EventId => comike.Id;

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
        (mode switch { "map" or "map-zoom" => MapMode, "site" => SiteMode, "genres" or "originals" => GenreMode, _ => CutsMode }).IsChecked = true;
        if (mode == "originals")
            ByOriginal.IsChecked = true;
        if (mode == "all-days")
            DayTabs.SelectedIndex = 0;
        if (mode == "large" && selected is { } shown && files.MenusOf(shown.Circle.Id) is [var first, ..])
            ShowLarge(first);
    }

    internal ComikeBrowser Browser => browser;
}
