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
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Collect.Ui;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MenuItem = System.Windows.Controls.MenuItem;

namespace MediaShelf.App.Collect;

/// <summary>日・ホールのタブ（数は絞り込みに合わせて変わる）。日のタブの右端は「振り返り」。</summary>
public sealed partial class ComikeTab(int day, string key, string text) : ObservableObject
{
    public int Day { get; } = day;
    public string Key { get; } = key;
    public string Text { get; } = text;

    /// <summary>「振り返り」（日ではない。数は出さない）。</summary>
    public bool IsReview { get; init; }

    /// <summary>出さないもの（1 日だけの催しの「すべての日」）。</summary>
    public bool IsHidden { get; init; }

    [ObservableProperty]
    public partial int Count { get; set; }

    /// <summary>もう終わった日（淡く出す）。</summary>
    [ObservableProperty]
    public partial bool IsPast { get; set; }
}

/// <summary>「すべての日」で、日の変わり目に置く見出し。</summary>
public sealed record ComikeDayRow(string Text);

/// <summary>サークルのページ（公式カタログ・コミケラボ・pixiv など）。</summary>
public sealed record ComikeSite(string Kind, string Label, string Url, bool IsCurrent = false)
{
    /// <summary>作者のアカウントとしての形（見出しの丸い印になる）。公式カタログ・コミケラボ・お品書きを探すページは null。</summary>
    public AccountRef? Account { get; init; }
}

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

    /// <summary>絵の枠の縦横の比（公式のサークルカットの形）。</summary>
    const double CutRatio = 1.42;

    readonly ShellViewModel shell;
    readonly Store store;
    readonly string root;
    readonly Action<string> status;
    readonly Action<string> openInCollect;
    readonly Action<string> openArtist;
    readonly Func<ComikeFiles, ComikeThumbnails> createThumbnails;
    readonly Func<DateOnly> clock; // 今日の日付
    readonly ComikeBrowser browser;
    readonly DispatcherTimer searchTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };

    /// <summary>打ち終わるのを待っていて、まだ探していない（テストで待つため）。</summary>
    internal bool IsSearchWaiting => searchTimer.IsEnabled;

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
    /// <param name="today">今日の日付（テストでは、決めた日に替える）。</param>
    /// <param name="loadFace">作者のアイコンを読む（作者別と同じもの）。</param>
    public ComikePage(ShellViewModel shell, Store store, string root, Action<string> status, Func<Task<CoreWebView2Environment?>> environment,
        Action<string> openInCollect, Action<string> openArtist, Func<ComikeFiles, ComikeThumbnails>? thumbnails = null, Func<DateOnly>? today = null, Action<CreatorFace>? loadFace = null)
    {
        this.loadFace = loadFace;
        this.shell = shell;
        this.store = store;
        this.root = root;
        this.status = status;
        this.openInCollect = openInCollect;
        this.openArtist = openArtist;
        createThumbnails = thumbnails ?? ComikeThumbnails.For;
        clock = today ?? (() => DateOnly.FromDateTime(DateTime.Today));
        comike = FirstEvent();
        files = new ComikeFiles(root, comike.Id);
        this.thumbnails = createThumbnails(files);

        loading = true;
        InitializeComponent();
        loading = false;

        largeZoom = new Views.PictureZoom(LargeArea, LargeImage);
        foreach (var box in new[] { ResultBox, LargeResult })
        {
            box.Changed += SetResult;
            box.VisitedPressed += entry => SetVisited(entry, !entry.IsVisited);
            box.ShopOpened += OpenPage;
        }
        ResultBox.Finished += FocusInside;
        LargeResult.Finished += () => LargePane.Focus();
        browser = new ComikeBrowser(status, environment);
        BrowserHost.Child = browser;
        browser.PageChanged += () => { UpdateSiteBar(); FollowTweet(); };
        browser.LeavingBack += LeaveSite;
        browser.ImagePicked += (image, kind, source) =>
        {
            if ((tweets is null ? selected : tweetEntry) is not { } entry)
                status("先にサークルを選んでください。");
            else
                AddPicture(entry, kind, image, source);
        };
        Map.PicturesOf = entry => new ItemsControl
        {
            ItemsSource = entry.Slots.Where(s => s.Kind != ComikePictureKind.Cut).ToList(), ItemTemplate = (DataTemplate)Resources["TipSlot"], Focusable = false,
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel))),
        };
        TopBar.PreviewKeyDown += OnPageKeyDown; // 上の段は、画面の上の段へ移してある
        ScopePopup.Closed += (_, _) => closedAt = Environment.TickCount64;
        HallPopup.Closed += (_, _) => closedAt = Environment.TickCount64;
        tweetTimer.Tick += (_, _) => _ = LookAtTweetAsync();
        PreviewKeyDown += OnPageKeyDown;
        PreviewMouseLeftButtonDown += OnPagePress;
        Map.CircleClicked += entry => Select(entry);
        PlaceMap.PicturesOf = Map.PicturesOf;
        PlaceMap.CircleClicked += entry => Select(entry);
        PlaceMap.MouseRightButtonUp += (_, e) => { if (PlaceMap.EntryAt(e.GetPosition(PlaceMap)) is { } entry) { Select(entry); OpenMenu(entry, PlaceMap); e.Handled = true; } };
        Map.CircleOpened += entry => { Select(entry); Map.ZoomTo(entry); };
        Map.MouseRightButtonUp += (_, e) => { if (Map.EntryAt(e.GetPosition(Map)) is { } entry) { Select(entry); OpenMenu(entry, Map); e.Handled = true; } };
        searchTimer.Tick += (_, _) =>
        {
            searchTimer.Stop();
            var back = LookBack();
            ShowCircles();
            largeList = [];
            if (SearchBox.Text.Length == 0 && selected is not null && shown.Contains(selected))
                ScrollToCard(selected);
            else
                ScrollToFirst(); // 見つけたものが、前に送った所の上に隠れないように
            if (back)
                SelectFromShown();
            else if (SearchBox.Text.Length > 0)
                SelectOnly();
        };
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.BlurStrength) or nameof(ShellViewModel.RevealOnHover))
                OnBlurChanged();
            else if (e.PropertyName == nameof(ShellViewModel.WantedEvent) && shell.WantedEvent is not null && IsVisible)
                _ = ReloadAsync();
        };
        ownTimer.Tick += (_, _) => RefreshOwn();
        shell.WorksChanged += WaitForOwn;
        shell.AuthorsRebuilt += (_, _) => WaitForOwn();
        // 開くたびに読み直す（作者別で登録を変えたあとなど）
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
                _ = ReloadAsync();
            else
                SaveMemo();
            WatchTweet();
            ShowInside();
        };
        Loaded += (_, _) => WatchWindow();
        ShowEventParts();
        ShowDetail();
    }

    Window? window;

    /// <summary>ほかの窓から戻ったときに、スマホで付けた印を取り込む（2026-12-27。前は、開いたままだと出なかった）。</summary>
    void WatchWindow()
    {
        if (Window.GetWindow(this) is not { } now || ReferenceEquals(now, window))
            return;
        if (window is not null)
            window.Activated -= OnWindowActivated;
        window = now;
        window.Activated += OnWindowActivated;
    }

    void OnWindowActivated(object? sender, EventArgs e) => _ = RefreshAsync();

    /// <summary>お気に入りか回る順の決め方が、外で（スマホから）変わっていたら読み直す。</summary>
    internal async Task RefreshAsync()
    {
        if (!loaded || !IsVisible && window is not null || tweets is not null)
            return;
        var current = files;
        (List<ComikeFavorite> Favorites, Dictionary<string, string> Plan) saved;
        try { saved = await Run(() => (store.GetComikeFavorites(current.EventId), store.GetComikePlan(current.EventId))); }
        catch (Microsoft.Data.Sqlite.SqliteException) { return; } // 次に戻ったときに、もう一度見る
        if (!ReferenceEquals(current, files) || tweets is not null)
            return;
        var same = saved.Plan.Count == plan.Count && saved.Plan.All(p => plan.GetValueOrDefault(p.Key) == p.Value) && saved.Favorites.Count == favorites.Count
            && saved.Favorites.All(f => entries.GetValueOrDefault(f.Circle.Id) is { } e && e.Priority == f.Priority && e.IsVisited == f.VisitedAt is not null && !Differs(e.Memo, f.Memo) && !Differs(e.Buys, f.Buys));
        if (!same || dayFor != clock())
            await ReloadAsync();
    }

    // ───────────── 催し ─────────────

    /// <summary>選べる催し（この PC にある回と、お気に入りのある回。これから開かれるものが先）。</summary>
    internal IReadOnlyList<ComikeEvent> EventsNow()
    {
        var today = clock();
        var events = ComikeFiles.EventsIn(root, today).ToList();
        foreach (var id in store.GetComikeEvents().Append(DefaultEvent))
            if (!events.Exists(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                events.Add(new ComikeFiles(root, id).Info);
        return ComikeFiles.Sorted(events, today);
    }

    /// <summary>はじめに見せる回（決まりは <see cref="ComikeFiles.First"/>。スマホも同じ）。</summary>
    ComikeEvent FirstEvent()
    {
        var saved = store.GetComikeEvents().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ComikeFiles.First(EventsNow(), clock(), e => saved.Contains(e.Id), e => new ComikeFiles(root, e.Id).HasData) ?? Comike.Event(DefaultEvent);
    }

    /// <summary>回の名前・日とホールのタブ・コミケだけの部品を、今の回に合わせる。</summary>
    void ShowEventParts()
    {
        loading = true;
        var reviewing = Reviewing; // 同じ回のデータを取り直しただけなら、そのまま
        days = [new(0, "", "すべての日") { IsHidden = comike.DayCount == 1 }, .. Enumerable.Range(1, comike.DayCount).Select(d => new ComikeTab(d, "", comike.DayCount == 1 ? "サークル" : comike.DayText(d))), // 1 日だけなら、日付は回の名前の横にある
            new(-1, "", "振り返り") { IsReview = true }];
        halls = [new(0, "", "すべて"), .. comike.Halls.Select(h => new ComikeTab(0, h.Key, h.Name.Replace("ホール", "")))];
        DayTabs.ItemsSource = days;
        dayBefore = Math.Clamp(comike.DayFor(clock()) ?? 1, 1, comike.DayCount);
        DayTabs.SelectedItem = reviewing ? days[^1] : days[dayBefore]; // 0 は「すべての日」
        backToAllDays = backToAllHalls = false;
        HallTabs.ItemsSource = halls;
        HallTabs.SelectedIndex = 0;
        genre = original = null;
        loading = false;
        if (before is { } seen)
        {
            before = seen with { Day = Day, Hall = "" }; // 日とホールは、回ごとに違う
            if (SearchBox.Text.Trim().Length == 0)
            {
                Look(before); // ジャンルの寄り道は、ここで終わる
                before = null;
            }
        }
        EventText.Text = comike.Title;
        EventNote.Text = comike.DayCount == 1 ? string.Join("　", new[] { comike.DateText(1), comike.Venue }.Where(t => !string.IsNullOrEmpty(t))) : "";
        EventNote.Visibility = EventNote.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PlaceNote.Visibility = MapNote.Visibility = OfficialMap.Visibility = comike.IsComike ? Visibility.Collapsed : Visibility.Visible;
        browser.OffersCut = comike.IsComike;
        SaveCutButton.Visibility = SaveNextButton.Visibility = comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>回の名前を押した: ほかの催しへ切り替える・催しを足す。</summary>
    void OnEvents(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = EventButton, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };
        var today = clock();
        var (last, over) = (false, false);
        var mail = store.CountComikeMissing(); // 終わった回にも、まだ手に入れていないものがあるか分かるように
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
            var note = (new ComikeFiles(root, item.Id).HasData ? "" : "（一覧はまだ）") + (mail.GetValueOrDefault(item.Id) is > 0 and var left ? $"　買えなかった {left}" : "");
            menu.Items.Add(Item($"{item.Title}　{item.DateSpan}{note}".TrimEnd('　'), () => ChangeEvent(item.Id), isChecked: item.Id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase)));
        }
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("イベントを足す…", () => EditEvent(null)));
        var look = Item("近いイベントを今すぐ調べる", () => _ = LookForEventsAsync());
        look.ToolTip = string.Join("・", EventFinder.Series.Select(s => s.Name)) + " の次の回と、サークルの一覧を調べます";
        menu.Items.Add(look);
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
        status("近いイベントを調べています…");
        var check = await shell.LookForEventsAsync(force: true, CancellationToken.None);
        status((check.Added.Count > 0 ? $"{string.Join("・", check.Added.Select(e => e.Title))}を足しました。" : "")
            + (check.Listed.Count > 0 ? $"{string.Join("・", check.Listed.Select(e => $"{e.Title}（{e.CircleCount:N0} サークル）"))}の一覧を取りました。" : check.Failed.Count == 0 && check.Added.Count == 0 ? "新しい一覧は、まだ公開されていません。" : "")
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
            if (Directory.Exists(folder))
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

    // ───────────── 大きさ ─────────────

    public static readonly DependencyProperty HasRowMarksProperty = DependencyProperty.Register(nameof(HasRowMarks), typeof(bool), typeof(ComikePage), new PropertyMetadata(true));

    /// <summary>一覧の行に ◎○△ を出す（左の列が細いと、場所の字が欠けるので出さない）。</summary>
    public bool HasRowMarks { get => (bool)GetValue(HasRowMarksProperty); private set => SetValue(HasRowMarksProperty, value); }

    public static readonly DependencyProperty DimsVisitedProperty = DependencyProperty.Register(nameof(DimsVisited), typeof(bool), typeof(ComikePage), new PropertyMetadata(true));

    /// <summary>回ったサークルの行を淡くする（振り返りは、どれも回ったものなので淡くしない）。</summary>
    public bool DimsVisited { get => (bool)GetValue(DimsVisitedProperty); private set => SetValue(DimsVisitedProperty, value); }

    public static readonly DependencyProperty ShotHeightProperty = DependencyProperty.Register(nameof(ShotHeight), typeof(double), typeof(ComikePage), new PropertyMetadata(220d));

    /// <summary>詳しい欄に並べる絵の、段の高さの目安。</summary>
    public double ShotHeight { get => (double)GetValue(ShotHeightProperty); private set => SetValue(ShotHeightProperty, value); }

    public static readonly DependencyProperty RevealOnHoverProperty = DependencyProperty.Register(nameof(RevealOnHover), typeof(bool), typeof(ComikePage), new PropertyMetadata(false));

    public bool RevealOnHover { get => (bool)GetValue(RevealOnHoverProperty); private set => SetValue(RevealOnHoverProperty, value); }

    /// <summary>詳しい欄は、上から 1 列。絵の高さと、顔の大きさだけを幅に合わせる（顔と名前は、作者別の見出しと同じ大きさ）。</summary>
    void OnDetailSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        var width = e.NewSize.Width;
        ShotHeight = width >= 900 ? 260 : width >= 480 ? 220 : 180;
        PlaceMap.Height = width >= 480 ? 240 : 200;
        DetailFace.Width = DetailFace.Height = width >= 860 ? 126 : width >= 480 ? 88 : 64;
        NameText.FontSize = width >= 480 ? 26 : 19;
        var beside = width >= 680; // 種類の札の横に、ボタンが入る
        DockPanel.SetDock(ShotButtons, beside ? Dock.Right : Dock.Bottom);
        ShotButtons.Margin = new Thickness(beside ? 12 : 0, 0, 0, 0);
    }

    /// <summary>日のタブが横に入らない幅では、下の段に出す。</summary>
    void OnTopBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var narrow = e.NewSize.Width < 1000;
        Fold(DaysBeside, DaysBelow, narrow);
        // 横に数を置くと、絞り込みの札が 4 段にも 5 段にもなって一覧が隠れるので、狭ければ数を下の行へ
        DockPanel.SetDock(ShownText, narrow ? Dock.Bottom : Dock.Right);
        ShownText.Margin = narrow ? new Thickness(2, 6, 0, 0) : new Thickness(12, 0, 2, 0);
    }

    /// <summary>ページの切り替え（公式カタログ・pixiv・X など）も同じ。</summary>
    void OnSiteBarSizeChanged(object sender, SizeChangedEventArgs e) => Fold(SitesBeside, SitesBelow, e.NewSize.Width < 860);

    /// <summary>同じ部品を、横（beside）か下の段（below）に置く。</summary>
    static void Fold(Decorator beside, Decorator below, bool narrow)
    {
        var (from, to) = narrow ? (beside, below) : (below, beside);
        if (from.Child is not { } part)
            return;
        from.Child = null;
        to.Child = part;
        below.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
    }

    /// <summary>左の一覧と右の欄の幅を、窓に合わせる。</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        FitLarge();
        if (!info.WidthChanged)
            return;
        ShowPane();
    }

    /// <summary>地図で、ホールの一覧の代わりに詳しい欄を出している（一覧では、いつも出している）。</summary>
    bool detailOpen;

    /// <summary>右の欄に出すもの：選んだサークル・地図のホールの一覧・ツイートの絵の分け先。一覧では右を広く、地図とサイトでは真ん中を広く使う。</summary>
    void ShowPane()
    {
        var mode = Mode;
        var ready = FilterPanel.Visibility == Visibility.Visible;
        var tweet = mode == View.Site && tweets is not null;
        var shelf = !tweet && mode is View.Cuts or View.Map;
        var bulk = shelf && bulkOpen;
        var detail = !tweet && !bulk && selected is not null && (mode == View.Site || ready && (mode == View.Cuts || detailOpen && mode == View.Map));
        var list = !detail && !bulk && mode == View.Map && MapPane.Visibility == Visibility.Visible;
        TweetPane.Visibility = tweet ? Visibility.Visible : Visibility.Collapsed;
        DetailPane.Visibility = detail ? Visibility.Visible : Visibility.Collapsed;
        MapListPane.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
        DetailClose.Visibility = mode == View.Map ? Visibility.Visible : Visibility.Collapsed;
        BulkPane.Visibility = bulk ? Visibility.Visible : Visibility.Collapsed;
        ShowSaveHint();
        ShowPlaceMap();
        if (mode == View.Cuts && (detail || bulk))
        {
            var width = Math.Round(Math.Clamp(ActualWidth * 0.26, 260, 340)); // 作者別の一覧は 260
            CenterColumn.Width = new GridLength(width);
            HasRowMarks = width >= 300;
            DetailColumn.Width = new GridLength(1, GridUnitType.Star);
            return;
        }
        CenterColumn.Width = new GridLength(1, GridUnitType.Star);
        // サイトでは、投稿を開いても閉じても、ページの幅を変えない
        DetailColumn.Width = new GridLength(tweet || detail && mode == View.Site ? ActualWidth < 900 ? 330 : 420 : !detail && !list && !bulk ? 0 : ActualWidth < 900 ? 296 : ActualWidth < 1500 ? 340 : 400);
    }

    /// <summary>X か pixiv を開いていて、まだ投稿を開いていないときに、保存のしかたを書く。</summary>
    void ShowSaveHint()
    {
        var host = Mode == View.Site && tweets is null && Uri.TryCreate(browser.Url, UriKind.Absolute, out var url) ? url.Host : "";
        var pixiv = host.EndsWith("pixiv.net", StringComparison.OrdinalIgnoreCase);
        SaveHint.Visibility = pixiv || host is "x.com" or "twitter.com" ? Visibility.Visible : Visibility.Collapsed;
        SaveShown.Visibility = !pixiv && selected is { } entry && XOf(entry).Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveHintText.Text = pixiv ? "左の画面で作品を押して開くと、ここに絵と「保存」が出ます。"
            : SaveShown.Visibility == Visibility.Visible ? "左に出ている本人の投稿から、お品書きと新刊の絵をまとめて入れられます。1 件ずつ見て入れるときは、左の画面で投稿を押してください。"
            : "左の画面で投稿を押して開くと、ここに絵と「保存」が出ます。";
    }

    void OnDetailClose(object sender, RoutedEventArgs e)
    {
        detailOpen = false;
        ShowPane();
        ShowMapList();
    }

    void OpenDetail(ComikeEntry entry)
    {
        (detailOpen, bulkOpen) = (true, false);
        Select(entry);
        ShowPane();
    }

    // ───────────── 開く札（範囲・ホール） ─────────────

    long closedAt;

    /// <summary>ボタンを押して閉じたときに、すぐまた開かないようにする。</summary>
    void Open(Popup popup) => popup.IsOpen = Environment.TickCount64 - closedAt > 250;

    void OnScope(object sender, RoutedEventArgs e) => Open(ScopePopup);

    void OnHallPick(object sender, RoutedEventArgs e) => Open(HallPopup);

    // ───────────── 読み込み ─────────────

    /// <summary>お気に入り・作者・コミケラボのデータを裏で読み、画面に出す。</summary>
    public async Task ReloadAsync()
    {
        var written = SaveTexts(); // 書いている途中の文を、読み直した中身で消さない
        var version = ++reloadVersion;
        var wanted = shell.TakeWantedEvent();
        if (wanted is { Event: var id } && !id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase))
            SwitchTo(id);
        else if (files.IsInfoOld)
            SwitchTo(comike.Id); // 裏で調べて、日付かホールが決まった
        var (current, have, haveAt, havePeople) = (files, circles, circlesAt, people);
        Loading.Text = "読み込んでいます…";
        Loading.IsActive = !loaded;
        Dictionary<string, string> prepared = [];
        var waiting = 0;
        (List<ComikeFavorite> Favorites, List<CreatorSummary> Creators, IReadOnlyList<ComikeCircle> Circles, DateTime? At, List<(CreatorSummary Creator, ComikeCircle Circle)> Attending, Dictionary<(ComikePictureKind, long), int> Counts, ComikeSamePeople People) data;
        try
        {
            data = await Run(() =>
            {
                var at = current.ChangedAt;
                prepared = store.GetComikePlan(current.EventId);
                waiting = current.ReadPosts().Values.Sum(posts => posts.Values.Count(w => w));
                var (saved, creators, all) = (store.GetComikeFavorites(current.EventId), store.GetCreators(), at is not null && (have.Count == 0 || at != haveAt) ? current.LoadCircles() : have);
                return (saved, creators, all, at, ComikeCreators.Attending(creators, all.Count > 0 ? all : [.. saved.Select(f => f.Circle)], store.GetWrongEventLinks(current.EventId)), current.CountPictures(),
                    ReferenceEquals(all, havePeople.Circles) ? havePeople : new ComikeSamePeople(all));
            });
            // 読んでいる間にこの画面で書いた文と押した印は、読んだものに入っていない
            while (version == reloadVersion && ReferenceEquals(current, files) && SaveTexts() is var now && now != written)
            {
                written = now;
                (data.Favorites, prepared) = await Run(() => (store.GetComikeFavorites(current.EventId), store.GetComikePlan(current.EventId)));
            }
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
        (plan, people) = (prepared, data.People);
        if (wanted is not null)
            (ShowKnown.IsChecked, SearchBox.Text) = (true, "");
        circlesAt = data.At;
        pictureCounts = data.Counts;
        Apply(data.Favorites, data.Creators, data.Circles, data.Attending);
        Loading.IsActive = false;
        if (waiting > 0 && waiting != phonePosts)
            status($"スマホで登録した投稿が {waiting:N0} 件あります。右上の「…」の「スマホで登録した {waiting:N0} 件の絵を保存」で、絵を入れられます。");
        phonePosts = waiting;
        if (wanted is { Circle: { } circle } && circles.FirstOrDefault(c => c.Id == circle) is { } found)
            ShowPlace(EntryOf(found));
    }

    /// <summary>前に読んだときの、スマホで登録した投稿の数（同じ知らせを何度も出さない）。</summary>
    int phonePosts;

    /// <summary>この画面から、印・買えたかの記録・メモ・回る順の決め方を書き込んだ回数。</summary>
    int writes;

    /// <summary>書いている途中の文を入れる。返すのは、それまでに書き込んだ回数。</summary>
    int SaveTexts()
    {
        SaveMemo();
        return writes;
    }

    /// <summary>裏で読む（画面のスレッドでないテストでは、その場で）。</summary>
    static Task<T> Run<T>(Func<T> read) => SynchronizationContext.Current is DispatcherSynchronizationContext ? Task.Run(read) : Task.FromResult(read());

    /// <summary>作者のページの札から来た：一覧の、その人の日で見せる（机は、詳しい欄の地図に出る）。</summary>
    void ShowPlace(ComikeEntry entry)
    {
        GoTo(View.Cuts);
        if (Reviewing)
            SetReview(false);
        GoToOther(entry);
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
            (entry.Priority, entry.Creator, entry.Memo, entry.Buys, entry.IsVisited, entry.VisitedAt) = (null, null, null, null, false, null);
        favorites = [];
        foreach (var favorite in saved)
        {
            var entry = EntryOf(byId.GetValueOrDefault(favorite.Circle.Id) ?? favorite.Circle); // お気に入りに入れたときより、今の一覧の中身が新しい
            (entry.Priority, entry.Memo, entry.Buys, entry.IsVisited, entry.VisitedAt) = (favorite.Priority, favorite.Memo, favorite.Buys, favorite.VisitedAt is not null, favorite.VisitedAt);
            entry.Creator = favorite.CreatorId is { } id && byCreator.GetValueOrDefault(id) is { } linked && ComikeCreators.IsOwn(linked, favorite.Circle) ? linked : null;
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
        {
            FollowToday();
            ShowCircles();
        }
        ShowDetail();
        ShowLargeBar();
        if (Mode == View.Map)
            ShowMap();
    }

    ComikeEntry EntryOf(ComikeCircle circle)
    {
        if (!entries.TryGetValue(circle.Id, out var entry))
            entries[circle.Id] = entry = new ComikeEntry(circle, LoadSlot, FaceOf, OtherDaysOf);
        return entry;
    }

    /// <summary>日のタブを、いつの日付で選んだか。</summary>
    DateOnly dayFor;

    /// <summary>初めて開いたとき：開催中なら今日（休みの日なら次の開催日）、始まる前と終わったあとは、お気に入りのある最初の日。</summary>
    void SelectFirstDay()
    {
        dayFor = clock();
        ShowPastDays();
        dayBefore = Math.Clamp(comike.DayFor(dayFor) ?? favorites.Select(f => f.Circle.Day).DefaultIfEmpty(1).Min(), 1, comike.DayCount);
        if (!Reviewing)
            PickDay(dayBefore);
    }

    /// <summary>前の日から開いたままなら、今日のタブへ移る（自分で選んだ「すべての日」と、寄り道の途中は、そのまま）。</summary>
    void FollowToday()
    {
        var today = clock();
        if (dayFor == today)
            return;
        dayFor = today;
        ShowPastDays();
        if (comike.DayFor(today) is not { } day)
            return;
        if (Reviewing)
            dayBefore = dayBefore == 0 ? 0 : day;
        else if (before is { Day: not 0 } seen)
            before = seen with { Day = day };
        else if (before is null && Day != 0)
            PickDay(day);
    }

    void ShowPastDays()
    {
        foreach (var tab in days)
            tab.IsPast = comike.IsPast(tab.Day, dayFor);
    }

    // ───────────── 絞り込みと一覧 ─────────────

    enum View { Cuts, Map, Site, Genres }

    /// <summary>一覧・地図の上に開いているもの（サイトかジャンルの表。閉じると、下のものに戻る）。</summary>
    View? over;

    View Mode => over ?? (MapMode.IsChecked == true ? View.Map : View.Cuts);

    /// <summary>選んでいる日（0 は、すべての日。振り返りは、どの日のものもまとめて出す）。</summary>
    int Day => DayTabs.SelectedItem is not ComikeTab tab ? 1 : !tab.IsReview ? tab.Day : comike.DayCount > 1 ? 0 : 1;

    /// <summary>「すべての日」から配置図へ移った（図は 1 日ずつなので日を選び、戻ったら「すべての日」に返す）。</summary>
    bool backToAllDays;

    /// <summary>「すべて」のホールから配置図へ移った（図は 1 ホールずつなのでホールを選び、戻ったら「すべて」に返す）。</summary>
    bool backToAllHalls;

    string Hall => Reviewing ? "" : (HallTabs.SelectedItem as ComikeTab)?.Key ?? "";

    /// <summary>選んでいる範囲のサークル。</summary>
    IEnumerable<ComikeEntry> InScope => ShowEverything.IsChecked == true ? circles.Select(EntryOf) : ShowKnown.IsChecked == true ? known : favorites;

    IEnumerable<ComikeEntry> Source => Reviewing ? favorites : InScope;

    /// <param name="visitedToo">「まだ回っていないだけ」を見ない（全部回ったのか、もとからいないのかを分けるため）。</param>
    bool PassesMark(ComikeEntry entry, bool visitedToo = false) => Reviewing ? GroupOf(entry) is not null : PassesFilter(entry, visitedToo);

    bool PassesFilter(ComikeEntry entry, bool visitedToo = false)
    {
        if (OnlyNoMenu.IsChecked == true && Has(entry, ComikePictureKind.Menu) || OnlyNotVisited.IsChecked == true && entry.IsVisited && !visitedToo)
            return false;
        var (must, want, maybe) = (OnlyMust.IsChecked == true, OnlyWant.IsChecked == true, OnlyMaybe.IsChecked == true);
        if (genre is not null && entry.Circle.Genre != genre || original is not null && !entry.Circle.Originals.Contains(original))
            return false;
        return !(must || want || maybe) || entry.Priority switch { ComikePriority.Must => must, ComikePriority.Want => want, ComikePriority.Maybe => maybe, _ => false };
    }

    /// <summary>絞り込みに合うサークルを、日・ホールの数と一覧・カード・配置図に出す。</summary>
    void ShowCircles()
    {
        var words = ComikeEntry.WordsOf(SearchBox.Text);
        DimsVisited = !Reviewing;
        var matched = Source.Where(e => PassesMark(e) && e.Matches(words)).ToList();
        ScopeText.Text = ShowEverything.IsChecked == true ? "すべて" : ShowKnown.IsChecked == true ? "作者別の人" : "お気に入り";
        ShowFavorites.Content = $"お気に入り {favorites.Count:N0}";
        ShowKnown.Content = $"作者別の人 {known.Count:N0}";
        ShowEverything.Content = circles.Count > 0 ? $"すべて {circles.Count:N0}" : "すべて";
        ShowEverything.IsEnabled = circles.Count > 0;
        GenreButton.Visibility = HasGenres && !Reviewing ? Visibility.Visible : Visibility.Collapsed;
        GenreText.Text = genre ?? original ?? "ジャンル";
        GenreButton.Tag = genre is not null || original is not null; // 絞り込んでいるときは、青い枠
        var onDays = Reviewing ? InScope.Where(e => PassesFilter(e) && e.Matches(words)).ToList() : matched; // 日のタブの数は、押したら出る数
        foreach (var tab in days)
            tab.Count = tab.Day == 0 ? onDays.Count : onDays.Count(e => e.Circle.Day == tab.Day);
        var today = Day == 0 ? [.. matched.OrderBy(e => e.Circle.Day)] : matched.Where(e => e.Circle.Day == Day).ToList();
        foreach (var tab in halls)
            tab.Count = tab.Key.Length == 0 ? today.Count : today.Count(e => e.Circle.Hall == tab.Key);

        HallText.Text = Hall.Length == 0 ? "ホール" : halls.First(h => h.Key == Hall).Text;
        HallPick.Tag = Hall.Length > 0;
        matches = matched;
        if ((largeEntry ?? selected) is { } seen && shown.Contains(seen))
            largeList = shown;
        shown = Hall.Length == 0 ? today : [.. today.Where(e => e.Circle.Hall == Hall)];
        if (Reviewing)
            shown = [.. shown.OrderBy(GroupOf)]; // 見出しの順。↑ ↓ でも、見えている順に移る
        ShowTotals();
        ShowCards();
        ShowEmpty();
        ShowCount();
        if (Mode == View.Map)
            ShowMap();
        ShowGenres();
    }

    void ShowCards()
    {
        IReadOnlyList<object>? rows = Mode != View.Cuts ? null
            : Reviewing ? shown.Count == 0 ? shown : ReviewRows()
            : Day != 0 || comike.DayCount == 1 ? shown
            : shown.GroupBy(e => e.Circle.Day).SelectMany(day => day.Prepend<object>(new ComikeDayRow($"{comike.DayText(day.Key)}　{day.Count():N0} サークル"))).ToList();
        // 並びが同じなら入れ替えない（印を 1 つ付けるたびに、行を作り直して、見ていた所とキーの行き先を失わないように）
        if (rows is null || Cards.ItemsSource is not IReadOnlyList<object> now || now.Count != rows.Count || !now.SequenceEqual(rows))
            Cards.ItemsSource = rows;
    }

    /// <summary>右上の数：サークル・お品書き・回った数（今出しているサークルの分）。使った額と買えた数は、一覧の上（<see cref="ShowDayTotal"/>）。</summary>
    void ShowTotals()
    {
        var visited = shown.Count(e => e.IsVisited);
        ShowDayTotal();
        ShownText.Text = $"{shown.Count:N0} サークル　うち、お品書きあり {shown.Count(e => Has(e, ComikePictureKind.Menu)):N0}"
            + (visited > 0 ? $"　回った {visited:N0}" : "");
    }

    /// <summary>左下の数（お気に入りと、カットを保存した数）。</summary>
    void ShowCount() => shell.ComikeCountText = favorites.Count == 0 ? comike.Title
        : !comike.IsComike ? $"{comike.Title}　お気に入り {favorites.Count:N0}" : $"{comike.Id}　お気に入り {favorites.Count:N0}・カット {favorites.Count(f => Has(f, ComikePictureKind.Cut)):N0}";

    void ShowEmpty()
    {
        var mode = Mode;
        var noPlaces = !comike.IsComike && circles.Count > 0 && mode == View.Map && MapOf(MapHall()) is null;
        var companies = comike.IsComike && mode == View.Map && files.HasData && Hall == Comike.Company.Key;
        var needsMap = mode == View.Map && (!files.HasData || noPlaces || companies);
        var nothing = loaded && favorites.Count == 0 && circles.Count == 0;
        var none = loaded && mode == View.Cuts && shown.Count == 0;
        var noCompanies = Hall == Comike.Company.Key && !circles.Any(ComikeCompanies.IsCompany);
        EmptyPane.Visibility = loaded && (nothing || needsMap || none) && mode is not (View.Site or View.Genres) ? Visibility.Visible : Visibility.Collapsed;
        ListFrame.Visibility = Cards.Visibility = mode == View.Cuts && shown.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MapPane.Visibility = mode == View.Map && !needsMap ? Visibility.Visible : Visibility.Collapsed;
        SitePane.Visibility = mode == View.Site ? Visibility.Visible : Visibility.Collapsed;
        GenrePane.Visibility = mode == View.Genres ? Visibility.Visible : Visibility.Collapsed;
        // ジャンルの表は、この回の全部を数える。日・ホールと絞り込みは効かないので、淡色にして残す
        FilterPanel.IsEnabled = mode != View.Genres;
        ScopeButton.Opacity = HallPick.Opacity = GenreButton.Opacity = DayTabs.Opacity = mode == View.Genres ? 0.45 : 1;
        DayTabs.IsHitTestVisible = mode != View.Genres; // ListBox は、使えなくすると地が白くなる
        KeyboardNavigation.SetTabNavigation(DayTabs, mode == View.Genres ? KeyboardNavigationMode.None : KeyboardNavigationMode.Once);
        SearchBox.Tag = mode == View.Genres ? "ジャンルや原作の名前" : "サークル・作者・場所";
        Links.Visibility = mode == View.Site ? Visibility.Collapsed : Visibility.Visible; // 同じ切り替えが、開いたページの上にある
        SiteCloseText.Text = LeaveText;
        ShowInside();
        ModeButtons.Tag = mode is View.Site or View.Genres;
        FilterPanel.Visibility = ModeButtons.Visibility = nothing && mode != View.Site ? Visibility.Collapsed : Visibility.Visible;
        TabsRow.Visibility = mode == View.Site ? Visibility.Collapsed : Visibility.Visible; // 開いたページを広く見せる
        ShownText.Visibility = mode is View.Cuts or View.Map && !nothing && !Reviewing ? Visibility.Visible : Visibility.Collapsed;
        ReviewNote.Visibility = Reviewing ? Visibility.Visible : Visibility.Collapsed;
        ScopeButton.Visibility = Reviewing ? Visibility.Collapsed : Visibility.Visible;
        foreach (var mark in Marks)
            mark.Visibility = ScopeButton.Visibility; // 振り返りは、付けたものを全部出す
        DayTabs.Visibility = DaysBelow.Visibility = nothing ? Visibility.Collapsed : Visibility.Visible;
        HallPick.Visibility = comike.Halls.Count > 1 && !nothing && !Reviewing ? Visibility.Visible : Visibility.Collapsed;
        ShowPane();
        ShowOthersBar();
        EmptyImport.Visibility = nothing && comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        EmptyFetch.Visibility = comike.IsComike && !nothing && needsMap && !companies ? Visibility.Visible : Visibility.Collapsed;
        EmptyLabo.Visibility = nothing && comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        EmptyOfficial.Visibility = !comike.IsComike && (nothing || needsMap) && OfficialPage is not null ? Visibility.Visible : Visibility.Collapsed;
        ShowJumps(loaded && shown.Count == 0 && !nothing && !needsMap && !noCompanies && mode is View.Cuts or View.Map); // 前に探した言葉の数を、下の文に使わないように、先に
        (EmptyTitle.Text, EmptyText.Text) =
            nothing && !comike.IsComike ? ("サークルの一覧は、まだありません", comike.Series is null ? "右上の「…」の「このイベントを直す」で、一覧のページの URL か、写した文字を入れてください。"
                : !EventFinder.FindsList(comike.Series) ? "この催しの一覧は、ログインの要るカタログにだけ載るので、自動では取れません。\n右上の「…」の「このイベントを直す」で、写した文字を入れると、ここに並びます。"
                : "主催者のページに公開されたら、自動で取ります。\n開催の 100 日前から、1 日に 1 回調べます。")
            : companies ? ("企業ブースの地図はありません", "場所のデータがありません。ブース番号は一覧に出しています。\n場所は、公式の配置図で確かめてください。")
            : noPlaces ? ("場所は、まだ決まっていません", "一覧に場所（A01a など）が入ったら、地図を描きます。")
            : nothing && comike.Series is not null && !files.HasData ? ("サークルの一覧は、まだ取れていません", "コミケラボ（非公式）に出たら、自動で取ります。1 日に 1 回調べます。\n近くなっても出ないときは、上の回の名前の「イベントを足す…」で、写した一覧からも入れられます。")
            : nothing ? ("行きたいサークルを取り込みます", "コミケラボ（非公式）で入れたお気に入りの PDF を選ぶと、日とホールごとに並べ、配置図に場所を出します。")
            : needsMap ? ("配置図のデータがまだありません", "コミケラボから、配置図とサークルの一覧を取ります。1 回だけで、あとはこの PC のものを使います。")
            : noCompanies ? ("企業ブースの一覧がまだありません", "「お役立ち情報」の「探す」で企業ブース一覧のページを読むと、ここに並びます。")
            : NoneText();
    }

    void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (loading)
            return;
        searchTimer.Stop();
        searchTimer.Start();
    }

    void OnScopeChanged(object sender, RoutedEventArgs e)
    {
        if (IsInitialized)
            ScopePopup.IsOpen = false;
        if (!loading)
            before = null; // 自分で範囲を選んだ
        FilterChanged();
    }

    void OnMarkFilter(object sender, RoutedEventArgs e) => FilterChanged();

    void OnDayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || !IsInitialized)
            return;
        if (Reviewing)
        {
            PickTab(e.RemovedItems.OfType<ComikeTab>().FirstOrDefault() ?? days[dayBefore]); // 開いているもの（地図・サイト・ジャンル）を閉じて、元の日を覚えてから替える
            SetReview(true);
            return;
        }
        backToAllDays = false; // 自分で日を選んだ
        FilterChanged();
    }

    void OnHallChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized)
            HallPopup.IsOpen = false;
        if (!loading)
            backToAllHalls = false; // 自分でホールを選んだ
        FilterChanged();
    }

    void FilterChanged()
    {
        if (loading || !IsInitialized)
            return;
        ShowCircles();
        largeList = [];
        ScrollToFirst();
        SelectFromShown();
    }

    /// <summary>別の日・ホールへ移ったら、右の詳しい欄も今の一覧のものにする（サイトでは、押していないのにページを開かないよう、そのまま）。</summary>
    void SelectFromShown()
    {
        if (selected is not null && Mode != View.Site && !shown.Contains(selected))
            Select(Mode == View.Cuts ? shown.FirstOrDefault() : null);
    }

    void ScrollToFirst()
    {
        if (Cards.Visibility == Visibility.Visible && shown.Count > 0)
            Cards.ScrollIntoView(Cards.Items[0]);
    }

    /// <summary>「大きい地図」：もう一度押すと一覧へ戻る。サイトやジャンルの表を重ねていたら、それを閉じて地図を出す。</summary>
    void OnModeClick(object sender, RoutedEventArgs e)
    {
        if (Reviewing)
        {
            SetReview(false); // 振り返りは一覧だけ
            MapMode.IsChecked = true;
        }
        GoTo(over is not null || MapMode.IsChecked == true ? View.Map : View.Cuts);
    }

    /// <summary>サイト・ジャンルの表を閉じて、下の一覧か地図に戻る。</summary>
    void OnCloseOver(object sender, RoutedEventArgs e) => CloseOver();

    void CloseOver() => GoTo(MapMode.IsChecked == true ? View.Map : View.Cuts);

    string LeaveText => MapMode.IsChecked == true ? "地図へ戻る" : "一覧へ戻る";

    /// <summary>重ねて出しているもの（サイト・ジャンルの表・大きい絵）と大きい地図は、アプリの「戻る」とマウスの戻るボタンで閉じる。</summary>
    void ShowInside() => shell.SetInside(this, IsVisible ? CloseTop() : null);

    /// <summary>「戻る」で閉じるもの（一覧だけなら null）。</summary>
    internal Action? CloseTop() => LargePane.Visibility == Visibility.Visible ? () => ShowLarge(null) : over is not null ? CloseOver : Mode == View.Map ? () => LeaveMap() : null;

    /// <summary>開いた最初のページから、さらに戻った：一覧へ。貼った投稿の途中なら、残りをなくさないよう閉じない。</summary>
    void LeaveSite()
    {
        if (Mode != View.Site)
            return;
        if (tweets is { Count: > 1 } && !TweetDone)
            status($"最初のページです。やめるときは「{LeaveText}」を押してください。");
        else
            CloseOver();
    }

    /// <summary>真ん中に出すものを替える。</summary>
    void GoTo(View mode)
    {
        over = mode is View.Site or View.Genres ? mode : null;
        if (over is null)
            MapMode.IsChecked = mode == View.Map;
        if (mode != View.Site)
            EndTweets();
        if (MapMode.IsChecked != true && (backToAllDays || backToAllHalls))
        {
            if (backToAllDays)
                PickDay(0);
            if (backToAllHalls)
                PickHall("");
            backToAllDays = backToAllHalls = false;
            ShowCircles();
        }
        ShowCards();
        ShowEmpty();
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
        if (Followed?.Circle is { } circle && circle.Day == Day && !ComikeCompanies.IsCompany(circle))
            return circle.Hall;
        return shown.Where(e => !ComikeCompanies.IsCompany(e.Circle)).GroupBy(e => e.Circle.Hall).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? comike.Halls[0].Key;
    }

    /// <summary>地図で場所を合わせるサークル：選んでいるもの。探して別のサークルだけが出ているときは、そちらに合わせる。</summary>
    ComikeEntry? Followed => selected is not null && (shown.Count == 0 || shown.Contains(selected)) ? selected : null;

    void ShowMap()
    {
        if (!files.HasData)
            return;
        if (Day == 0)
        {
            // 1 枚の図は 1 日のものなので、選んだサークルの日か、出しているサークルのいちばん多い日にする
            var day = Followed?.Circle.Day ?? shown.GroupBy(e => e.Circle.Day).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 1;
            backToAllDays = true;
            PickDay(day);
            ShowCircles(); // もう一度ここに来る
            return;
        }
        var hall = MapHall();
        if (comike.Halls.Count > 1 && Hall != hall)
        {
            // 1 枚の図は 1 つのホールなので、タブも合わせる
            backToAllHalls = true;
            PickHall(hall);
            FilterChanged(); // もう一度ここに来る
            return;
        }
        Map.Show(MapOf(hall), Day, PlacesOf(Day, hall), selected);
        ShowRoute();
    }

    /// <summary>地図の右に、そのホールのサークルを場所の順に並べる。</summary>
    void ShowMapList()
    {
        if (MapListPane.Visibility != Visibility.Visible)
        {
            MapList.ItemsSource = null;
            return;
        }
        if (MapOrder() is var order && !(MapList.ItemsSource is IEnumerable<ComikeEntry> now && now.SequenceEqual(order)))
            MapList.ItemsSource = order;
        MapListText.Text = ListNote();
        if (selected is not null && shown.Contains(selected))
            MapList.ScrollIntoView(selected);
    }

    void OnMapRowClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        e.Handled = true;
        Select(entry);
        if (e.ClickCount == 2)
            Map.ZoomTo(entry);
    }

    void OnMapDetail(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeEntry entry)
            OpenDetail(entry);
    }

    /// <summary>日のタブだけを替える（一覧は描き直さない）。</summary>
    void PickDay(int day) => PickTab(days.First(d => d.Day == day));

    void PickTab(ComikeTab tab)
    {
        var before = loading;
        loading = true;
        DayTabs.SelectedItem = tab;
        loading = before;
    }

    /// <summary>ホールのタブだけを替える（一覧は描き直さない）。</summary>
    void PickHall(string key)
    {
        var before = loading;
        loading = true;
        HallTabs.SelectedItem = halls.First(h => h.Key == key);
        loading = before;
    }

    ComikeMap? MapOf(string hall) => maps.TryGetValue(hall, out var map) ? map : maps[hall] = ReadMap(files, hall);

    void OnMapZoomIn(object sender, RoutedEventArgs e) => Map.ZoomBy(1.5);

    void OnMapZoomOut(object sender, RoutedEventArgs e) => Map.ZoomBy(1 / 1.5);

    void OnMapFit(object sender, RoutedEventArgs e) => Map.FitAll();

    /// <summary>選んだサークルの場所を、配置図で大きく見せる。</summary>
    void OnShowOnMap(object sender, RoutedEventArgs e) => ShowOnMap(selected);

    void ShowOnMap(ComikeEntry? entry)
    {
        if (entry is null)
            return;
        if (ComikeCompanies.IsCompany(entry.Circle))
        {
            status("企業ブースは、場所のデータがないので地図に出せません。ブース番号は一覧に出しています。");
            return;
        }
        LeaveReview();
        Select(entry);
        backToAllDays |= Day == 0;
        backToAllHalls |= Hall.Length == 0;
        loading = true;
        DayTabs.SelectedItem = days.First(d => d.Day == entry.Circle.Day);
        HallTabs.SelectedItem = halls.First(h => h.Key == entry.Circle.Hall);
        over = null;
        EndTweets();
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
        PostBox.Clear(); // 貼った URL を、次に開いたサークルに入れない
        if (selected is not null)
            selected.IsSelected = false;
        selected = entry;
        if (entry is not null)
            entry.IsSelected = true;
        ShowDetail();
        if (Mode == View.Cuts && (DetailPane.Visibility == Visibility.Visible) != (entry is not null))
            ShowPane();
        switch (Mode)
        {
            case View.Map:
                Map.Select(entry);
                if (entry is not null && MapListPane.Visibility == Visibility.Visible && shown.Contains(entry))
                    MapList.ScrollIntoView(entry);
                break;
            case View.Site when tweets is null:
                OpenSite(entry);
                break;
            case View.Cuts when entry is not null:
                ScrollToCard(entry);
                break;
        }
    }

    void ScrollToCard(ComikeEntry entry)
    {
        if (shown.Contains(entry))
            Cards.ScrollIntoView(entry);
    }

    /// <summary>キーで移る先。</summary>
    internal ComikeEntry? CardBeside(Key key)
    {
        var at = selected is null ? -1 : shown.IndexOf(selected);
        if (key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End) || shown.Count == 0)
            return null;
        if (at < 0 || key is Key.Home)
            return shown[0];
        if (key is Key.End)
            return shown[^1];
        return shown[Math.Clamp(at + key switch { Key.Up => -1, Key.Down => 1, Key.PageUp => -6, _ => 6 }, 0, shown.Count - 1)];
    }

    /// <summary>今押した行。1 回目で右の欄が開くと行が動くので、ダブルクリックの 2 回目を、そこに来たものに効かせない。</summary>
    ComikeEntry? pressedCard;

    void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        PressCard(entry);
        e.Handled = true;
    }

    internal void PressCard(ComikeEntry entry)
    {
        Cards.Focus();
        pressedCard = entry;
        OpenDetail(entry);
    }

    /// <summary>1 回目の押しで、指している所に別のものが来た（絵が開いた・行が消えた・次の所を選んだ）。</summary>
    bool swapped;

    /// <summary>ダブルクリックの 2 回目：行では何もしない（2026-12-30 ユーザー希望「地図に飛ぶのもやめてほしい」）。1 回目で別のものが来ていたら、それにも効かせない。</summary>
    void OnPagePress(object sender, MouseButtonEventArgs e) => e.Handled = PressPage(e.ClickCount);

    internal bool PressPage(int clicks)
    {
        var onRow = pressedCard is not null;
        pressedCard = null;
        if (clicks == 1)
            swapped = false;
        return swapped || clicks == 2 && onRow;
    }

    void OnCardRightClick(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        e.Handled = true;
        Select(entry);
        OpenMenu(entry, (FrameworkElement)sender);
    }

    /// <summary>一覧のキー：↑ ↓ で選ぶサークルを動かす。</summary>
    void OnCardsKeyDown(object sender, KeyEventArgs e)
    {
        if (CardBeside(e.Key) is { } next)
        {
            Select(next);
            e.Handled = true;
        }
    }

    /// <summary>右クリックのメニュー（カード・一覧・配置図で同じ）。</summary>
    void OpenMenu(ComikeEntry entry, FrameworkElement target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Style = (Style)FindResource("DarkContextMenu") };
        foreach (var priority in Comike.Marks)
            menu.Items.Add(Item($"{Comike.MarkOf(priority)} {Comike.NameOf(priority)}", () => SetPriority(entry, priority), isChecked: entry.Priority == priority));
        if (!entry.IsFavorite)
            menu.Items.Add(Item("＋ 追加で買った", () => { SetResult(entry, new(ComikeOutcome.Bought)); ResultBox.AskPrice(); }));
        if (entry.IsFavorite)
            menu.Items.Add(Item("お気に入りから外す", () => SetPriority(entry, null)));
        menu.Items.Add(new Separator());
        if (files.HasData && !ComikeCompanies.IsCompany(entry.Circle))
            menu.Items.Add(Item("大きい地図で見る", () => ShowOnMap(entry)));
        foreach (var site in SitesOf(entry))
            menu.Items.Add(Item($"{site.Label} を開く", () => OpenPage(site)));
        if (files.ReadAccounts().ContainsKey(entry.Circle.Id) || files.ReadPosts().ContainsKey(entry.Circle.Id))
            menu.Items.Add(Item("自分で入れた X・pixiv を外す", () => AccountsSaved = SetAccountsAsync(entry, null)));
        menu.Items.Add(new Separator());
        AddPictureItems(menu, entry);
        if (entry.IsKnown || CanRegister(entry))
            menu.Items.Add(new Separator());
        if (entry.IsKnown || CanRegister(entry))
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
        ShowBanner(entry);
        ShowOthers(entry);
        ShowMark(entry);
        MenuPane.Visibility = circle.Menus.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Menus.ItemsSource = circle.Menus.Select((url, i) => (Url: url, Name: PostLink.Find(url) is [{ IsPixiv: true }] ? "pixiv の作品" : "X の投稿", Number: i + 1))
            .Select(m => new ComikeSite("x", circle.Menus.Count > 1 ? $"{m.Name} {m.Number}" : $"{m.Name}を開く", m.Url)).ToList();
        ShowShots(entry);
        ShowTexts(entry);
        ShowPlaceMap();
        if (ReferenceEquals(DetailScroll.Tag, entry))
            return;
        DetailScroll.Tag = entry;
        DetailScroll.ScrollToTop();
    }

    /// <summary>メモ（同じ文なら、書いている位置を動かさない）と、買えたかを出す（右の欄と、大きい絵の下）。</summary>
    void ShowTexts(ComikeEntry entry)
    {
        if (ReferenceEquals(entry, selected))
            Fill(MemoBox, entry, entry.Memo);
        ShowResult(entry);
    }

    /// <summary>買えたかを出す（書いている途中のメモには触れない）。</summary>
    void ShowResult(ComikeEntry entry)
    {
        if (ReferenceEquals(entry, selected))
            ResultBox.Show(entry);
        if (ReferenceEquals(entry, largeEntry))
            LargeResult.Show(entry);
    }

    static void Fill(Ui.TextBox box, ComikeEntry entry, string? text)
    {
        var (same, old, at) = (ReferenceEquals(box.Tag, entry), box.Text, box.CaretIndex);
        var changed = Differs(old, text);
        if (changed)
            box.Text = text ?? "";
        if (changed && same)
        {
            // スマホで書いた分と合わせて文が替わっても、書いている所から続けられるように
            var (front, back) = (old[..at].ReplaceLineEndings("\n"), old[at..].ReplaceLineEndings("\n"));
            box.CaretIndex = box.Text.StartsWith(front, StringComparison.Ordinal) ? front.Length : Math.Max(0, box.Text.Length - back.Length);
        }
        if (same && !changed)
            return;
        box.Tag = entry;
        box.IsUndoEnabled = false; // Ctrl+Z で、前のサークルの文に戻らないように、記録を消す
        box.IsUndoEnabled = true;
    }

    /// <summary>文が違うか（改行の形と、前後の空白は見ない）。</summary>
    static bool Differs(string? a, string? b) => (a ?? "").ReplaceLineEndings("\n").Trim() != (b ?? "").ReplaceLineEndings("\n").Trim();

    static void ShowMarks(ComikeEntry entry, ToggleButton must, ToggleButton want, ToggleButton maybe) =>
        (must.IsChecked, want.IsChecked, maybe.IsChecked) = (entry.Priority == ComikePriority.Must, entry.Priority == ComikePriority.Want, entry.Priority == ComikePriority.Maybe);

    static ComikePriority MarkOn(object button) => Enum.GetValues<ComikePriority>().First(p => Comike.MarkOf(p) == (string)((ContentControl)button).Content);

    /// <summary>押した印。付いている印をもう一度押したら null（外す）。</summary>
    static ComikePriority? PressedMark(ComikeEntry entry, object button) => MarkOn(button) is var mark && mark != entry.Priority ? mark : null;

    static string MarkTextOf(ComikeEntry entry) => entry.Priority is { } p ? Comike.NameOf(p) : "押すとお気に入りに入れます";

    void ShowMark(ComikeEntry entry)
    {
        ShowMarks(entry, MarkMust, MarkWant, MarkMaybe);
        MarkText.Text = MarkTextOf(entry);
        MemoPane.Visibility = entry.FavoriteVisibility; // メモは、お気に入りに付ける
        ResultBox.Show(entry);
    }

    void OnSetMark(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        SetPriority(entry, PressedMark(entry, sender));
        ShowMark(entry);
    }

    /// <summary>一覧と、地図の右の一覧の ◎○△：お気に入りに入れる。</summary>
    void OnAddMark(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var button = (ToggleButton)sender;
        button.IsChecked = false; // 行は使い回すので、押したままにしない
        if (button.DataContext is not ComikeEntry entry)
            return;
        SetPriority(entry, MarkOn(button));
        swapped = true; // 同じ所に「回ったら押す」が出る
        FocusInside(); // 押したボタンは消える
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
            AddFavorite(entry, p);
            status($"「{entry.Name}」を {Comike.MarkOf(p)} {Comike.NameOf(p)} にしました。{(isNew ? AddOtherDays(entry, p) : "")}");
        }
        else
        {
            var lost = string.Join("と", new[] { string.IsNullOrWhiteSpace(entry.Memo) ? "" : "メモ", string.IsNullOrWhiteSpace(entry.Buys) ? "" : "買えたかの記録" }.Where(t => t.Length > 0));
            if (lost.Length > 0 && MessageBox.Show(Window.GetWindow(this), $"「{entry.Name}」をお気に入りから外すと、{lost}も消えます。外しますか？",
                    "即売会", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;
            RemoveFavorite(entry);
            Decline(entry, true);
            status($"「{entry.Name}」をお気に入りから外しました。");
        }
        MarkChanged(entry);
    }

    /// <summary>印を付けて、お気に入りに入れる（前から入っていれば、印だけを替える）。</summary>
    void AddFavorite(ComikeEntry entry, ComikePriority priority)
    {
        var isNew = !entry.IsFavorite;
        store.SaveComikeFavorites(comike.Id, [(entry.Circle, priority)]);
        writes++;
        entry.Priority = priority;
        if (!isNew)
            return;
        if (entry.Creator is { } creator)
            store.SetComikeCreator(comike.Id, entry.Circle.Id, creator.Id);
        favorites = [.. favorites.Append(entry).OrderBy(e => e.Circle, ComikeCircleOrder.Instance)];
        Decline(entry, false);
    }

    void RemoveFavorite(ComikeEntry entry)
    {
        store.DeleteComikeFavorite(comike.Id, entry.Circle.Id);
        writes++;
        (entry.Priority, entry.Memo, entry.Buys, entry.IsVisited, entry.VisitedAt) = (null, null, null, false, null);
        favorites.Remove(entry);
    }

    /// <summary>印かお気に入りが変わったので、詳しい欄・大きい絵・一覧・地図を新しくする。</summary>
    void MarkChanged(ComikeEntry entry)
    {
        if (ReferenceEquals(entry, selected))
            ShowMark(entry);
        if (selected is not null)
            ShowOthers(selected);
        ShowTexts(entry);
        if (ReferenceEquals(entry, largeEntry))
            ShowLargeBar();
        ShowCircles();
        RefreshMaps();
    }

    void OnMemoLostFocus(object sender, KeyboardFocusChangedEventArgs e) => SaveMemo();

    /// <summary>書いている途中のメモと、入れている途中の金額を入れる。その間にスマホで書いた分とは、行ごとに合わせる。</summary>
    void SaveMemo()
    {
        LargeResult.Commit();
        ResultBox.Commit();
        if (selected is not { IsFavorite: true } entry || !Differs(MemoBox.Text, entry.Memo))
            return;
        entry.Memo = store.EditComikeMemo(comike.Id, entry.Circle.Id, entry.Memo, MemoBox.Text);
        writes++;
        ShowTexts(entry);
    }

    /// <summary>「回った」（地図の右の一覧・右の欄）。もう一度押すと外す。</summary>
    void OnVisited(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var row = ((FrameworkElement)sender).DataContext as ComikeEntry;
        if ((row ?? selected) is not { } entry)
            return;
        SetVisited(entry, !entry.IsVisited);
        swapped |= row is not null && !shown.Contains(row); // 消えた行の所に、次の行が来る
    }

    internal void SetVisited(ComikeEntry entry, bool visited)
    {
        if (!entry.IsFavorite)
            return;
        store.SetComikeVisited(comike.Id, entry.Circle.Id, visited);
        writes++;
        (entry.IsVisited, entry.VisitedAt) = (visited, visited ? entry.VisitedAt ?? DateTimeOffset.Now : null);
        if (ReferenceEquals(entry, selected))
            ShowMark(entry);
        if (ReferenceEquals(entry, largeEntry))
            ShowLargeBar();
        // 右の一覧から「回った」にしたら、次に行く所を選ぶ
        leaving = visited && Routing && Mode == View.Map && ReferenceEquals(entry, selected) && MapListPane.Visibility == Visibility.Visible && largeEntry is null ? entry : null;
        if (OnlyNotVisited.IsChecked == true)
        {
            ShowCircles();
            if (visited)
                status($"「{entry.Name}」を、回ったことにしました。"); // 一覧から消えるので、どれを押したか分かるように
        }
        else
        {
            ShowTotals();
            if (Routing && Mode == View.Map)
                ShowRoute();
        }
        RefreshMaps();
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

    // ───────────── サイト ─────────────

    List<ComikeSite> SitesOf(ComikeEntry entry) => SitesOf(comike.Id, entry.Circle, entry.Creator);

    /// <summary>
    /// そのサークルのページ。作者別に登録した人なら、そのアカウントを登録した順に全部（作者別のページと同じ。2026-12-31 ユーザー希望「即売会ででるサイトは作者別と同じにしたい」）、
    /// 続けて一覧に載っているもののうち重ならないもの。お品書きを探すページと、回ごとのページ（公式カタログ・コミケラボ）は最後。スマホから見る画面（MediaShelf Go）にも同じ並びで出す。
    /// </summary>
    internal static List<ComikeSite> SitesOf(string eventId, ComikeCircle c, CreatorSummary? creator = null)
    {
        var isCompany = ComikeCompanies.IsCompany(c);
        List<(string Kind, AccountRef Account)> accounts = [.. (creator?.Accounts ?? []).Select(a => (a.Source, a))];
        foreach (var (kind, url) in new[] { (Sources.Pixiv, c.PixivUrl), (Sources.X, c.XUrl), (Sources.Dlsite, c.DlsiteUrl), (CreatorAccounts.Fanza, c.FanzaUrl), (Home, isCompany ? "" : c.Url ?? "") })
            if (url.Length > 0 && (CreatorAccounts.Parse(url) ?? new AccountRef(kind, url, url)) is var found && !accounts.Any(a => IsSame(a.Account, found)))
                accounts.Add((kind, found));
        // 同じサイトに 2 つ以上あれば、どちらか分かるように名前も付ける
        string LabelOf(AccountRef a) => CreatorDesk.SiteOf(a) is var site && accounts.Count(b => CreatorDesk.SiteOf(b.Account) == site) > 1 ? $"{site}（{a.AccountId}）" : site;
        return
        [
            .. accounts.Select(a => new ComikeSite(a.Kind, LabelOf(a.Account), a.Account.Url) { Account = a.Account }),
            .. new ComikeSite[]
            {
                new(Home, "出展の内容", isCompany ? c.Url ?? "" : ""),
                new(MenuSearch, "お品書き（X）", Comike.MenuSearchUrl(eventId, c)),
                new(Catalog, "公式カタログ", Comike.IsComike(eventId) && !isCompany ? Comike.CatalogPage(c.Id) : ""),
                new(Labo, "コミケラボ", Comike.IsComike(eventId) && !isCompany ? Comike.CirclePage(eventId, c.Id) : ""),
            }.Where(s => s.Url.Length > 0),
        ];
    }

    static bool IsSame(AccountRef a, AccountRef b) => a.Source == b.Source && a.AccountId.Equals(b.AccountId, StringComparison.OrdinalIgnoreCase);

    /// <summary>「サイト」で、選んだサークルの前と同じ種類のページを開く（なければ、その人の最初のページ）。</summary>
    void OpenSite(ComikeEntry? entry)
    {
        if (entry is not null)
        {
            var sites = SitesOf(entry);
            if ((sites.Find(s => s.Kind == siteKind) ?? sites.FirstOrDefault())?.Url is { } url)
                browser.Open(url);
            else
                status($"「{entry.Name}」のサイトは、一覧に載っていません。");
        }
        else if (browser.Url is null && (comike.IsComike ? Comike.CatalogRoot : OfficialPage) is { } root)
            browser.Open(root);
        UpdateSiteBar();
    }

    /// <summary>ページを「サイト」で開く。</summary>
    internal void OpenPage(ComikeSite site)
    {
        if (site.Account is not null || new[] { Catalog, Labo, Sources.Pixiv, Sources.X, MenuSearch, Sources.Dlsite, CreatorAccounts.Fanza }.Contains(site.Kind) || site is { Kind: Home, Label.Length: > 0 })
            siteKind = site.Kind;
        EndTweets();
        ShowLarge(null);
        over = View.Site;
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

    async void OnSiteBack(object sender, RoutedEventArgs e) => await BackInSiteAsync();

    /// <summary>サイトの中で 1 つ戻る。開いた最初のページまで戻っていたら、一覧へ（前に開いたサークルのページへは戻らない）。</summary>
    internal async Task BackInSiteAsync()
    {
        if (!await browser.GoBackAsync())
            LeaveSite();
    }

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
        var sites = selected is { } entry ? SitesOf(entry) : [];
        // 同じサイトに 2 つ以上あるときは、開いているほうに印を付ける
        var here = CreatorAccounts.Parse(url) is { Source: not Sources.Web } account ? sites.Find(s => s.Account is { } a && IsSame(a, account)) : null;
        var current = catalog ? sites.Find(s => s.Kind == Catalog) : here ?? sites.Find(s => s.Kind == siteKind);
        SiteTabs.ItemsSource = sites.Select(s => s with { IsCurrent = ReferenceEquals(s, current) }).ToList();
        SiteTabs.Visibility = tweets is { Count: > 1 } ? Visibility.Collapsed : Visibility.Visible; // 何人分もまとめて保存しているときは、選んでいるサークルと関わりがない
        ShowSaveHint();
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
                if (await SetCutAsync(circle, cut.Image) && next)
                    GoToNextWithoutCut();
                return;
            }
            var cuts = await browser.ReadCutsAsync(onlyLargest: false);
            byPlaceText ??= ComikeBrowser.ByPlace(circles.Count > 0 ? circles : favorites.Select(f => f.Circle));
            var saved = 0;
            foreach (var cut in cuts)
                if (ComikeBrowser.CircleOf(cut, byId, byPlaceText) is { } circle)
                {
                    if (await SetCutAsync(circle, cut.Image, quiet: true))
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
        if (shown.Skip(at + 1).Concat(shown).FirstOrDefault(e => !Has(e, ComikePictureKind.Cut)) is not { } entry)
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
        menu.Items.Add(Item("名前や X の ID でまとめて入れる…", OpenBulk));
        AddPostsItem(menu);
        menu.Items.Add(Item(files.FetchedAt is { } at ? $"コミケラボのデータを取り直す（前回 {at:M/d H:mm}）" : "コミケラボからデータを取る", () => _ = FetchAsync(refresh: true)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("コミケラボを開く", () => OpenPage(new(Labo, "", $"{Comike.SiteRoot}/{comike.Id.ToLowerInvariant()}/"))));
        menu.Items.Add(Item("公式カタログを開く", () => OpenPage(new(Catalog, "", Comike.CatalogRoot))));
        menu.IsOpen = true;
    }

    /// <summary>コミケ以外の催しの「…」。</summary>
    internal void FillEventMenu(ContextMenu menu)
    {
        menu.Items.Add(Item("名前や X の ID でまとめて入れる…", OpenBulk));
        AddPostsItem(menu);
        if (comike.ListUrl is not null)
            menu.Items.Add(Item(files.FetchedAt is { } at ? $"一覧を取り直す（前回 {at:M/d H:mm}）" : "一覧を今すぐ取る", () => _ = EventFinder.FindsList(comike.Series) ? LookForEventsAsync() : RereadAsync()));
        if (comike.Site is { } site)
            menu.Items.Add(Item("公式のページを開く", () => OpenPage(new(Home, "", site))));
        if (comike.MapUrl is { } map)
            menu.Items.Add(Item("公式の配置図を開く", () => OpenPage(new(Home, "", map))));
        if (comike.ListUrl is { } list)
            menu.Items.Add(Item("一覧のページを開く", () => OpenPage(new(Home, "", list))));
        if (EventFinder.FindsList(comike.Series))
            return;
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("このイベントを直す…", () => EditEvent(comike)));
        if (comike.Series is null) // 自動で足した回は、消しても次の日にまた足される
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
        menu.Items.Add(Item("表から選ぶ（原作も）…", () => GoTo(View.Genres)));
        if (original is not null)
            menu.Items.Add(Item(original, () => { }, isChecked: true));
        menu.Items.Add(new Separator());
        foreach (var (name, count) in circles.Where(c => c.Genre.Length > 0).CountBy(c => c.Genre).OrderByDescending(g => g.Value).Select(g => (g.Key, g.Value)))
            menu.Items.Add(Item($"{name}　{count:N0}", () => PickGenre(name), isChecked: name == genre));
        menu.IsOpen = true;
    }

    /// <summary>ジャンルで絞る（null でやめる）。今の範囲（お気に入りなど）に 1 つもなければすべてのサークルから、今の日・ホールにいなければ、いる所を見せる。やめたら、前の見かたに戻す。</summary>
    internal void PickGenre(string? name)
    {
        var seen = Now();
        (genre, original) = (name, null);
        if (name is null)
            LookBack();
        else
        {
            loading = true;
            if (!Source.Any(e => PassesMark(e)))
                ShowEverything.IsChecked = true;
            var found = Source.Where(e => PassesMark(e)).ToList();
            if (Day != 0 && found.Count > 0 && !found.Exists(e => e.Circle.Day == Day))
                PickDay(found.CountBy(e => e.Circle.Day).MaxBy(g => g.Value).Key);
            if (Hall.Length > 0 && !found.Exists(e => (Day == 0 || e.Circle.Day == Day) && e.Circle.Hall == Hall))
                PickHall("");
            loading = false;
            if (Now() != seen)
                before ??= seen;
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
                (circles, circlesAt) = await Run(() => (current.LoadCircles(), current.ChangedAt));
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
        if (tweets is not null)
            CloseOver();
        LeaveReview();
        // 前の回のサークルを、今の回に入れないように
        (tweetRest, plan, pressedCard, BulkLines.ItemsSource) = ([], [], null, null);
        tweetOwners.Clear();
        tweetInto.Clear();
        files = new ComikeFiles(root, eventId);
        comike = files.Info;
        thumbnails = createThumbnails(files);
        (circles, circlesAt, byId, byPlaceText, favorites, known, matches, shown, loaded) = ([], null, [], null, [], [], [], [], false);
        entries.Clear();
        pictured.Clear();
        maps.Clear();
        Cards.ItemsSource = MapList.ItemsSource = null;
        ShowJumps(false);
        selected = null;
        detailOpen = bulkOpen = false;
        places = null;
        othersBarHidden = false;
        people = new([]);
        pictureCounts = [];
        phonePosts = 0;
        registerBarHidden = false;
        ShowEventParts();
        ShowDetail();
        ShowBulkCount();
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
            if (current.Info != comike)
            {
                comike = current.Info; // 使うホールは、取って初めて分かる
                ShowEventParts();
                loaded = false;
            }
            (circles, circlesAt) = await Run(() => (current.LoadCircles(), current.ChangedAt));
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
        var count = favorites.Count(CanRegister);
        RegisterBar.Visibility = count > 0 && !registerBarHidden && OthersBar.Visibility != Visibility.Visible && Mode is (View.Cuts or View.Map) ? Visibility.Visible : Visibility.Collapsed;
        RegisterText.Text = $"お気に入りのうち {count:N0} サークルの作者は、まだ作者別に登録していません。";
    }

    void OnHideRegisterBar(object sender, RoutedEventArgs e)
    {
        registerBarHidden = true;
        ShowRegisterBar();
    }

    void OnRegister(object sender, RoutedEventArgs e) => Register([.. favorites.Where(CanRegister)]);

    /// <summary>作者別に登録できる、まだの人（企業は作者ではない）。</summary>
    static bool CanRegister(ComikeEntry entry) => !entry.IsKnown && !ComikeCompanies.IsCompany(entry.Circle);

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
            status($"作者別に {result.Added:N0} 人を登録しました" + (result.Updated > 0 ? $"（前から登録していた {result.Updated:N0} 人には、足りないタグとアカウントを足しました）。" : "。")
                + (result.Moved is [var first, ..] ? $"「{first.From}」に付いていた X（@{first.Account.AccountId}）は、「{first.To}」のものなので移しました" + (result.Moved.Count > 1 ? $"（ほかに {result.Moved.Count - 1:N0} つ）。" : "。") : ""));
            Registered?.Invoke(result.Creators);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or ArgumentException)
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
        if (mode == "site-x" && selected is { } posting)
        {
            OpenPage(SitesOf(posting).First(s => s.Kind is Sources.X or Sources.Pixiv));
            return;
        }
        GoTo(mode switch { "map" or "map-zoom" => View.Map, "site" => View.Site, "genres" or "originals" => View.Genres, _ => View.Cuts });
        if (mode == "originals")
            ByOriginal.IsChecked = true;
        if (mode == "all-days")
            DayTabs.SelectedIndex = 0;
        if (mode == "detail" && selected is { } open)
            OpenDetail(open);
        if (mode == "bulk")
        {
            OpenBulk();
            var some = circles.Where(c => !entries.TryGetValue(c.Id, out var e) || !e.IsFavorite).Take(2).ToList();
            BulkBox.Text = string.Join('\n', some.Append(favorites[0].Circle).Select(c => $"{c.Place} {c.Name}").Append("架空サークル1021").Append("どこにもない名前"));
            OnBulkFind(this, new RoutedEventArgs());
        }
        if (mode is "company" or "company-map")
        {
            HallTabs.SelectedItem = halls.First(h => h.Key == Comike.Company.Key);
            if (mode == "company-map")
                GoTo(View.Map);
            else if (shown.Count > 0)
                OpenDetail(shown[0]);
        }
        if (mode is "bought" or "missed" && selected is { } done)
        {
            OpenDetail(done);
            SetResult(done, mode == "bought" ? new(ComikeOutcome.Bought, 1500) : new(ComikeOutcome.Missed));
        }
        if (mode == "extra" && shown.Count > 0 && circles.Where(c => c.Day == Day && !EntryOf(c).IsFavorite).Select(EntryOf).FirstOrDefault() is { } bought)
        {
            ShowEverything.IsChecked = true;
            Select(bought);
            SetResult(bought, new(ComikeOutcome.Bought, 700));
        }
        if (mode == "review")
            SetReview(true);
        if (mode == "mixed" && favorites.FirstOrDefault(f => f.Circle.Day == Day && Kinds.Count(k => Has(f, k)) > 1) is { } mixed)
        {
            foreach (var path in files.PicturesOf(ComikePictureKind.New, mixed.Circle.Id))
                files.SetSource(path, "https://x.com/fic_other/status/1000000009");
            Select(mixed);
            ShowShots(mixed);
        }
        if (mode == "route")
        {
            RouteMode.IsChecked = true;
            GoTo(View.Map);
            ShowRoute();
        }
        if (mode == "large" && selected is { } shownNow)
            ShowLarge(shownNow);
        if (mode == "everything")
            ShowEverything.IsChecked = true;
        if (mode is "none" or "none-map")
        {
            if (mode == "none-map")
                GoTo(View.Map);
            SearchBox.Text = mode == "none" ? circles.First(c => !EntryOf(c).IsFavorite).Name : favorites.First(f => f.Circle.Day == Day && f.Circle.Hall != Hall).Circle.Author;
            ShowCircles();
        }
        if (mode is "tweets" or "tweets-saved" or "pixiv")
            ShowTweetSample(mode == "pixiv", mode == "tweets-saved");
    }

    internal ComikeBrowser Browser => browser;
}
