using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>
/// 生成結果（2026-12-16）。絵を並べ、選んだものを右の欄に出す。並べ替え・グループ・表示・絞り込みは、作品の一覧と同じボタンで（IGalleryPage。2026-12-23）。
/// 記録（kiln.db）とファイルだけを見るので、生成エンジンがなくても使える。
/// </summary>
public partial class ResultsPage : UserControl, ICreatePage, IGalleryPage
{
    private const int Limit = 4000;

    private static readonly (OutTab Tab, string Label)[] AllTabs =
        [(OutTab.All, "すべて"), (OutTab.Refs, "参考画像"), (OutTab.Explore, "組み合わせ探索"), (OutTab.Clips, "動画"), (OutTab.Rejected, "除外")];

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly ResultDetail _detail;
    private readonly Services.LatestFirstGate _pictures = new(4, 300);
    private readonly DispatcherTimer _later;
    private List<ResultItem> _items = [];
    private List<ResultLine> _lines = [];
    private OutFilter _filter = new(OutTab.All);
    private ResultItem? _anchor;
    /// <summary>選んでいた絵がなくなったときの、その場所（次に選ぶまで）。</summary>
    private int? _gap;
    private bool _shown, _stale = true;
    private int _asked;

    public ResultsPage(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
        SearchPart.SetResourceReference(StyleProperty, "BarSearch");
        _detail = new ResultDetail(shell, hub, this);
        PaneHost.Children.Add(_detail);
        PaneHost.Visibility = Visibility.Collapsed; // はじめて選んだときに開く（何も選んでいない欄に、絵の場所を取らせない。2026-12-16）
        foreach (var (tab, label) in AllTabs)
        {
            var button = new RadioButton { Style = (Style)FindResource("PageTab"), Content = label, GroupName = "ResultTabs", IsChecked = tab == _filter.Tab };
            button.Checked += (_, _) =>
            {
                _filter = _filter with { Tab = tab };
                _ = LoadAsync(toTop: true);
            };
            Tabs.Children.Add(button);
        }
        _later = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _later.Tick += (_, _) =>
        {
            _later.Stop();
            _ = LoadAsync();
        };
        hub.ResultsChanged += OnChanged;
        shell.PropertyChanged += OnShell;
        PrepareRail();
        UpdateBlur();
        ShowLook();
    }

    public TextBox Search => SearchPart;

    public FrameworkElement Tools => ToolsPart;

    /// <summary>今の読み込み（テスト・見本の画面）。</summary>
    internal Task Loading { get; private set; } = Task.CompletedTask;

    internal IReadOnlyList<ResultItem> Items => _items;

    internal List<ResultItem> Selected => [.. _items.Where(i => i.IsSelected)];

    private double RowHeight => _hub.Ui<double?>("resultsSize") ?? 200;

    // ---- どのギャラリーでも同じ操作（IGalleryPage） ----

    public IReadOnlyList<GalleryChoice> Sorts => ResultOrder.Sorts;

    public string Sort => _hub.Ui<string>("resultsSort") is { } id && ResultOrder.Sorts.Any(s => s.Id == id) ? id : "date";

    private bool Down => _hub.Ui<bool?>("resultsSortDown") ?? true;

    bool? IGalleryPage.Descending => Down;

    public void SetSort(string id, bool descending)
    {
        _hub.SaveUi("resultsSort", id);
        _hub.SaveUi("resultsSortDown", descending);
        _ = LoadAsync(toTop: true);
    }

    public IReadOnlyList<GalleryChoice> Groups => ResultOrder.Groups;

    /// <summary>まだ選んでいなければ、日付の順のときだけ日ごと（★の順などを、日ごとに切り刻まない）。</summary>
    public string Group => _hub.Ui<string>("resultsGroup") is { } id && ResultOrder.Groups.Any(g => g.Id == id) ? id : Sort == "date" ? "day" : "none";

    public void SetGroup(string id)
    {
        _hub.SaveUi("resultsGroup", id);
        _ = LoadAsync(toTop: true);
    }

    public IReadOnlyList<GalleryLook> Looks { get; } = [GalleryLook.Fit, GalleryLook.Cards, GalleryLook.List];

    public GalleryLook Look => _hub.Ui<string>("resultsLook") switch { "cards" => GalleryLook.Cards, "list" => GalleryLook.List, _ => GalleryLook.Fit };

    public CardSize Size => RowHeight switch { < 170 => CardSize.Small, > 245 => CardSize.Large, _ => CardSize.Medium };

