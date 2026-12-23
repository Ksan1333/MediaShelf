using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Features;
using MediaShelf.App.Views;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>作者別の画面（2026-12-16 作り直し）: 作品の絵の入ったカードを並べた、作者の棚。窓ごとに 1 つ。</summary>
internal sealed partial class ArtistsPage : UserControl, IGalleryPage
{
    /// <summary>札にするタグの数（残りは「ほかのタグ」のメニュー）。</summary>
    private const int TagChips = 16;

    /// <summary>カードの大きさ（名前・設定の値・幅の目安）。</summary>
    private static readonly (string Name, string Key, double Width)[] Sizes = [("大", "large", 280), ("中", "medium", 200), ("小", "small", 150)];

    private static readonly (string Name, CreatorSort Sort)[] SortNames =
        [("名前順（お気に入りが先）", CreatorSort.Name), ("作品が多い順", CreatorSort.MostSaved), ("最近届いた順", CreatorSort.RecentlySaved), ("登録が新しい順", CreatorSort.Newest)];

    private static readonly (string Name, CreatorAge Age)[] Ages = [("すべて", CreatorAge.All), ("全年齢だけ", CreatorAge.General), ("R-18 だけ", CreatorAge.Adult)];

    private static readonly (string Name, CreatorReviewFilter Review)[] Reviews =
        [("すべて", CreatorReviewFilter.All), ("アイコンがない", CreatorReviewFilter.NoAvatar),
            ("アカウントが 1 つ以下", CreatorReviewFilter.FewAccounts), ("同じ人かもしれない", CreatorReviewFilter.MaybeSame)];

    private static Brush StarBrush => Themes.Palette.Brush("Favorite");

    private readonly ShellViewModel shell;
    private readonly Store store;
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private string chipsKey = "";
    private string? wanted;

    public ArtistsPage(ShellViewModel shell, CreatorDesk desk)
    {
        (this.shell, store, Desk) = (shell, desk.Store, desk);
        InitializeComponent();
        Parts.Children.Remove(AddButton); // 札の段の右端に置く（UpdateChips）
        SetSize(store.GetSetting(SettingKeys.CreatorCardSize), save: false);

        Desk.Arranged += Arrange;
        Desk.Revealed += name => wanted = name; // 読み直したあと（Arrange）で見せる
        PrepareRail();
        Shelf.Opened += Desk.Open;
        Shelf.OpenedInNewTab += Desk.OpenInNewTab;
        Shelf.RegisterRequested += Desk.Register;
        Shelf.SectionPressed += Desk.PressSection;
        Shelf.MenuRequested += (row, at) => Desk.MenuFor(row, at).IsOpen = true;
        searchDelay.Tick += (_, _) => Search();
        shell.PropertyChanged += OnShellChanged;
        Shelf.RevealOnHover = shell.RevealOnHover;
        if (Desk.IsLoaded)
            Arrange(toTop: true); // 作者のページから先に開いていれば、もう読んである
        else
            Loading.IsActive = true;
    }

    /// <summary>窓を閉じた。</summary>
    public void Close()
    {
        shell.PropertyChanged -= OnShellChanged;
        Desk.Arranged -= Arrange;
    }

    /// <summary>この窓の作者の一覧と、登録・編集などの操作（作者のページの見出しも使う）。</summary>
    public CreatorDesk Desk { get; }

