using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Views;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの一覧のページから読み取った作品を、サイトのページの代わりに絵で並べる（Rule34Video・hitomi.la・Pawchive）。
/// 押すと保存、もう一度押すと取りやめ、右クリックでメニュー。「続きを読む」は、確認済みにせずに次のページの作品を足す。
/// 何をするかは持たず、<see cref="SitePage"/> に知らせる。
/// </summary>
internal sealed class SiteItemsView : UserControl
{
    private readonly Shelf _shelf;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _empty;
    private readonly TextBlock _emptyTitle;
    private readonly Button _reveal, _emptyMore, _more;
    private readonly LoadingIndicator _loading;

    /// <summary>今のページより前に足したもの・今のページのもの。</summary>
    private List<SiteItem> _earlier = [], _page = [];

    private bool _isRevealed;
    private readonly SiteItemPreview _preview = new();

    /// <param name="wide">絵が横長のサイトか（動画）。</param>
    /// <param name="fits">絵の形に合わせて幅を変え、行の高さをそろえて並べる（hitomi.la・Pawchive）。</param>
    /// <param name="authors">題名の下に作者を出す（hitomi.la）。</param>
    public SiteItemsView(bool wide, bool fits = false, bool authors = false)
    {
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) });
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = (FontFamily)FindResource("UiFont");
        Focusable = false;
        _shelf = new Shelf(this, wide, fits, authors);
        _preview.PictureWidth = _shelf.PictureWidth;
        _more = MoreButton();
        _more.Margin = new Thickness(0, 20, 0, 28);
        _scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = new StackPanel { Margin = new Thickness(0, 0, 10, 0), Children = { _shelf, _more } } };
        _scroll.ScrollChanged += (_, _) => WantPictures();

        _emptyTitle = new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        _reveal = new Button { Content = "見たものも出す", Style = (Style)FindResource("GhostButton"), FontSize = 14, Margin = new Thickness(6, 0, 6, 0) };
        _reveal.Click += (_, _) => { _isRevealed = true; Arrange(); };
        _emptyMore = MoreButton();
        _emptyMore.Margin = new Thickness(6, 0, 6, 0);
        _empty = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 520, Visibility = Visibility.Collapsed,
            Children = { _emptyTitle, new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0), Children = { _reveal, _emptyMore } } },
        };
        _loading = new LoadingIndicator { Text = "サイトを開いています…", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("SubtleTextBrush") };
        Content = new Grid { Children = { _scroll, _empty, _loading } };
        IsVisibleChanged += (_, _) => { if (!IsVisible) _preview.Stop(); WantPictures(); };
        Unloaded += (_, _) => _preview.Stop();

        Button MoreButton()
        {
            var button = new Button { Content = "続きを読む", Style = (Style)FindResource("GhostButton"), FontSize = 14, MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Center, ToolTip = "確認済みにせずに、次のページの作品を下に足します" };
            button.Click += (_, _) => ReadMore();
            return button;
        }
    }

    /// <summary>押した（保存・取りやめ）。</summary>
    public event Action<SiteItem>? Pressed;

    /// <summary>作品のページを開く。</summary>
    public event Action<SiteItem>? Opened;

    /// <summary>「続きを読む」。</summary>
    public event Action? MoreRequested;

    /// <summary>並んでいるもの・その様子が変わった（帯の数が変わる）。</summary>
    public event Action? Changed;

    /// <summary>右クリックのメニューの中身。</summary>
    public Action<SiteItem, ContextMenu>? FillMenu { get; init; }

    /// <summary>絵のファイルを取ってくる（取れなければ null）。true なら、控えを使わずに取り直す。</summary>
    public Func<SiteItem, bool, Task<string?>>? FetchPicture { get; init; }

    /// <summary>乗せたときに流す短い動画（<see cref="SiteItemPreview.FetchTeaser"/>）。</summary>
    public Func<SiteItem, CancellationToken, Task<string?>>? FetchTeaser { init => _preview.FetchTeaser = value; }

    /// <summary>乗せたときに見せるページの絵（<see cref="SiteItemPreview.FetchPages"/>）。</summary>
    public Func<SiteItem, CancellationToken, IAsyncEnumerable<(string Path, string Label)>>? FetchPages { init => _preview.FetchPages = value; }

    /// <summary>作品の記録（ページ数・作者）を取ってくる（hitomi.la。読めなければ null）。</summary>
    public Func<SiteItem, CancellationToken, Task<HitomiGallery?>>? FetchGallery { get; init; }

    /// <summary>読み取った作品の全部（隠しているものも）。</summary>
    public IEnumerable<SiteItem> Items => _earlier.Concat(_page);

    public bool IsEmpty => _page.Count == 0 && _earlier.Count == 0;

    /// <summary>並べて見せている作品。</summary>
    internal IReadOnlyList<SiteItemTile> Tiles => _shelf.Tiles;

    internal Button MoreButton => _empty.IsVisible ? _emptyMore : _more;

    /// <summary>隠している数。</summary>
    public int HiddenCount { get; private set; }

    /// <summary>もう見た作品を隠すか。</summary>
    public bool Hide
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            _isRevealed = false;
            Arrange();
        }
    }

    /// <summary>次のページがあるか（「続きを読む」を出す）。</summary>
    public bool HasNext
    {
        get;
        set
        {
            field = value;
            UpdateAreas();
        }
    }

    /// <summary>ページを読み込んでいる。並んでいるものは薄くし、まだ何もなければ印を出す。</summary>
    public bool IsLoading
    {
        get;
        set
        {
            field = value;
            UpdateAreas();
        }
    }

    /// <summary>「続きを読む」で、次のページを待っている。</summary>
    public bool IsReadingMore { get; private set; }

    /// <summary>絵のぼかし（設定の「ぼかし」）。</summary>
    public (double Radius, bool RevealOnHover) Blur
    {
        get;
        set
        {
            field = value;
            foreach (var tile in _shelf.Tiles)
                tile.Blur = value;
        }
    }

    public void ReadMore()
    {
        if (IsReadingMore || IsLoading || !HasNext)
            return;
        IsReadingMore = true;
        UpdateAreas();
        MoreRequested?.Invoke();
    }

    /// <summary>続きが来なかった（作品のないページが出た・時間切れ）。</summary>
    public void StopReading()
    {
        if (!IsReadingMore)
            return;
        IsReadingMore = false;
        UpdateAreas();
    }

    /// <summary>
    /// ページの作品が届いた。同じページなら（並びの続きが遅れて届いた・作品のページから戻った）中身を合わせ、「続きを読む」なら下に足し、ほかのページなら入れ替える。
    /// </summary>
    /// <param name="setState">初めて並べる作品の、確認・保存の様子を入れる。</param>
    public void Show(IReadOnlyList<SiteFound> found, Action<IReadOnlyList<SiteItem>> setState)
    {
        if (found.Count == 0)
            return;
        var known = Items.ToDictionary(i => i.Id);
        var onPage = _page.Select(i => i.Id).ToHashSet();
        var same = onPage.Count > 0 && found.Count(f => onPage.Contains(f.Id)) * 2 >= Math.Min(onPage.Count, found.Count);
        var toTop = false;
        if (!same)
        {
            if (IsReadingMore)
                _earlier = [.. Items];
            else
            {
                (_earlier, known, _isRevealed) = ([], [], false);
                toTop = true;
            }
            IsReadingMore = false;
        }
        var before = _earlier.Select(i => i.Id).ToHashSet();
        var (page, made) = (new List<SiteItem>(), new List<SiteItem>());
        foreach (var f in found.DistinctBy(f => f.Id).Where(f => !before.Contains(f.Id)))
        {
            if (!known.TryGetValue(f.Id, out var item))
                made.Add(item = new SiteItem(f));
            else
                item.Learn(f);
            page.Add(item);
        }
        _page = page;
        if (made.Count > 0)
            setState(made);
        Arrange();
        if (toTop)
        {
            _shelf.Select(null);
            _scroll.ScrollToTop();
        }
    }

    /// <summary>確認・保存の様子が変わった作品を描き直す。</summary>
    public void Refresh(IReadOnlyCollection<SiteItem> changed)
    {
        if (changed.Count == 0)
            return;
        // 隠すものは、並べたときに決まる（押したものが目の前で消えないように）ので、並べ直さない
        foreach (var tile in _shelf.Tiles.Where(t => changed.Contains(t.Item)))
            tile.Repaint();
        Changed?.Invoke();
    }

    public void FocusItems() => _shelf.Focus();

    private void Arrange()
    {
        var all = Items.ToList();
        var shown = Hide && !_isRevealed ? all.Where(i => !i.IsHidable).ToList() : all;
        HiddenCount = all.Count - shown.Count;
        _shelf.Show(shown);
        if (_preview.Tile is { } moving && !_shelf.Tiles.Contains(moving))
            _preview.Stop();
        UpdateAreas();
        Dispatcher.BeginInvoke(WantPictures, System.Windows.Threading.DispatcherPriority.Loaded); // 並べ終わって、場所が決まってから
        Changed?.Invoke();
    }

    private void UpdateAreas()
    {
        var empty = !IsEmpty && _shelf.Tiles.Count == 0;
        _emptyTitle.Text = $"このページの作品は、もう全部見ています（{HiddenCount}件を隠しています）";
        _empty.Visibility = empty && !IsLoading ? Visibility.Visible : Visibility.Collapsed;
        foreach (var more in (Button[])[_more, _emptyMore])
        {
            more.Visibility = HasNext || IsReadingMore ? Visibility.Visible : Visibility.Collapsed;
            more.IsEnabled = !IsReadingMore && !IsLoading;
            more.Content = IsReadingMore ? "続きを読んでいます…" : "続きを読む";
        }
        _scroll.Visibility = IsEmpty || empty ? Visibility.Collapsed : Visibility.Visible;
        _scroll.Opacity = IsLoading && !IsReadingMore ? 0.45 : 1; // 次のページへ移っている
        _loading.IsActive = IsLoading && (IsEmpty || empty);
    }

    private void OpenMenu(SiteItem item, FrameworkElement target, bool atMouse)
    {
        var menu = new ContextMenu { PlacementTarget = target, Style = (Style)FindResource("DarkContextMenu") };
        if (!atMouse)
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        FillMenu?.Invoke(item, menu);
        if (menu.Items.Count > 0)
            menu.IsOpen = true;
    }

    // ───────────── 絵 ─────────────

    private const int Readers = 6, PictureTries = 4;

    /// <summary>読めなかった絵を取り直すまで（2 回目からは、回数の分だけ長く待つ）。</summary>
    internal static TimeSpan PictureRetry { get; set; } = TimeSpan.FromSeconds(2);

    private readonly HashSet<SiteItem> _reading = [];

    /// <summary>絵を読み終えているか（見本の画面・テスト）。</summary>
    internal bool HasPictures => _reading.Count == 0 && !_shelf.Tiles.Any(NeedsPicture);

    private static bool NeedsPicture(SiteItemTile tile) => tile.Item is { Picture: null, HasNoPicture: false };

    /// <summary>見えているもの・もうすぐ見えるものの絵を読み、遠くへ離れたものの絵は手放す。</summary>
    internal void WantPictures()
    {
        if (!IsVisible && PresentationSource.FromVisual(this) is not null || FetchPicture is null)
            return;
        var height = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : 1000;
        var (top, bottom) = (_scroll.VerticalOffset, _scroll.VerticalOffset + height);
        for (var i = 0; i < _shelf.Tiles.Count; i++)
        {
            var (tile, at) = (_shelf.Tiles[i], _shelf.TopOf(i));
            if (at > top - height * 4 && at < bottom + height * 4)
                continue;
            if (tile.Item.Picture is null)
                continue;
            tile.Item.Picture = null;
            tile.Repaint();
        }
        foreach (var tile in _shelf.Tiles.Where((t, i) => NeedsPicture(t) && _shelf.TopOf(i) is var at && at > top - height && at < bottom + height).ToList())
        {
            if (_reading.Count >= Readers)
                break;
            if (_reading.Add(tile.Item))
                _ = ReadAsync(tile.Item);
        }
        if (FetchGallery is null)
            return;
        foreach (var tile in _shelf.Tiles.Where((t, i) => NeedsGallery(t.Item) && _shelf.TopOf(i) is var at && at > top - height && at < bottom + height).ToList())
        {
            if (_asking.Count >= Askers)
                break;
            if (NeedsGallery(tile.Item))
                _ = AskAsync(tile.Item);
        }
    }

    /// <summary>作品の記録を同時に読む数と、読めなかったときも含めて読む回数。</summary>
    private const int Askers = 3, GalleryTries = 2;

    private readonly HashSet<SiteItem> _asking = [];

    /// <summary>ページ数がまだ分からないか（絵の URL のない作品は、記録の場所が分からないので聞かない）。</summary>
    private bool NeedsGallery(SiteItem item) => item is { Pages: 0, Gallery: null, Thumb: not null, GalleryFailures: < GalleryTries } && !_asking.Contains(item);

    /// <summary>見えている作品のページ数・作者を読む。</summary>
    private async Task AskAsync(SiteItem item)
    {
        HitomiGallery? gallery = null;
        _asking.Add(item);
        try
        {
            gallery = await FetchGallery!(item, CancellationToken.None);
        }
        catch (Exception ex)
        {
            CrashLog.Write($"作品の記録を読めなかった: {ex.GetType().Name}: {ex.Message}"); // 読めなかった回数に数えて、何度も聞かない
        }
        finally
        {
            _asking.Remove(item);
        }
        if (gallery is null)
            item.GalleryFailures++;
        else
        {
            var before = item.Aspect;
            item.Learn(gallery);
            if (item.Aspect != before)
                _shelf.Reshape();
            _shelf.Tiles.FirstOrDefault(t => t.Item == item)?.Repaint();
        }
        WantPictures(); // 次のもの
    }

    private async Task ReadAsync(SiteItem item)
    {
        ImageSource? picture = null;
        try
        {
            if (item.Thumb is not null && await FetchPicture!(item, item.PictureFailures > 0) is { } path)
                picture = await Task.Run(() => SitePicture.Load(path, _shelf.PictureWidth));
        }
        catch (Exception ex)
        {
            CrashLog.Write($"作品の絵を読めなかった: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _reading.Remove(item);
        }
        (item.Picture, item.HasNoPicture) = (picture, picture is null);
        if (picture is not null)
        {
            item.PictureFailures = 0;
            var aspect = picture.Width / picture.Height;
            if (double.IsFinite(aspect) && aspect > 0 && Math.Abs(aspect - (item.Aspect ?? 0)) > 0.01)
            {
                item.Aspect = aspect;
                _shelf.Reshape();
            }
        }
        else if (item.Thumb is not null && ++item.PictureFailures < PictureTries)
            _ = RetryAsync(item);
        _shelf.Tiles.FirstOrDefault(t => t.Item == item)?.Repaint();
        WantPictures(); // 次のもの
    }

    /// <summary>通信が切れた・サイトが混んでいた絵は、間を置いて取り直す。</summary>
    private async Task RetryAsync(SiteItem item)
    {
        await Task.Delay(PictureRetry * item.PictureFailures);
        item.HasNoPicture = false;
        WantPictures();
    }

    // ───────────── 並べる ─────────────

    /// <summary>絵を幅いっぱいに並べる（同じ大きさか、絵の形に合わせた幅）。矢印で選び、Enter・Space で押す。</summary>
    private sealed class Shelf : Panel
    {
        private const double Gap = 14;

        private readonly SiteItemsView _owner;
        private readonly double _minWidth, _ratio;
        private readonly bool _fits, _authors;
        private double _width = 1000;

        /// <summary>タイルの場所（<see cref="Tiles"/> と同じ並び）。</summary>
        private List<Rect> _places = [];
        private SiteItemTile? _current;

        public Shelf(SiteItemsView owner, bool wide, bool fits, bool authors)
        {
            (_fits, _authors) = (fits, authors);
            (_owner, _minWidth, _ratio) = (owner, wide ? 236 : 178, wide ? 9.0 / 16 : 1.36);
            Background = Brushes.Transparent;
            Focusable = true;
            FocusVisualStyle = null; // 選んでいる絵に枠を出す
            AutomationProperties.SetName(this, "サイトの作品");
        }

        public List<SiteItemTile> Tiles { get; private set; } = [];

        /// <summary>絵を読む幅（画素）。</summary>
        public int PictureWidth => (int)Math.Ceiling(_minWidth * (_fits ? 3 : 2));

        public double TopOf(int index) => _places[index].Top;

        /// <summary>絵の形が分かった（形に合わせて並べているときだけ、並べ直す）。</summary>
        public void Reshape()
        {
            if (_fits)
                InvalidateMeasure();
        }

        public void Show(IReadOnlyList<SiteItem> items)
        {
            var old = Tiles.ToDictionary(t => t.Item);
            Tiles = [.. items.Select(i => old.Remove(i, out var tile) ? tile : Make(i))];
            foreach (var gone in old.Values)
            {
                gone.Item.Picture = null;
                Children.Remove(gone);
                if (gone == _current)
                    _current = null;
            }
            foreach (var tile in Tiles)
            {
                if (VisualTreeHelper.GetParent(tile) is null)
                    Children.Add(tile);
                tile.Repaint();
            }
            _places = Place(_width);
            InvalidateMeasure();
            InvalidateArrange();
        }

        private SiteItemTile Make(SiteItem item)
        {
            var tile = new SiteItemTile(item) { Blur = _owner.Blur, ShowsAuthor = _authors };
            tile.Pressed += t => { Select(t); _owner.Pressed?.Invoke(t.Item); };
            tile.Opened += t => { Select(t); _owner.Opened?.Invoke(t.Item); };
            tile.HoverChanged += (t, hover) =>
            {
                if (hover)
                    _owner._preview.Start(t);
                else if (_owner._preview.Tile == t)
                    _owner._preview.Stop();
            };
            return tile;
        }

        public void Select(SiteItemTile? tile)
        {
            if (_current == tile)
                return;
            _current?.IsCurrent = false;
            _current = tile;
            ShowCurrent();
        }

        /// <summary>選んでいる枠は、キーボードで動かしているときだけ出す。</summary>
        private void ShowCurrent() => _current?.IsCurrent = IsKeyboardFocused && InputManager.Current.MostRecentInputDevice is KeyboardDevice;

        protected override Size MeasureOverride(Size available)
        {
            var width = double.IsFinite(available.Width) ? available.Width : 1000;
            _width = width;
            _places = Place(width);
            for (var i = 0; i < Tiles.Count; i++)
                Tiles[i].Measure(_places[i].Size);
            InvalidateArrange(); // 高さが同じままでも、行の中の幅が変わっていることがある
            return new Size(width, _places.Count > 0 ? _places[^1].Bottom : 0);
        }

        private List<Rect> Place(double width)
        {
            var caption = SiteItemTile.CaptionHeightOf(_authors);
            if (_fits)
                return SiteRows.Place([.. Tiles.Select(t => t.Item.Aspect)], width, Gap, caption);
            var columns = Math.Max(1, (int)((width + Gap) / (_minWidth + Gap)));
            var tileWidth = Math.Max(1, Math.Floor((width - Gap * (columns - 1)) / columns));
            var tileHeight = Math.Round(tileWidth * _ratio) + caption;
            return [.. Enumerable.Range(0, Tiles.Count).Select(i => new Rect(i % columns * (tileWidth + Gap), i / columns * (tileHeight + Gap), tileWidth, tileHeight))];
        }

        /// <summary>上（-1）か下（1）の行の、いちばん近い絵。行がなければ今のまま。</summary>
        private int Beside(int at, int step)
        {
            if (at < 0)
                return 0;
            var from = _places[at];
            var next = at;
            while (next >= 0 && next < _places.Count && _places[next].Top == from.Top)
                next += step;
            if (next < 0 || next >= _places.Count)
                return at;
            var row = _places[next].Top;
            var middle = from.Left + from.Width / 2;
            return Enumerable.Range(0, _places.Count).Where(i => _places[i].Top == row).MinBy(i => Math.Abs(_places[i].Left + _places[i].Width / 2 - middle));
        }

        protected override Size ArrangeOverride(Size final)
        {
            for (var i = 0; i < Tiles.Count; i++)
                Tiles[i].Arrange(_places[i]);
            return final;
        }

        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.ChangedButton == MouseButton.Middle)
                e.Handled = true; // 押したままのスクロールにしない
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            if (_current is null && Tiles.Count > 0)
                _current = Tiles[0];
            ShowCurrent();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            _current?.IsCurrent = false;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Handled || Tiles.Count == 0 || Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Control))
                return;
            var at = _current is null ? -1 : Tiles.IndexOf(_current);
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (e.Key != Key.Enter || at < 0)
                    return;
                e.Handled = true;
                _owner.Opened?.Invoke(Tiles[at].Item); // Ctrl+Enter: 作品のページ
                return;
            }
            int? to = e.Key switch
            {
                Key.Left => at - 1,
                Key.Right => at + 1,
                Key.Up => Beside(at, -1),
                Key.Down => Beside(at, 1),
                Key.Home => 0,
                Key.End => Tiles.Count - 1,
                _ => null,
            };
            if (to is { } next)
            {
                e.Handled = true;
                if (next < 0 || next >= Tiles.Count)
                    return;
                Select(Tiles[next]);
                Tiles[next].BringIntoView();
            }
            else if (e.Key is Key.Enter or Key.Space && at >= 0)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                    _owner.Pressed?.Invoke(Tiles[at].Item);
            }
        }

        protected override void OnContextMenuOpening(ContextMenuEventArgs e)
        {
            base.OnContextMenuOpening(e);
            e.Handled = true;
            var byKey = e.CursorLeft < 0;
            if ((byKey ? _current : e.OriginalSource as SiteItemTile) is not { } tile)
                return;
            Select(tile);
            _owner.OpenMenu(tile.Item, tile, atMouse: !byKey);
        }

        protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

        private sealed class Peer(Shelf owner) : FrameworkElementAutomationPeer(owner)
        {
            protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

            protected override string GetClassNameCore() => nameof(SiteItemsView);
        }
    }
}