    public void SetLook(GalleryLook look, CardSize size)
    {
        _hub.SaveUi("resultsLook", look switch { GalleryLook.Cards => "cards", GalleryLook.List => "list", _ => "fit" });
        _hub.SaveUi("resultsSize", size switch { CardSize.Small => 140.0, CardSize.Large => 290.0, _ => 200.0 });
        ShowLook();
        Place();
    }

    private void ShowLook()
    {
        var isList = Look == GalleryLook.List;
        Resources["TileNow"] = Resources[isList ? "ListTile" : "Tile"];
        ListHead.Visibility = isList ? Visibility.Visible : Visibility.Collapsed;
    }

    public bool HasDateRail => true;

    public bool HasFilter => true;

    public bool IsFiltering => _filter.Stars.Length + _filter.Tags.Length > 0 || _filter.Day is not null;

    public bool CanReload => true;

    public void Reload() => _ = LoadAsync();

    public bool HasDetails => true;

    public bool ShowsDetails => PaneHost.Visibility == Visibility.Visible;

    public bool HasSelection => _items.Exists(i => i.IsSelected);

    public async void CopySelection()
    {
        var picked = Selected;
        var files = await Task.Run(() => picked.Select(i => i.Shown).Where(File.Exists).ToList());
        if (files.Count == 0)
            _shell.StatusText = "ファイルがありません（移したか、消したもの）";
        else
            _shell.PutOnClipboard(files, cut: false);
    }

    public void DeleteSelection() => _ = DeleteAsync(Selected);

    public void OnShown()
    {
        _shown = true;
        if (_stale)
            _ = LoadAsync();
        else
            ShowCount();
    }

    public void OnHidden()
    {
        _shown = false;
        CloseDeck();
    }

    // ---- 未評価の仕分け（2027-01-02） ----

    internal ResultDeck? Deck => DeckHost.Content as ResultDeck;

    private async void OnJudge(object sender, RoutedEventArgs e) => await OpenDeckAsync();

    internal async Task OpenDeckAsync()
    {
        if (Deck is not null || !_hub.IsReady)
            return;
        List<KilnImage> waiting;
        try { waiting = await Task.Run(() => ResultJudge.Waiting(_hub.Store, _shell.IsInCreatedLibrary)); }
        catch (SqliteException e)
        {
            _shell.StatusText = "生成の記録を読めませんでした: " + e.Message;
            return;
        }
        if (Deck is not null || !_shown && IsLoaded)
            return;
        var deck = new ResultDeck(_shell, _hub, waiting);
        deck.Closed += CloseDeck;
        DeckHost.Content = deck;
        (DeckHost.Visibility, Gallery.Visibility) = (Visibility.Visible, Visibility.Collapsed);
        _ = Dispatcher.BeginInvoke(() => deck.Focus(), DispatcherPriority.Input);
    }

    /// <summary>一覧に戻る。付けたものがあれば、ここで 1 回だけ読み直す。</summary>
    internal void CloseDeck()
    {
        if (Deck is not { } deck)
            return;
        DeckHost.Content = null;
        (DeckHost.Visibility, Gallery.Visibility) = (Visibility.Collapsed, Visibility.Visible);
        if (deck.HasJudged)
            _hub.RaiseResults();
        Wall.Focus();
    }

    public void Close()
    {
        _later.Stop();
        _hub.ResultsChanged -= OnChanged;
        _shell.PropertyChanged -= OnShell;
    }

    private void OnChanged()
    {
        _stale = true;
        if (!_shown)
            return;
        _later.Stop();
        _later.Start();
    }

