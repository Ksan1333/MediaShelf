using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Views;

namespace MediaShelf.App.Collect;

/// <summary>帯に並べるサイト 1 つ（画面の名前・提供元（「URL から保存」は空）・今晩はもう見終わったか）。</summary>
internal sealed record RouteStop(string Name, string Source, bool Done = false);

/// <summary>帯に出すもの。画面（<see cref="CollectView"/>）がまとめて渡し、帯は描くだけ。</summary>
internal sealed record RouteBarView
{
    /// <summary>巡る順のサイト。</summary>
    public required IReadOnlyList<RouteStop> Route { get; init; }

    /// <summary>巡回に入っていないサイト（名前を付けて並べる）。</summary>
    public required IReadOnlyList<RouteStop> Others { get; init; }

    /// <summary>「作る」で使うものを探すサイト（「作る素材」の後に並べる）。</summary>
    public IReadOnlyList<RouteStop> Create { get; init; } = [];

    /// <summary>あまり使わないサイト（「ほかのサイト」の中。今いるサイトだけは外に出す）。</summary>
    public IReadOnlyList<RouteStop> Rare { get; init; } = [];

    /// <summary>右の欄を出しているか（右の欄のないサイトでは null）。</summary>
    public bool? Panel { get; init; }

    /// <summary>今出しているサイトの名前。</summary>
    public required string Current { get; init; }

    /// <summary>「〇〇に戻る」の〇〇（作者の画面などから開いたときだけ）。</summary>
    public string? Return { get; init; }

    /// <summary>ブラウザの画面か（YouTube は自分の画面なので、サイトの並びだけを出す）。</summary>
    public bool IsBrowser { get; init; }

    /// <summary>取込リストを出しているか。</summary>
    public bool IsList { get; init; }

    /// <summary>ページを読み込んでいる（リンクを押してから、ページが届くまで）。</summary>
    public bool IsLoading { get; init; }

    /// <summary>ページの中身。まだ届いていなければ null（読み込み中）。</summary>
    public PageBarState? Page { get; init; }

    /// <summary>「見終わったら」のボタンを押してよいか（ページが変わった直後は押せない）。</summary>
    public bool CanFinish { get; init; }

    /// <summary>もう見た作品を隠せるサイトか（隠せなければ薄くする）。</summary>
    public bool CanHide { get; init; }

    /// <summary>もう見た作品を隠す（隠せないサイトでは薄くする）。</summary>
    public bool Hide { get; init; }

    public bool NeedsFolder { get; init; }

    /// <summary>作品のページの保存のボタンの文。</summary>
    public string ItemLabel { get; init; } = "この作品を保存";

    /// <summary>保存してある作品のページに出す文。</summary>
    public string ItemDone { get; init; } = "保存済み";

    /// <summary>見終わったら次に行くサイト（null なら、巡り終わりで「届いたもの」へ）。</summary>
    public RouteStop? Next { get; init; }

    /// <summary>今日届いた数。</summary>
    public int Arrived { get; init; }

    /// <summary>まだ届いていない（待機中・保存中の）数。</summary>
    public int Waiting { get; init; }

    /// <summary>届いたものの新しい絵（3 枚まで）。</summary>
    public IReadOnlyList<ImageSource> Thumbs { get; init; } = [];

    public bool InRoute => Route.Any(s => s.Name == Current);
}

/// <summary>サイトの画面の上の帯。<see cref="Show"/> で描き、押されたら知らせるだけ（何をするかは <see cref="CollectView"/>）。</summary>
internal sealed partial class RouteBar : UserControl
{
    static readonly Brush CountBrush = Themes.Palette.Pick(0xFFB9DCFF, 0xFF0060C0);
    static readonly Brush TileBrush = Frozen(0x43, 0x43, 0x49);
    static readonly Brush BarBrush = Themes.Palette.Brush("Surface"); // 帯の地（Theme.xaml の SurfaceBrush）。✓ や絵の輪に使う
    static readonly Brush LineBrush = Themes.Palette.Brush("Surface3");
    static readonly Brush DoneBrush = Themes.Palette.Brush("Accent");