    private CreatorBook Book => Desk.Book;

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.RevealOnHover))
            return;
        Shelf.RevealOnHover = shell.RevealOnHover;
        Shelf.InvalidateMeasure();
    }

    /// <summary>検索欄を、上の段（NavBar）へ移す。</summary>
    public void PlaceSearch(ContentControl host)
    {
        if (ReferenceEquals(host.Content, SearchBox))
            return;
        if (SearchBox.Parent is ContentControl old)
            old.Content = null;
        else if (SearchBox.Parent is Panel panel)
            panel.Children.Remove(SearchBox);
        host.Content = SearchBox;
    }

    // ───────────── 並べる ─────────────

    private void Arrange(bool toTop)
    {
        Loading.IsActive = false;
        if (!searchDelay.IsEnabled && SearchBox.Text.Trim() != Book.Filter.Text)
        {
            SearchBox.Text = Book.Filter.Text; // 作者のページのほうで、絞り込みをやめた・タグを選んだ
            searchDelay.Stop();
        }
        Shelf.Show(Book.Sections, toTop);
        UpdateRail();
        UpdateChips();
        UpdateTools();
        UpdateStrip();
        UpdateEmpty();
        if (wanted is { } name && Book.FindByName(name) is { } row)
        {
            wanted = null;
            if (!Book.IsDrawn(row))
            {
                ClearFilter(); // 登録した人が、絞り込みや畳んだ中に隠れないように
                row = Book.FindByName(name) ?? row;
            }
            Shelf.Reveal(row.Key);
        }
    }

    private void SetFilter(CreatorFilter filter) => Desk.SetFilter(filter);

    private void ClearFilter()
    {
        searchDelay.Stop();
        SearchBox.Clear();
        searchDelay.Stop();
        SetFilter(new CreatorFilter(Sort: Book.Filter.Sort));
    }

    // ───────────── 札の段 ─────────────

    private void UpdateChips()
    {
        var f = Book.Filter;
        var isFound = f.Scope == CreatorScope.Unregistered;
        var counts = Enum.GetValues<CreatorScope>().ToDictionary(s => s, Book.CountOf);
        var key = $"{f with { Text = "", Sort = default }}/{string.Join(',', counts.Values)}/{string.Join(',', Book.Tags)}/{string.Join(',', Book.Events.Select(e => $"{e.Event.Title}{e.Count}"))}/{shell.IsFeatureOn(Feature.Comike)}";
        if (key == chipsKey)
            return;
        chipsKey = key;

        var always = new List<UIElement>
        {
            Scope(CreatorScope.All, "すべて", "登録した作者と、「作者^名前」のフォルダーのある作者"),
            Scope(CreatorScope.Favorite, "お気に入り", "お気に入りにした作者", "\uE735"),
            Scope(CreatorScope.WithWorks, "作品がある", "手元に作品がある作者"),
            Scope(CreatorScope.WithoutWorks, "まだない", "登録したが、手元に作品がない作者"),
        };
        if (counts[CreatorScope.Unregistered] > 0 || isFound)
            always.Add(Scope(CreatorScope.Unregistered, "未登録", "作品は手元にあるが、まだ登録していない人"));
        if (!isFound)
        {
            // アイコンのメニューで選んだ絞り込みは、かかっていることが分かるように札でも出す。押すと外れる
            if (f.Age != CreatorAge.All)
                always.Add(Removable(Ages.First(a => a.Age == f.Age).Name, f with { Age = CreatorAge.All }));
            if (f.Review != CreatorReviewFilter.All)
                always.Add(Removable(Reviews.First(r => r.Review == f.Review).Name, f with { Review = CreatorReviewFilter.All }));
        }

        if (shell.IsFeatureOn(Feature.Comike))
        {
            // 即売会（2026-12-23 ユーザー希望「作者別からコミケモードに行けるように」「イベントで絞り込み」）
            if (Book.Events.FirstOrDefault(e => e.Event.Id.Equals(f.Event, StringComparison.OrdinalIgnoreCase)).Event is { } chosen)
            {
                always.Add(Removable(chosen.Title, f with { Event = null }));
                var map = new Chip("地図で見る", glyph: "\uE707") { ToolTip = $"{chosen.Title}の画面で、この作者たちの場所を見る" };
                map.Click += (_, _) => shell.OpenEvent(chosen.Id);
                always.Add(map);
            }
            else
            {
                var events = new Chip("即売会", glyph: "\uE719", glyphAfter: "\uE70D") { ToolTip = "出る即売会で絞り込む・即売会の画面を開く" };
                events.Click += (_, _) => EventMenu(events).IsOpen = true;
                always.Add(events);
            }
        }

        // 未登録の人には、タグがない
        var tags = isFound ? [] : Book.Tags;
        var chips = tags.Where((t, i) => i < TagChips || IsChosen(t.Tag)).Select(t =>
        {
            var chip = new Chip("#" + t.Tag, $"{t.Count:N0}") { IsOn = IsChosen(t.Tag), ToolTip = IsChosen(t.Tag) ? "押すと、タグの絞り込みをやめます" : $"「{t.Tag}」のタグの作者だけを出す" };
            chip.Click += (_, _) => PickTag(t.Tag);
            return chip;
        }).ToList();
        Chip? more = null;
        if (tags.Count > 0)
        {
            more = new Chip(ChipRow.OtherTags, "") { ToolTip = "タグで絞り込む" };
            more.Click += (_, _) => TagMenu(more).IsOpen = true;
        }
        Chips.Fill(always, chips, tags.Count - chips.Count, more, AddButton);

        bool IsChosen(string tag) => string.Equals(tag, f.Tag, StringComparison.OrdinalIgnoreCase);

        Chip Scope(CreatorScope scope, string text, string tip, string? glyph = null)
        {
            var chip = new Chip(text, $"{counts[scope]:N0}", glyph, StarBrush) { IsOn = f.Scope == scope, ToolTip = tip };
            chip.Click += (_, _) => SetFilter(Book.Filter with { Scope = scope });
            return chip;
        }

        Chip Removable(string text, CreatorFilter without)
        {
            var chip = new Chip(text, glyphAfter: "\uE711") { IsOn = true, ToolTip = "押すと、この絞り込みをやめます" };
            chip.Click += (_, _) => SetFilter(without with { Text = Book.Filter.Text });
            return chip;
        }
    }

    /// <summary>タグで絞り込む（同じタグをもう一度押すとやめる）。</summary>
    internal void PickTag(string tag) =>
        SetFilter(Book.Filter with { Tag = string.Equals(Book.Filter.Tag, tag, StringComparison.OrdinalIgnoreCase) ? null : tag });

    /// <summary>即売会の画面を開くか、出る人だけに絞り込むメニュー。</summary>
    internal ContextMenu EventMenu(FrameworkElement at)
    {
        var menu = MenuAt(at);
        AddItem(menu, "即売会の画面を開く", () => shell.ShowNavPage(ShellViewModel.ComikeLabel));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = Book.Events.Count > 0 ? "この即売会に出る作者だけを見る" : "登録した作者が出る即売会は、まだありません", IsEnabled = false });
        foreach (var (item, count) in Book.Events)
            AddItem(menu, $"{item.Title}　{count:N0} 人", () => SetFilter(Book.Filter with { Event = item.Id, Scope = Registered }));
        return menu;
    }

    /// <summary>札に出していないタグのメニュー。</summary>
    internal ContextMenu TagMenu(FrameworkElement at)
    {
        var shown = Chips.ShownTags.Select(c => c.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var menu = MenuAt(at);
        foreach (var (tag, count) in Book.Tags.Where(t => !shown.Contains("#" + t.Tag)))
            AddItem(menu, $"#{tag}　{count:N0}", () => PickTag(tag));
        return menu;
    }

    // ───────────── 未登録の人を知らせる帯 ─────────────

    private IReadOnlyList<ArtistRow> OftenSaved => [.. Book.Unregistered.TakeWhile(p => p.IsOftenSaved)];

    /// <summary>何度も保存しているのに、まだ登録していない人がいれば知らせる。閉じたら、新しい人が増えるまで出さない。</summary>
    private void UpdateStrip()
    {
        var people = OftenSaved;
        var closed = (store.GetSetting(SettingKeys.CreatorFoundClosed) ?? "").Split('\n').ToHashSet(StringComparer.Ordinal);
        var shows = Book.Filter is { Scope: not CreatorScope.Unregistered, Text.Length: 0 } && people.Any(p => !closed.Contains(p.Key));
        Strip.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        Faces.Show(shows ? people : []);
        StripText.Text = $"{CreatorBook.OftenSaved}回以上保存しているのに、まだ登録していない作者が {people.Count:N0}人います";
    }

    private void OnShowFound(object sender, RoutedEventArgs e) => SetFilter(new CreatorFilter(CreatorScope.Unregistered, Sort: Book.Filter.Sort, Review: Book.Filter.Review));

    private void OnStripClose(object sender, RoutedEventArgs e)
    {
        store.SetSetting(SettingKeys.CreatorFoundClosed, string.Join('\n', OftenSaved.Select(p => p.Key)));
        UpdateStrip();
        shell.StatusText = "閉じました。登録していない人は、いつでも「未登録」の札から見られます。";
    }

    // ───────────── 検索 ─────────────

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        searchDelay.Stop();
        searchDelay.Start();
    }

    private void Search()
    {
        searchDelay.Stop();
        SetFilter(Book.Filter with { Text = SearchBox.Text.Trim() });
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Escape or Key.Enter or Key.Down))
            return;
        e.Handled = true;
        if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            return;
        }
        Search();
        if (e.Key == Key.Enter && Book.Filter.Text.Length > 0 && Book.Shown is [{ } only])
        {
            Desk.Open(only); // 1 人に決まったら、そのまま開く
            return;
        }
        Shelf.Focus();
        if (e.Key != Key.Escape)
            Shelf.HandleKey(Key.Home);
    }

    // ───────────── 絞り込み・並べ替え・カードの大きさ ─────────────

    // 並べ替え・表示・フィルターのボタンは、作品の一覧と同じもの（IGalleryPage。2026-12-23）
    public IReadOnlyList<GalleryChoice> Sorts { get; } = [.. SortNames.Select(s => new GalleryChoice(s.Sort.ToString(), s.Name))];

    public string Sort => Book.Filter.Sort.ToString();

    public void SetSort(string id, bool descending) => SetFilter(Book.Filter with { Sort = Enum.Parse<CreatorSort>(id) });

    public IReadOnlyList<GalleryLook> Looks { get; } = [GalleryLook.Cards];

    CardSize IGalleryPage.Size => Shelf.CardWidth switch { > 240 => CardSize.Large, < 175 => CardSize.Small, _ => CardSize.Medium };

    public void SetLook(GalleryLook look, CardSize size) => SetSize(size switch { CardSize.Large => "large", CardSize.Small => "small", _ => "medium" }, save: true);

    public bool HasDateRail => true;

    public bool HasFilter => true;

    public bool IsFiltering => Book.Filter.Age != CreatorAge.All || Book.Filter.Review != CreatorReviewFilter.All;

    private void UpdateTools()
    {
        shell.RefreshGalleryTools();
    }

    private ContextMenu MenuAt(FrameworkElement at) => new() { PlacementTarget = at, Placement = PlacementMode.Bottom, VerticalOffset = 4, Style = (Style)FindResource("DarkContextMenu") };

    private static void AddItem(ItemsControl menu, string header, Action act, bool isChecked = false)
    {
        var item = new MenuItem { Header = header.Replace("_", "__", StringComparison.Ordinal), IsChecked = isChecked };
        item.Click += (_, _) => act();
        menu.Items.Add(item);
    }

    public void FillFilter(ItemsControl menu)
    {
        menu.Items.Add(new MenuItem { Header = "年齢区分", IsEnabled = false });
        foreach (var (name, age) in Ages)
            AddItem(menu, name, () => SetFilter(Book.Filter with { Age = age, Scope = Registered }), Book.Filter.Age == age);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "登録の内容を確かめる", IsEnabled = false });
        foreach (var (name, review) in Reviews)
            AddItem(menu, name, () => SetFilter(Book.Filter with { Review = review, Scope = Registered }), Book.Filter.Review == review);
    }

    /// <summary>登録した人だけの絞り込みを選んだときの範囲（未登録の人を見ていたら、すべてに戻す）。</summary>
    private CreatorScope Registered => Book.Filter.Scope == CreatorScope.Unregistered ? CreatorScope.All : Book.Filter.Scope;

    private void SetSize(string? key, bool save)
    {
        var size = Sizes.FirstOrDefault(s => s.Key == key);
        if (size.Key is null)
            size = Sizes[1];
        Shelf.CardWidth = size.Width;
        if (save)
            store.SetSetting(SettingKeys.CreatorCardSize, size.Key);
    }

    private void OnAdd(object sender, RoutedEventArgs e) => Desk.Add();

    // ───────────── 日付の列（最近届いた順・登録が新しい順） ─────────────

    private List<ArtistRow> railRows = [];
    private IReadOnlyList<RailMark> marks = [];

    /// <summary>押して移った先（1 段に何日分も並ぶときも、動かすまでは押した日を青くしておく）。</summary>
    private (string Key, double Offset)? picked;

    private void PrepareRail()
    {
        Rail.Picked += mark =>
        {
            Shelf.ScrollToRow((ArtistRow)mark.Target);
            Scroller.UpdateLayout();
            picked = (mark.Key, Shelf.VerticalOffset);
            Rail.Current = mark.Key;
        };
        Rail.PlainRequested += () => shell.DateRail = false;
        Scroller.ScrollChanged += (_, _) => FollowRail();
        SizeChanged += (_, _) => PlaceRail();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.DateRail))
                UpdateRail();
        };
    }

    private void UpdateRail()
    {
        var sort = Book.Filter.Sort;
        List<ShelfSection> sections = shell.DateRail && !Book.IsGroupedByUse && sort is (CreatorSort.RecentlySaved or CreatorSort.Newest) ? [.. Book.Sections] : [];
        railRows = [.. sections.SelectMany(s => s.Rows)];
        marks = RailMark.Build(sections.SelectMany(s => s.Rows.Select(r => (PartOf(s.Shape), DayOf(r), (object)r))), DateOnly.FromDateTime(DateTime.Now));
        picked = null;
        Rail.Show(marks);
        PlaceRail();
        FollowRail();

        static string PartOf(CardShape shape) => shape switch { CardShape.Slim => "作品なし", CardShape.Found => "未登録", _ => "" };

        int DayOf(ArtistRow row) =>
            (sort == CreatorSort.Newest ? (row.Data?.CreatedAt ?? row.Data?.UpdatedAt)?.LocalDateTime : row.LastArrived?.ToLocalTime()) is { } at ? RailMark.DayOf(at) : 0;
    }

    /// <summary>出している間は、スクロールバーの代わりになる。</summary>
    private void PlaceRail()
    {
        var shows = marks.Count > 0 && ActualWidth >= RailScroll.MinWidth;
        Rail.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        Scroller.VerticalScrollBarVisibility = shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Visible;
        Scroller.Margin = new Thickness(0, 0, shows ? Rail.Width + 20 : -16, 0);
    }

    private void FollowRail()
    {
        if (marks.Count == 0 || picked is { } p && Math.Abs(p.Offset - Shelf.VerticalOffset) < 2)
            return;
        picked = null;
        if (Shelf.TopRow is { } row)
            Rail.Current = RailMark.At(marks, railRows.IndexOf(row))?.Key;
    }

    // ───────────── 並べる人がいないとき ─────────────

    private void UpdateEmpty()
    {
        var isEmpty = Desk.IsLoaded && Book.Shown.Count == 0;
        EmptyState.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (!isEmpty)
            return;
        var text = Book.Filter.Text;
        (EmptyTitle.Text, EmptyHint.Text, EmptyButton.Content) =
            Book.People.Count == 0 && Book.Unregistered.Count == 0 ? ("作者は、まだいません", "サイトの作者のページで「作者に登録」を押すか、ここから登録すると並びます。ライブラリの「作者^名前」のフォルダーも、ここに出ます。", "作者を登録")
            : text.Length > 0 ? ($"「{text}」に合う作者はいません", "名前のほかに、アカウントの URL・タグ・メモでも探せます。", IsOnlySearching ? $"「{text}」を作者に登録" : "絞り込みをやめて探す")
            : Book.Filter.Scope == CreatorScope.Unregistered ? ("未登録の人はいません", "手元に作品のある人は、全員登録してあります。", "すべての作者を見る")
            : ("合う作者はいません", "ほかの札を選ぶか、絞り込みをやめてみてください。", "絞り込みをやめる");
    }

    /// <summary>言葉で探しているだけで、ほかの絞り込みはかけていない。</summary>
    private bool IsOnlySearching => Book.Filter is { Scope: CreatorScope.All, Tag: null, Age: CreatorAge.All, Review: CreatorReviewFilter.All };

    private void OnEmptyButton(object sender, RoutedEventArgs e)
    {
        if (Book.People.Count == 0 && Book.Unregistered.Count == 0)
            Desk.Add();
        else if (Book.Filter.Text is { Length: > 0 } text)
        {
            if (IsOnlySearching)
                Desk.Add(text);
            else
                SetFilter(new CreatorFilter(Sort: Book.Filter.Sort, Text: text));
        }
        else
            ClearFilter();
    }
}