    private void OnShell(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.DateRail))
            UpdateRail();
        if (e.PropertyName is nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurRadius) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.RevealOnHover))
            UpdateBlur();
    }

    /// <summary>絵をぼかすか（年齢の分からない絵なので、R-18 をぼかす設定ならぼかす。ダウンロードの画面と同じ）。</summary>
    private void UpdateBlur()
    {
        var blur = CreatePages.Blur(_shell);
        Resources["PicBlur"] = blur;
        Resources["PicBlurOver"] = _shell.RevealOnHover ? null : blur;
    }

    // ---- 読む ----

    internal Task LoadAsync(bool toTop = false) => Loading = ReadAsync(toTop);

    /// <summary>そのタブを出す（見本の画面・「裏の作業」から）。</summary>
    internal void OpenTab(OutTab tab) => ((RadioButton)Tabs.Children[Array.FindIndex(AllTabs, t => t.Tab == tab)]).IsChecked = true;

    private async Task ReadAsync(bool toTop)
    {
        _stale = false;
        var ask = ++_asked;
        var filter = _filter;
        try
        {
            await _hub.UpgradeDatabaseAsync();
            if (ask != _asked)
                return;
            if (!_hub.IsReady)
            {
                _stale = true; // 次に開いたとき、読み直す
                _items = [];
                ShowAll(toTop);
                return;
            }
            var (sort, down, group, library) = (Sort, Down, Group, _shell.CreatedLibraryFolder);
            var (items, shown, counts, unrated) = await Task.Run(() =>
            {
                var read = Read(filter, sort, down, group);
                return (read, read.ConvertAll(i => i.Shown), _hub.Store.Counts(), _hub.Store.CountUnrated(library)); // Shown はファイルを確かめるので、裏で
            });
            if (ask != _asked)
                return;
            foreach (var (item, file) in items.Zip(shown))
                item.InLibrary = _shell.IsInCreatedLibrary(file);
            var old = _items.ToDictionary(i => i.Key);
            _items = [.. items.Select(next =>
            {
                if (!old.TryGetValue(next.Key, out var kept))
                    return next;
                kept.Take(next);
                return kept;
            })];
            var stay = _items.ToHashSet();
            if (_anchor is { } last && !stay.Contains(last))
            {
                // 選んでいた絵がなくなった（ごみ箱・除外）。矢印は、その場所から続ける
                var before = old.Values.ToList();
                _gap = before.Take(before.IndexOf(last)).Count(stay.Contains);
                _anchor = null;
            }
            foreach (var gone in old.Values.Where(i => !stay.Contains(i)))
                gone.IsSelected = false;
            int[] numbers = [counts.Adopted, counts.Refs, counts.Explore, counts.Clips, counts.Rejected];
            for (var i = 0; i < numbers.Length; i++)
                ((RadioButton)Tabs.Children[i]).Tag = numbers[i].ToString("N0");
            (JudgeButton.Content, JudgeButton.Visibility) = ($"未評価 {unrated:N0} 枚を仕分ける", unrated > 0 ? Visibility.Visible : Visibility.Collapsed);
            ShowAll(toTop);
        }
        catch (SqliteException e)
        {
            _stale = true; // 次に開いたとき、読み直す
            _shell.StatusText = "生成の記録を読めませんでした: " + e.Message;
        }
    }

    private void ShowAll(bool toTop)
    {
        Place();
        if (toTop)
            Scroller?.ScrollToTop();
        UpdateRail();
        ShowEmpty();
        ShowChips();
        SelectionChanged();
    }

    /// <summary>並べる順に読む。新しい順でなければ、全部を読んでから並べ替えて、先頭の分だけにする。</summary>
    private List<ResultItem> Read(OutFilter filter, string sort, bool down, string group)
    {
        var isNewest = sort == "date" && down;
        var sorted = ResultOrder.Sort(ReadAll(filter, isNewest ? Limit : int.MaxValue), sort, down);
        return [.. ResultOrder.Split([.. sorted.Take(Limit)], group, sort, down).SelectMany(g => g.Items)];
    }

    private List<ResultItem> ReadAll(OutFilter filter, int limit)
    {
        if (filter.Tab != OutTab.Clips)
            return [.. _hub.Store.Out(filter, limit).Select(o => o.Image is { } i ? new ResultItem(i) : new ResultItem(o.Ref!))];
        var words = filter.Text.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        return [.. _hub.Store.Clips(limit: limit)
            .Where(c => words.All(w => c.Motion.Contains(w, StringComparison.OrdinalIgnoreCase) || (c.Model ?? "").Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Where(c => filter.Stars.Length == 0 || filter.Stars.Contains(c.Rating))
            .Select(c => new ResultItem(c))
            .Where(i => filter.Day is null || i.DayKey == filter.Day)];
    }

    private void ShowEmpty()
    {
        Empty.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var narrowed = _filter.Text.Length > 0 || _filter.Stars.Length + _filter.Tags.Length > 0 || _filter.Day is not null;
        (EmptyTitle.Text, EmptyText.Text) = _hub.DbState switch
        {
            KilnDbState.Newer => ("生成の記録を開けません", "この MediaShelf より新しい形の記録です。MediaShelf を更新してください。"),
            KilnDbState.Old => ("生成の記録を新しい形にする必要があります", "「生成」の画面を開くと、生成エンジンが新しい形に直します。"),
            KilnDbState.Missing => ("まだ何も生成していません", "「生成」で作った画像がここに並びます。"),
            _ when narrowed => ("合うものがありません", "検索の語か絞り込みを変えてください。"),
            _ => _filter.Tab switch
            {
                OutTab.Refs => ("参考画像はまだありません", "「集める」の「サイト」で保存した参考画像がここに並びます。"),
                OutTab.Explore => ("組み合わせ探索の画像はまだありません", "「生成」の下の「組み合わせ探索」で作った画像がここに並びます。"),
                OutTab.Clips => ("動画はまだありません", "画像を選んで「動画にする」か、「生成」の img2vid で作ります。"),
                OutTab.Rejected => ("除外した画像はありません", "品質チェックで外れた画像と、手で除外した画像がここに並びます。"),
                _ => ("まだ何も生成していません", "「生成」で作った画像がここに並びます。"),
            },
        };
    }

    private void ShowCount()
    {
        if (!_shown)
            return;
        var picked = _items.Count(i => i.IsSelected);
        _shell.CreateCountText = $"{_items.Count:N0} 件" + (picked > 0 ? $"・{picked:N0} 件を選択中" : "");
    }

    // ---- 並べる ----

    private ScrollViewer? Scroller => Wall.Template?.FindName("Scroll", Wall) as ScrollViewer;

    private void OnWallSize(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        PlaceRail();
        Place();
    }

    // ───────────── 日付の列 ─────────────

    private IReadOnlyList<RailMark> _marks = [];

    private void PrepareRail()
    {
        Rail.Picked += GoTo;
        Rail.PlainRequested += () => _shell.DateRail = false;
        Wall.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => FollowRail()));
    }

    internal IReadOnlyList<RailMark> Marks => _marks;

    internal void GoTo(RailMark mark)
    {
        var line = _lines.FindIndex(l => l.Items.Contains((ResultItem)mark.Target));
        if (line < 0)
            return;
        RailScroll.ToRow(Wall, line > 0 && _lines[line - 1].IsHeading ? line - 1 : line);
        Rail.Current = mark.Key;
    }

    private void UpdateRail()
    {
        var inOrder = Group == "day" || (Sort == "date" && Group is "none" or "month" or "year"); // 日付の順に並んでいるときだけ
        _marks = _shell.DateRail && inOrder ? RailMark.Build(_items.Select(i => ("", RailMark.DayOf(i.Day.ToDateTime(default)), (object)i)), DateOnly.FromDateTime(DateTime.Now)) : [];
        Rail.Show(_marks);
        PlaceRail();
        FollowRail();
    }

    /// <summary>出している間は、スクロールバーの代わりになる（狭いときはスクロールバー）。</summary>
    private void PlaceRail()
    {
        var isShown = Rail.Visibility == Visibility.Visible;
        var shows = _marks.Count > 0 && Wall.ActualWidth + (isShown ? Rail.Width + Rail.Margin.Right : 0) >= RailScroll.MinWidth;
        if (shows == isShown)
            return;
        Rail.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        ScrollViewer.SetVerticalScrollBarVisibility(Wall, shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Visible);
    }

    private void FollowRail()
    {
        if (_marks.Count == 0)
            return;
        for (var i = Math.Max(0, RailScroll.TopRow(Wall)); i < _lines.Count; i++)
        {
            if (_lines[i].IsHeading)
                continue;
            Rail.Current = RailMark.At(_marks, _items.IndexOf(_lines[i].Items[0]))?.Key;
            return;
        }
    }

    internal void Place()
    {
        var width = Math.Floor(Wall.ActualWidth) - SystemParameters.VerticalScrollBarWidth - 4;
        if (width < 100)
            return;
        var lines = new List<ResultLine>();
        foreach (var (heading, items) in ResultOrder.Split(_items, Group, Sort, Down))
        {
            if (heading is not null)
                lines.Add(new ResultLine(heading, $"{items.Count:N0} 件", []));
            if (Look == GalleryLook.Fit)
                PlaceByShape(items, width, lines);
            else
                PlaceEven(items, width, lines);
        }
        // 並びが同じなら入れ替えない（入れ替えると、読み直すたびに絵を作り直す）
        if (lines.Count == _lines.Count && lines.Zip(_lines).All(p => p.First.Same(p.Second)))
            return;
        var at = Scroller?.VerticalOffset ?? 0;
        Wall.ItemsSource = _lines = lines;
        Scroller?.ScrollToVerticalOffset(at);
    }

    /// <summary>段組み: 絵の形のまま、段の高さをそろえて幅いっぱいに。</summary>
    private void PlaceByShape(List<ResultItem> items, double width, List<ResultLine> lines)
    {
        var shapes = items.ConvertAll(i => ArrivalRows.Shape(i.Ratio));
        foreach (var row in ArrivalRows.Break(shapes, width, RowHeight))
        {
            var places = ArrivalRows.Place(shapes, row, width);
            for (var i = 0; i < row.Count; i++)
                (items[row.First + i].TileWidth, items[row.First + i].TileHeight) = (places[i].Width, Math.Round(row.Height));
            lines.Add(new ResultLine(null, "", items.GetRange(row.First, row.Count)));
        }
    }

    /// <summary>アイコン（同じ大きさの縦長のカード。はみ出す分は切って見せる）と、詳細（リスト）。</summary>
    private void PlaceEven(List<ResultItem> items, double width, List<ResultLine> lines)
    {
        var isList = Look == GalleryLook.List;
        var columns = isList ? 1 : Math.Max(1, (int)((width + ArrivalRows.Gap) / (RowHeight * 0.75 + ArrivalRows.Gap)));
        var tile = isList ? width : Math.Floor((width - ArrivalRows.Gap * (columns - 1)) / columns);
        foreach (var item in items)
            (item.TileWidth, item.TileHeight) = (tile, isList ? 48 : Math.Round(tile * 4 / 3));
        for (var i = 0; i < items.Count; i += columns)
            lines.Add(new ResultLine(null, "", items.GetRange(i, Math.Min(columns, items.Count - i))));
    }

    private void OnTileLoaded(object sender, RoutedEventArgs e) => LoadPicture(((FrameworkElement)sender).DataContext as ResultItem);

    private void OnTileShown(object sender, DependencyPropertyChangedEventArgs e) => LoadPicture(e.NewValue as ResultItem);

    private async void LoadPicture(ResultItem? item) => await LoadPictureAsync(item);

    internal async Task LoadPictureAsync(ResultItem? item)
    {
        if (item is null || item.PictureAsked)
            return;
        item.PictureAsked = true;
        if (!await _pictures.EnterAsync())
        {
            item.PictureAsked = false; // 通り過ぎた。また見えたときに読む
            return;
        }
        try { item.Picture = await PictureAsync(item); }
        finally { _pictures.Release(); }
    }

    internal Task<ImageSource?> PictureAsync(ResultItem item) => FileAsync(item.PictureFile);

    private async Task<ImageSource?> FileAsync(string file)
    {
        return await Task.Run(() =>
        {
            try { return _shell.FilePicture(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
        });
    }

    // ---- 選ぶ ----

    private void OnTileDown(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ResultItem item)
            return;
        e.Handled = true;
        Wall.Focus();
        if (e.ClickCount == 2)
            Open(item);
        else
            Select(item, Keyboard.Modifiers);
    }

    private void OnWallDown(object sender, MouseButtonEventArgs e) => Wall.Focus();

    internal void Select(ResultItem item, ModifierKeys keys = ModifierKeys.None)
    {
        _gap = null;
        if (keys.HasFlag(ModifierKeys.Shift) && _anchor is { } from && _items.IndexOf(from) is >= 0 and var a)
        {
            var b = _items.IndexOf(item);
            for (var i = 0; i < _items.Count; i++)
                _items[i].IsSelected = i >= Math.Min(a, b) && i <= Math.Max(a, b);
        }
        else if (keys.HasFlag(ModifierKeys.Control))
        {
            item.IsSelected = !item.IsSelected;
            _anchor = item;
        }
        else
        {
            foreach (var other in _items)
                other.IsSelected = ReferenceEquals(other, item);
            _anchor = item;
        }
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        ShowCount();
        _detail.Show(Selected);
        _shell.RefreshGalleryTools();
        if (PaneHost.Visibility == Visibility.Visible || Selected is not [var first, ..] || _hub.Ui<bool?>("resultsPane") == false)
            return;
        PaneHost.Visibility = Visibility.Visible;
        _shell.RefreshGalleryTools();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Reveal(first)); // 幅が変わって並び直しても、選んだ絵が見えているように
    }

    private void OnWallKey(object sender, KeyEventArgs e) => e.Handled = HandleKey(e.Key, Keyboard.Modifiers);

    /// <summary>矢印で選ぶ・Enter で開く・0〜6 で★・Delete でごみ箱・Ctrl+A で全部・Ctrl+C でコピー。</summary>
    internal bool HandleKey(Key key, ModifierKeys keys)
    {
        if (_items.Count == 0)
            return false;
        if (key == Key.A && keys == ModifierKeys.Control)
        {
            _items.ForEach(i => i.IsSelected = true);
            SelectionChanged();
            return true;
        }
        if (key == Key.C && keys == ModifierKeys.Control && HasSelection)
        {
            CopySelection();
            return true;
        }
        if (keys != ModifierKeys.None)
            return false;
        var picked = Selected;
        if (picked.Count > 0 && key is (>= Key.D0 and <= Key.D6) or (>= Key.NumPad0 and <= Key.NumPad6))
        {
            SetRating(picked, key >= Key.NumPad0 ? key - Key.NumPad0 : key - Key.D0);
            return true;
        }
        switch (key)
        {
            case Key.Enter when picked.Count > 0:
                Open(picked[0]);
                return true;
            case Key.Delete when picked.Count > 0:
                _ = DeleteAsync(picked);
                return true;
            case Key.Escape when picked.Count > 0:
                picked.ForEach(i => i.IsSelected = false);
                SelectionChanged();
                return true;
            case Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End:
                var at = _anchor is { } anchor ? _items.IndexOf(anchor) : -1;
                var next = key switch
                {
                    // 選んでいた絵がなくなったあとは、空いた場所のすぐ前・すぐ後ろへ
                    Key.Left or Key.Up when at < 0 && _gap is { } gap => gap - 1,
                    Key.Right or Key.Down when at < 0 && _gap is { } gap => gap,
                    not Key.End when at < 0 => 0,
                    Key.Left => at - 1,
                    Key.Right => at + 1,
                    Key.Home => 0,
                    Key.End => _items.Count - 1,
                    _ => Beside(at, key == Key.Down ? 1 : -1),
                };
                var target = _items[Math.Clamp(next, 0, _items.Count - 1)];
                Select(target);
                Reveal(target);
                return true;
            default:
                return false;
        }
    }

    /// <summary>上・下の段の、横の真ん中がいちばん近い絵。</summary>
    private int Beside(int at, int by)
    {
        var rows = _lines.Where(l => !l.IsHeading).ToList();
        var row = rows.FindIndex(r => r.Items.Contains(_items[at]));
        if (row < 0 || row + by < 0 || row + by >= rows.Count)
            return at;
        var center = Center(rows[row], _items[at]);
        return _items.IndexOf(rows[row + by].Items.MinBy(i => Math.Abs(Center(rows[row + by], i) - center))!);

        static double Center(ResultLine line, ResultItem item) =>
            line.Items.TakeWhile(i => !ReferenceEquals(i, item)).Sum(i => i.TileWidth + ArrivalRows.Gap) + item.TileWidth / 2;
    }

    private void Reveal(ResultItem item)
    {
        var line = _lines.FindIndex(l => l.Items.Contains(item));
        if (line >= 0 && Panel(Wall) is { } panel)
            panel.BringIndexIntoViewPublic(line);

        static VirtualizingPanel? Panel(DependencyObject root)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if ((child as VirtualizingPanel ?? Panel(child)) is { } found)
                    return found;
            }
            return null;
        }
    }

    // ---- すること（右の欄・右クリック・キーから） ----

    internal void Open(ResultItem item) => _ = OpenAsync(item);

    internal async Task OpenAsync(ResultItem item)
    {
        // Shown は拡大後のファイルがあるかを 1 枚ずつ見る
        IReadOnlyList<ResultItem> items = [.. _items];
        var (shown, all) = await Task.Run<(string?, List<string>)>(() => File.Exists(item.Shown) ? (item.Shown, items.Select(i => i.Shown).ToList()) : (null, []));
        if (shown is null)
        {
            _shell.StatusText = "ファイルがありません（移したか、消したもの）";
            return;
        }
        await _shell.OpenArrivalsAsync(shown, all, "生成結果", showInfo: true);
    }

    internal void SetRating(IReadOnlyList<ResultItem> items, int rating) => Do(() =>
    {
        foreach (var item in items)
        {
            if (item.Image is { } i)
                _hub.Store.SetRating(i.Id, rating);
            else if (item.Clip is { } c)
                _hub.Store.SetClipRating(c.Id, Math.Min(5, rating));
        }
        if (RefIds(items) is { Count: > 0 } refs)
            _hub.Store.SetRefFavorite(refs, rating > 0);
        GoodPrompts.Rated(_hub, [.. items.Select(i => i.Image).OfType<KilnImage>().Select(i => i.Id)], rating);
    });

    internal void SetAdopted(IReadOnlyList<ResultItem> items, bool adopted) => Do(() =>
    {
        foreach (var item in items)
        {
            if (item.Image is { } i)
                _hub.Store.SetVerdict(i.Id, adopted ? "fired" : "bisque");
            else if (item.Clip is { } c)
                _hub.Store.SetClipAdopted(c.Id, adopted);
        }
    });

    private static List<long> RefIds(IReadOnlyList<ResultItem> items) => [.. items.Where(i => i.Ref is not null).Select(i => i.Ref!.Id)];

    internal async Task DeleteAsync(IReadOnlyList<ResultItem> items)
    {
        string[] more = items.Count > 12 ? [$"ほか {items.Count - 12:N0} 件"] : [];
        if (!_shell.ConfirmCreate($"{items.Count:N0} 件をごみ箱に入れますか？", "ファイルをごみ箱に入れて、生成結果から外します。生成した記録（プロンプトと設定）は残ります。",
                [.. items.Take(12).Select(i => Path.GetFileName(i.Path)), .. more], "ごみ箱に入れる"))
            return;
        var failed = await Task.Run(() =>
        {
            var errors = new List<string>();
            try
            {
                errors.AddRange(_hub.Files.DeleteImages(items.Where(i => i.Image is not null).Select(i => i.Image!.Id)).Failed);
                errors.AddRange(_hub.Files.DeleteClips(items.Where(i => i.Clip is not null).Select(i => i.Clip!)).Failed);
                if (RefIds(items) is { Count: > 0 } refs && _hub.Files.DeleteRefs(refs) is { } error)
                    errors.Add(error);
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { errors.Add(e.Message); }
            return errors;
        });
        _shell.StatusText = failed.Count == 0 ? $"{items.Count:N0} 件をごみ箱に入れました" : $"ごみ箱に入れられないものがありました: {failed[0]}";
        _hub.RaiseResults();
    }

    /// <summary>記録を書いて、並びを読み直す。書けなければ状態の行に出す。</summary>
    internal void Do(Action write)
    {
        try { write(); }
        catch (SqliteException e) { _shell.StatusText = "記録を書けませんでした: " + e.Message; }
        _hub.RaiseResults();
    }

    private void OnTileMenu(object sender, MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ResultItem item)
            return;
        e.Handled = true;
        if (!item.IsSelected)
            Select(item);
        var menu = CreatePages.Menu((FrameworkElement)sender, atMouse: true);
        FillMenu(menu, item);
        menu.IsOpen = true;
    }

    internal void FillMenu(ContextMenu menu, ResultItem item)
    {
        var items = Selected;
        CreatePages.Add(menu, "開く", () => Open(item));
        if (items.Any(i => i.Ref is null))
            CreatePages.Add(menu, "ライブラリに入れる", () => _ = _detail.AddToLibraryAsync(items));
        menu.Items.Add(new Separator());
        if (items.Count == 1 && item.Clip is null)
        {
            CreatePages.Add(menu, "この設定を「生成」に入れる", () => _detail.UseSettings(item));
            if (!item.IsVideo)
            {
                CreatePages.Add(menu, "この画像で img2img", () => _detail.UseAsImage(item, "img2img"));
                CreatePages.Add(menu, "この画像を動画にする", () => _detail.UseAsImage(item, "img2vid"));
            }
            CreatePages.Add(menu, "プロンプトをコピー", () => _shell.StatusText = CreatePages.CopyText(item.Prompt, "プロンプト")).IsEnabled = item.Prompt.Length > 0;
            CreatePages.Add(menu, "プロンプトを保存…", () => _ = _detail.KeepPromptAsync(item)).IsEnabled = item.Prompt.Length > 0;
            menu.Items.Add(new Separator());
        }
        if (items.Where(i => i.Image is not null).ToList() is { Count: > 0 } images)
        {
            var adopted = images.All(i => i.Image!.Adopted);
            CreatePages.Add(menu, adopted ? "除外する" : "採用に戻す", () => SetAdopted(images, !adopted));
        }
        CreatePages.Add(menu, "ファイルの場所を開く", () => _shell.ShowPlaceOf(item.Shown));
        CreatePages.Add(menu, "ごみ箱に入れる", () => _ = DeleteAsync(items));
    }

    // ---- 絞り込み・道具 ----

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        _filter = _filter with { Text = SearchPart.Text.Trim() };
        _later.Stop();
        _later.Start();
    }

    private void SetFilter(OutFilter next)
    {
        _filter = next;
        _ = LoadAsync(toTop: true);
    }

    public void FillFilter(ItemsControl menu)
    {
        for (var n = 6; n >= 0; n--)
        {
            var star = n;
            var on = _filter.Stars.Contains(star);
            CreatePages.Add(menu, star == 0 ? "★なし" : $"★{star}",
                () => SetFilter(_filter with { Stars = on ? [.. _filter.Stars.Where(s => s != star)] : [.. _filter.Stars, star] }), on);
        }
        menu.Items.Add(new Separator());
        var tags = new MenuItem { Header = "タグ" };
        if (_hub.IsReady && _filter.Tab != OutTab.Clips)
            foreach (var (tag, count) in _hub.Store.OutTags(_filter, 30))
                CreatePages.Add(tags, $"{tag}（{count:N0}）", () => SetFilter(_filter with { Tags = [.. _filter.Tags, tag] }));
        tags.IsEnabled = tags.Items.Count > 0;
        menu.Items.Add(tags);
        var days = new MenuItem { Header = "日付" };
        foreach (var day in _items.DistinctBy(i => i.Day).Take(40))
            CreatePages.Add(days, ResultItem.DayText(day.Day), () => SetFilter(_filter with { Day = day.DayKey }), _filter.Day == day.DayKey);
        days.IsEnabled = days.Items.Count > 0;
        menu.Items.Add(days);
        menu.Items.Add(new Separator());
        CreatePages.Add(menu, "絞り込みをやめる", () => SetFilter(_filter with { Stars = [], Tags = [], Day = null })).IsEnabled = IsFiltering;
    }

    /// <summary>絞り込んでいるものを、タブの右に札で出す（押すと外す）。</summary>
    private void ShowChips()
    {
        FilterChips.Children.Clear();
        void Chip(string text, OutFilter without)
        {
            var chip = new Button { Style = (Style)FindResource("SmallButton"), Margin = new Thickness(6, 0, 0, 0), Content = text + "　✕", ToolTip = "押すと、この絞り込みを外します" };
            chip.Click += (_, _) => SetFilter(without);
            FilterChips.Children.Add(chip);
        }
        if (_filter.Stars.Length > 0)
            Chip(string.Join("・", _filter.Stars.OrderDescending().Select(s => s == 0 ? "★なし" : $"★{s}")), _filter with { Stars = [] });
        foreach (var tag in _filter.Tags)
            Chip(tag, _filter with { Tags = [.. _filter.Tags.Where(t => t != tag)] });
        if (_filter.Day is { } day)
            Chip(ResultItem.DayText(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture)), _filter with { Day = null });
    }

    public void ToggleDetails()
    {
        var show = PaneHost.Visibility != Visibility.Visible;
        PaneHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _hub.SaveUi("resultsPane", show);
        _shell.RefreshGalleryTools();
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        var menu = CreatePages.Menu(MoreTool);
        FillTidy(menu);
        menu.IsOpen = true;
    }

    public void FillMore(ItemsControl menu)
    {
        var tidy = new MenuItem { Header = "片付け", Icon = new TextBlock { FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Text = "\uEA99" } };
        FillTidy(tidy);
        menu.Items.Add(tidy);
    }

    private void FillTidy(ItemsControl menu)
    {
        CreatePages.Add(menu, "古い除外した画像を片付ける…", () => _ = CleanAsync());
        CreatePages.Add(menu, "判定の記録を書き出す（CSV）…", ExportCsv);
        menu.Items.Add(new Separator());
        CreatePages.Add(menu, "画像のフォルダーを開く", () => OpenFolder(_hub.Store.ImagesDir));
        CreatePages.Add(menu, "動画のフォルダーを開く", () => OpenFolder(_hub.Store.VideosDir));
    }

    private async void OpenFolder(string folder)
    {
        if (!await CreatePages.OpenFolderAsync(_shell, folder))
            _shell.StatusText = "フォルダーがまだありません";
    }

    /// <summary>除外した画像のうち、日数がたって★のないものをごみ箱に入れる（数を見せてから）。</summary>
    internal async Task CleanAsync()
    {
        if (!_hub.IsReady)
            return;
        var days = _hub.Ui<int?>("rejectedDays") ?? 7;
        var (found, done) = (new Cleanup(0, 0, 0, []), new Cleanup(0, 0, 0, []));
        if (await _hub.TryAsync(() => Task.Run(() => found = _hub.Files.CleanRejected(days, apply: false))) is { } unread)
        {
            _shell.StatusText = "除外した画像を調べられませんでした: " + unread;
            return;
        }
        if (found.Items == 0)
        {
            _shell.StatusText = $"{days}日より前に除外した画像はありません（★を付けたものは残します）";
            return;
        }
        if (!_shell.ConfirmCreate($"除外した画像 {found.Items:N0} 枚をごみ箱に入れますか？", $"{days}日より前に除外した、★のない画像です。生成した記録は残ります。",
                [$"{found.Files:N0} ファイル・{Sizes.Text(found.Bytes)}"], "ごみ箱に入れる"))
            return;
        if (await _hub.TryAsync(() => Task.Run(() => done = _hub.Files.CleanRejected(days, apply: true))) is { } failed)
        {
            _shell.StatusText = "除外した画像をごみ箱に入れられませんでした: " + failed;
            _hub.RaiseResults();
            return;
        }
        _shell.StatusText = $"除外した画像 {done.Items:N0} 枚（{Sizes.Text(done.Bytes)}）をごみ箱に入れました" + (done.Failed.Count > 0 ? $"。{done.Failed.Count:N0} ファイルは入れられませんでした" : "");
        _hub.RaiseResults();
    }

    private void ExportCsv()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV|*.csv", FileName = "生成の判定.csv" };
        if (!_hub.IsReady || dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try { _shell.StatusText = $"{_hub.Store.ExportTrainingCsv(dialog.FileName):N0} 件の判定を書き出しました"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { _shell.StatusText = "書き出せませんでした: " + e.Message; }
    }
}