    /// <summary>サイトのアイコンを押した（画面の名前）。</summary>
    public event Action<string>? SiteChosen;

    /// <summary>サイトのアイコンを右クリックした（画面の名前・その場所）。</summary>
    public event Action<string, FrameworkElement>? SiteMenuRequested;

    public event Action? ReturnChosen, ArrivedChosen, NextPageChosen, NextSiteChosen, ConfirmChosen, ItemChosen, BulkChosen, SiteModeChosen, FolderChosen, PanelChosen;

    /// <summary>もう見た作品を隠す・出すを切り替えた。</summary>
    public event Action<bool>? HideChanged;

    /// <summary>「…」を押した（メニューを出す場所）。</summary>
    public event Action<FrameworkElement>? MoreRequested;

    /// <summary>サイトのアイコン（提供元 → 画像。まだなければ null で、頭文字を出す）。</summary>
    public Func<string, ImageSource?> Icon { get; set; } = _ => null;

    /// <summary>サイトのボタン 1 つ（Count・Loading は今いるサイトだけ、Lines は巡る順のサイトだけ）。</summary>
    sealed record Site(RouteStop Stop, Button Button, Grid Tile, UIElement Check, TextBlock? Count, LoadingIndicator? Loading, Border[] Lines);

    readonly Dictionary<string, Site> sites = [];
    readonly List<UIElement> built = [];
    string layoutKey = "";
    RouteBarView? view;
    PageBarState? lastPage;

    public RouteBar() => InitializeComponent();

    /// <summary>今いるサイトの札に出している文（「未確認 18件」など。出していなければ空）。</summary>
    public string CountText => sites.Values.Select(s => s.Count?.Text).FirstOrDefault(t => t is not null) ?? "";

    static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void Show(RouteBarView next)
    {
        // ページを読み直している間は、前のページのボタンを淡色で残す（並びが動かないように）。サイトを替えたら残さない
        if (next.Page is not null || next.Current != view?.Current)
            lastPage = next.Page;
        view = next;
        var key = string.Join(',', next.Route.Select(s => s.Name)) + "|" + string.Join(',', next.Others.Concat(next.Rare).Select(s => s.Name)) + "|" + next.Create.Count + "|" + next.Current;
        if (key != layoutKey)
        {
            layoutKey = key;
            BuildSites(next);
        }
        foreach (var stop in next.Route.Concat(next.Others).Concat(next.Rare).Concat(next.Create))
        {
            if (sites.TryGetValue(stop.Name, out var site))
                UpdateSite(site, stop, next);
        }
        ShowArrived(next);
        ShowActions(next);
    }

    /// <summary>サイトのアイコンが分かったとき。</summary>
    public void RefreshIcon(string source)
    {
        foreach (var site in sites.Values.Where(s => s.Stop.Source == source))
            FillTile(site.Tile, site.Stop, site.Tile.Width);
        if (view?.Next is { } next && next.Source == source)
            NextSiteTile.Content = Tile(next, 26);
    }

    // ───────────── 左: 巡る順・届いたもの・ほかのサイト ─────────────

    void BuildSites(RouteBarView v)
    {
        var focused = sites.Values.Any(s => s.Button.IsKeyboardFocused);
        foreach (var element in built)
            Row.Children.Remove(element);
        built.Clear();
        sites.Clear();
        var at = Row.Children.IndexOf(ReturnButton) + 1;
        foreach (var stop in v.Route)
        {
            // つなぐ線。幅が足りないときは短い線に替える
            Border[] lines = [Line(26, until: 5), Line(8, from: 5)];
            var site = BuildSite(stop, v, 34, lines);
            Insert(at++, site.Button);
            foreach (var line in lines)
                Insert(at++, line);
        }
        at = Row.Children.IndexOf(Divider) + 1;
        AddOthers(v.Others);
        if (v.Create.Count > 0)
        {
            var mark = new TextBlock { Text = "作る素材", FontSize = 13, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("SubtleTextBrush") };
            var line = new Border { Width = 1, Height = 24, Margin = new Thickness(4, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, Background = (Brush)FindResource("BorderBrush") };
            FitRow.SetUntil(mark, NamesUntil);
            FitRow.SetUntil(line, IconsUntil);
            Insert(at++, line);
            Insert(at++, mark);
            AddOthers(v.Create);
        }
        AddOthers(v.Rare.Where(s => s.Name == v.Current));
        Set(Divider, v.Others.Count + v.Create.Count + v.Rare.Count > 0);
        Set(OthersTextButton, v.Rare.Any(s => s.Name != v.Current));
        Set(OthersButton, v.Others.Concat(v.Create).Concat(v.Rare).Any(s => s.Name != v.Current));
        if (focused && sites.TryGetValue(v.Current, out var now))
            now.Button.Focus();

        void AddOthers(IEnumerable<RouteStop> stops)
        {
            foreach (var stop in stops)
            {
                var site = BuildSite(stop, v, stop.Name == v.Current ? 34 : 26, []);
                Insert(at++, site.Button);
                if (stop.Name == v.Current)
                {
                    site.Button.Margin = new Thickness(0, 0, 12, 0);
                    continue;
                }
                FitRow.SetUntil(site.Button, IconsUntil); // 狭いときは「ほかのサイト」の中に
                var name = new TextBlock { Text = stop.Name, FontSize = 14, Margin = new Thickness(7, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
                name.MouseLeftButtonUp += (_, _) => SiteChosen?.Invoke(stop.Name);
                name.ContextMenuOpening += (_, e) =>
                {
                    e.Handled = true;
                    SiteMenuRequested?.Invoke(stop.Name, site.Button);
                };
                FitRow.SetUntil(name, NamesUntil);
                Insert(at++, name);
                Insert(at++, new Border { Width = 8 }); // 名前を省いても、丸どうしがくっつかないように
                FitRow.SetUntil(built[^1], IconsUntil);
            }
        }

        void Insert(int index, UIElement element)
        {
            Row.Children.Insert(index, element);
            built.Add(element);
        }
    }

    /// <summary>サイトの名前を省く段階と、丸ごと「ほかのサイト」へ入れる段階。</summary>
    const int NamesUntil = 2, IconsUntil = 6;

    static Border Line(double width, int from = 0, int until = int.MaxValue)
    {
        var line = new Border { Width = width, Height = 3, CornerRadius = new CornerRadius(1.5), Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        FitRow.SetFrom(line, from);
        FitRow.SetUntil(line, until);
        return line;
    }

    Site BuildSite(RouteStop stop, RouteBarView v, double size, Border[] lines)
    {
        var current = stop.Name == v.Current;
        var tile = Tile(stop, size);
        // ✓（見終わった印）。アイコンの右下に少しはみ出す
        var check = new Border
        {
            Width = 21, Height = 21, CornerRadius = new CornerRadius(10.5), Margin = new Thickness(0, 0, -7, -6),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Background = DoneBrush, BorderThickness = new Thickness(2), BorderBrush = BarBrush, Visibility = Visibility.Collapsed,
            Child = Glyph("", 9),
        };
        var face = new Grid { Children = { tile, check } };
        TextBlock? count = null;
        LoadingIndicator? loading = null;
        object content = face;
        if (current)
        {
            loading = new LoadingIndicator { Diameter = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            face.Children.Add(loading);
            count = new TextBlock { FontSize = 13, LineHeight = 17, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, Foreground = CountBrush };
            var name = new TextBlock { Text = stop.Name, FontSize = 14, FontWeight = FontWeights.Bold, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
            content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { face, new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { name, count } } },
            };
        }
        var button = new Button { Style = (Style)FindResource("SiteButton"), Tag = current, Content = content };
        AutomationProperties.SetName(button, stop.Name);
        button.Click += (_, _) => SiteChosen?.Invoke(stop.Name);
        // 右クリックと、キーボードのメニューのキー
        button.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            SiteMenuRequested?.Invoke(stop.Name, button);
        };
        return sites[stop.Name] = new Site(stop, button, tile, check, count, loading, lines);
    }

    TextBlock Glyph(string text, double size) => new()
    {
        Text = text, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = size, Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>サイトのアイコン（丸い地にサイトの絵。まだ読めていなければ、サイトの色の丸に頭文字）。</summary>
    Grid Tile(RouteStop stop, double size)
    {
        var tile = new Grid { Width = size, Height = size };
        FillTile(tile, stop, size);
        return tile;
    }

    void FillTile(Grid tile, RouteStop stop, double size)
    {
        tile.Children.Clear();
        var image = stop.Source.Length > 0 ? Icon(stop.Source) : null;
        tile.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(size / 2),
            Background = image is not null || stop.Source.Length == 0 ? TileBrush : (Brush)new BrushConverter().ConvertFromString(DownloadJob.ColorOf(stop.Source))!,
        });
        if (image is not null)
        {
            var side = Math.Round(size * 0.6);
            var picture = new Image { Source = image, Width = side, Height = side, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            tile.Children.Add(picture);
        }
        else if (stop.Source.Length == 0)
            tile.Children.Add(Glyph("", Math.Round(size * 0.44))); // 「URL から保存」は、つなぐ輪の印
        else
            tile.Children.Add(new TextBlock
            {
                Text = stop.Name[..1].ToUpperInvariant(), FontSize = Math.Round(size * 0.44), FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
    }

    static void UpdateSite(Site site, RouteStop stop, RouteBarView v)
    {
        Set(site.Check, stop.Done);
        foreach (var line in site.Lines)
            line.Background = stop.Done ? DoneBrush : LineBrush;
        var current = stop.Name == v.Current;
        site.Button.ToolTip = stop.Name + (stop.Done ? "（見終わりました）" : "")
            + (current && v.IsBrowser && stop.Source.Length > 0 ? "\nもう一度押すと、最初のページを開きます" : "");
        if (site.Count is not { } count || site.Loading is not { } loading)
            return;
        loading.IsActive = v is { IsBrowser: true, IsList: false } && (v.IsLoading || v.Page is null);
        count.Text = !v.IsBrowser ? "" : v.IsList ? "確認・保存の一覧" : v.Page is not { } page ? "読み込み中…"
            : page.Kind is SitePageKind.List or SitePageKind.Creator && page.Shown > 0 ? page.Fresh > 0 ? $"未確認 {page.Fresh}件" : "未確認なし" : "";
        count.MinWidth = count.Text.Length > 0 ? 76 : 0; // 読み込み中と件数で、後ろの並びがずれないように
        Set(count, count.Text.Length > 0);
    }

    void ShowArrived(RouteBarView v)
    {
        ArrivedText.Text = v.Waiting > 0 ? $"届いたもの {v.Arrived}/{v.Arrived + v.Waiting}" : v.Arrived > 0 ? $"届いたもの {v.Arrived}" : "届いたもの";
        ArrivedButton.ToolTip = ArrivedText.ToolTip = v.Waiting > 0 ? $"今日は {v.Arrived}件届き、あと {v.Waiting}件を保存しています。押すとダウンロードを開きます"
            : v.Arrived > 0 ? $"今日届いた {v.Arrived}件を見ます（ダウンロード）" : "ダウンロードを開きます";
        AutomationProperties.SetName(ArrivedButton, ArrivedText.Text);
        Set(ArrivedIcon, v.Thumbs.Count == 0);
        if (ArrivedThumbs.Children.OfType<Border>().Select(b => b.Tag).SequenceEqual(v.Thumbs))
            return;
        ArrivedThumbs.Children.Clear();
        foreach (var image in v.Thumbs)
            ArrivedThumbs.Children.Add(new Border
            {
                // 縦長の絵を少しずつ重ねる。輪は帯の地の色
                Width = 31, Height = 40, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(2), BorderBrush = BarBrush, Tag = image,
                Margin = new Thickness(ArrivedThumbs.Children.Count == 0 ? -2 : -15, 0, 0, 0),
                Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill },
            });
    }

    // ───────────── 右: 見終わったら・この作品を保存 ─────────────

    void ShowActions(RouteBarView v)
    {
        var page = v.Page ?? lastPage ?? new PageBarState(SitePageKind.None);
        var site = v is { IsBrowser: true, IsList: false };
        var item = site && page.Kind == SitePageKind.Item;
        var listing = site && page.Kind is SitePageKind.List or SitePageKind.Creator;

        Set(ReturnButton, v.Return is not null);
        ReturnText.Text = $"{v.Return}に戻る";
        ReturnButton.ToolTip = $"{v.Return}の画面に戻ります";

        var hiding = listing && page.Seen > 0;
        Set(HideToggle, hiding);
        Set(HideText, hiding);
        HideToggle.IsChecked = v.Hide;
        HideText.Text = $"見たもの {page.Seen}件を{(v.CanHide ? "隠す" : "薄くする")}";
        HideToggle.ToolTip = HideText.ToolTip = "このページを開いたときに、もう確認済み・保存済みだった作品を" + (v.CanHide ? "隠します" : "薄くします");
        AutomationProperties.SetName(HideToggle, HideText.Text);

        Set(FolderButton, v.IsBrowser && v.NeedsFolder);
        Set(MoreButton, v.IsBrowser);
        Set(PanelButton, v.Panel is not null);
        PanelButton.ToolTip = v.Panel == true ? "右の欄を閉じる" : "右の欄を出す（ページの中身・探し方・保存したもの）";
        AutomationProperties.SetName(PanelButton, v.Panel == true ? "右の欄を閉じる" : "右の欄を出す");

        Set(BulkButton, (item || site && page.Kind == SitePageKind.Creator) && page.Bulk.Length > 0);
        BulkText.Text = item && page.Bulk != PageBarState.ThisUser ? $"「{page.Bulk}」を全部保存" : "この人の作品を全部保存";
        BulkButton.IsEnabled = v.Page is not null;

        // 見終わったら: 次のページ・次のサイト（巡回に入っていないサイトでは、確認済みにするだけ）
        var shown = page.Shown > 0 ? $"いま並んでいる {page.Shown}件を確認済みにして、" : "";
        Set(NextPageButton, listing && page.Next > 0);
        NextPageButton.Content = $"{page.Next}ページ目へ";
        NextPageButton.ToolTip = $"{shown}次のページを開きます";
        Set(ConfirmButton, listing && !v.InRoute && page.Shown > 0);
        ConfirmButton.ToolTip = $"いま並んでいる {page.Shown}件を確認済みにします";
        Set(NextSiteButton, site && v.InRoute && !item);
        var nextName = v.Next?.Name ?? "";
        if (NextSiteTile.Tag as string != nextName)
        {
            NextSiteTile.Tag = nextName;
            NextSiteTile.Content = v.Next is { } stop ? Tile(stop, 26) : null;
            Set(NextSiteTile, v.Next is not null);
        }
        NextSiteText.Text = v.Next is null ? "届いたものへ" : $"{nextName}へ";
        NextSiteButton.ToolTip = shown + (v.Next is null ? "ダウンロードを開きます" : $"{nextName} を開きます");
        NextPageButton.IsEnabled = ConfirmButton.IsEnabled = NextSiteButton.IsEnabled = v.Page is not null && v.CanFinish;
        Set(DoneText, IsSet(NextPageButton) || IsSet(ConfirmButton) || IsSet(NextSiteButton));

        // 作品のページ: この作品を保存（待機中・保存中は、もう一度押すと取りやめ）
        var busy = page.Item is SiteItemState.Queued or SiteItemState.Busy;
        ItemText.Text = !item ? "" : page.Item switch
        {
            SiteItemState.Queued => "待機中",
            SiteItemState.Busy => page.Percent >= 0 ? $"保存中 {page.Percent}%" : "保存中",
            SiteItemState.Saved => v.ItemDone,
            SiteItemState.Failed => "保存できませんでした",
            _ => "",
        };
        Set(ItemText, ItemText.Text.Length > 0);
        ItemText.Foreground = (Brush)FindResource(page.Item switch { SiteItemState.Saved => "SuccessBrush", SiteItemState.Failed => "DangerTextBrush", _ => "Accent2Brush" });
        Set(ItemButton, item && page.Item != SiteItemState.Saved);
        ItemButton.Content = busy ? "取りやめる" : page.Item == SiteItemState.Failed ? "もう一度保存" : v.ItemLabel;
        ItemButton.Style = (Style)FindResource(busy ? "BarButton" : "BarPrimary");
        ItemButton.IsEnabled = v.Page is not null;

        Set(SiteModeButton, v is { IsBrowser: true, IsList: true });
    }

    static void Set(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    static bool IsSet(UIElement element) => element.Visibility == Visibility.Visible;

    void OnReturn(object sender, RoutedEventArgs e) => ReturnChosen?.Invoke();
    void OnArrived(object sender, RoutedEventArgs e) => ArrivedChosen?.Invoke();
    void OnArrivedText(object sender, MouseButtonEventArgs e) => ArrivedChosen?.Invoke();
    void OnHideToggle(object sender, RoutedEventArgs e) => HideChanged?.Invoke(HideToggle.IsChecked == true);
    void OnHideText(object sender, MouseButtonEventArgs e) => HideChanged?.Invoke(HideToggle.IsChecked != true);
    void OnFolder(object sender, RoutedEventArgs e) => FolderChosen?.Invoke();
    void OnPanel(object sender, RoutedEventArgs e) => PanelChosen?.Invoke();
    void OnMore(object sender, RoutedEventArgs e) => MoreRequested?.Invoke(MoreButton);
    void OnBulk(object sender, RoutedEventArgs e) => BulkChosen?.Invoke();
    void OnNextPage(object sender, RoutedEventArgs e) => NextPageChosen?.Invoke();
    void OnNextSite(object sender, RoutedEventArgs e) => NextSiteChosen?.Invoke();
    void OnConfirm(object sender, RoutedEventArgs e) => ConfirmChosen?.Invoke();
    void OnItem(object sender, RoutedEventArgs e) => ItemChosen?.Invoke();
    void OnSiteMode(object sender, RoutedEventArgs e) => SiteModeChosen?.Invoke();

    /// <summary>「ほかのサイト」: 名前で選ぶメニュー。狭くて帯に出せなかったサイトも入る。</summary>
    void OnOthers(object sender, RoutedEventArgs e)
    {
        if (view is null)
            return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };
        foreach (var stop in InMenu())
        {
            var entry = new MenuItem { Header = stop.Name, Icon = Tile(stop, 18) };
            entry.Click += (_, _) => SiteChosen?.Invoke(stop.Name);
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    /// <summary>「ほかのサイト」のメニューに出すサイト（今の幅で、帯に出ていないもの）。</summary>
    internal IReadOnlyList<RouteStop> InMenu() => view is null ? []
        : [.. view.Others.Concat(view.Create).Where(s => s.Name != view.Current && !Row.Shows(sites[s.Name].Button)), .. view.Rare.Where(s => s.Name != view.Current)];
}
