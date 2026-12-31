using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Views;

namespace MediaShelf.App.Collect;

/// <summary>帯に並べるサイト 1 つ（画面の名前・提供元）。</summary>
internal sealed record SiteTab(string Name, string Source);

/// <summary>帯に出すもの。画面（<see cref="CollectView"/>）がまとめて渡し、帯は描くだけ。</summary>
internal sealed record SiteBarView
{
    /// <summary>並べるサイト（左から）。</summary>
    public required IReadOnlyList<SiteTab> Sites { get; init; }

    /// <summary>右の欄を出しているか（右の欄のないサイトでは null）。</summary>
    public bool? Panel { get; init; }

    /// <summary>今出しているサイトの名前。</summary>
    public required string Current { get; init; }

    /// <summary>「〇〇に戻る」の〇〇（作者別などの画面から開いたとき）。</summary>
    public string? Return { get; init; }

    /// <summary>「〇〇に戻る」の〇〇（ほかのサイトのリンクから開いたとき）。</summary>
    public string? SiteReturn { get; init; }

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

    /// <summary>保存済みの作品も、もう一度保存できるか。</summary>
    public bool SavesAgain { get; init; }

    /// <summary>今日届いた数。</summary>
    public int Arrived { get; init; }

    /// <summary>まだ届いていない（待機中・保存中の）数。</summary>
    public int Waiting { get; init; }

    /// <summary>届いたものの新しい絵（3 枚まで）。</summary>
    public IReadOnlyList<ImageSource> Thumbs { get; init; } = [];

    /// <summary>AI のサイト: 右端は「届いたもの」ではなく、モデルと参考画像の「ダウンロード」。</summary>
    public bool IsModels { get; init; }

    /// <summary>右の欄にダウンロードを出している（右端のボタンを青くする）。</summary>
    public bool IsArrivals { get; init; }
}

/// <summary>サイトの画面の上の帯。<see cref="Show"/> で描き、押されたら知らせるだけ（何をするかは <see cref="CollectView"/>）。</summary>
internal sealed partial class SiteBar : UserControl
{
    static readonly Brush TileBrush = Frozen(0x43, 0x43, 0x49);
    static Brush BarBrush => Themes.Palette.Brush("Surface"); // 帯の地（Theme.xaml の SurfaceBrush）。✓ や絵の輪に使う

    /// <summary>サイトのアイコンを押した（画面の名前）。</summary>
    public event Action<string>? SiteChosen;

    /// <summary>サイトのアイコンを右クリックした（画面の名前・その場所）。</summary>
    public event Action<string, FrameworkElement>? SiteMenuRequested;

    public event Action? ReturnChosen, SiteReturnChosen, ArrivedChosen, ConfirmChosen, ItemChosen, BulkChosen, SiteModeChosen, FolderChosen, PanelChosen;

    /// <summary>もう見た作品を隠す・出すを切り替えた。</summary>
    public event Action<bool>? HideChanged;

    /// <summary>「…」を押した（メニューを出す場所）。</summary>
    public event Action<FrameworkElement>? MoreRequested;

    /// <summary>サイトのアイコン（提供元 → 画像。まだなければ null で、頭文字を出す）。</summary>
    public Func<string, ImageSource?> Icon { get; set; } = _ => null;

    /// <summary>サイトのボタン 1 つ（Small は、名前を省いた形。Count・Loading と Small は今いるサイトだけ）。</summary>
    sealed record Site(SiteTab Tab, Button Button, Grid[] Tiles, Button? Small = null, TextBlock? Count = null, LoadingIndicator? Loading = null);

    readonly Dictionary<string, Site> sites = [];
    readonly List<UIElement> built = [];
    string layoutKey = "";
    SiteBarView? view;
    PageBarState? lastPage;

    public SiteBar() => InitializeComponent();

    /// <summary>今いるサイトの札に出している文（「未確認 18件」など。出していなければ空）。</summary>
    public string CountText => sites.Values.Select(s => s.Count?.Text).FirstOrDefault(t => t is not null) ?? "";

    /// <summary>そのサイトのボタン（今の幅で出しているほう。テスト用）。</summary>
    internal Button ButtonOf(string name) => sites[name] is { Small: { } small } site && Row.Shows(small) ? small : sites[name].Button;

    /// <summary>左から並んでいるサイトと、名前も出しているか（テスト用）。</summary>
    internal IReadOnlyList<(string Site, bool Named)> Shown =>
        [.. from site in sites.Values
            let button = ButtonOf(site.Tab.Name)
            where Row.Shows(button)
            orderby button.TranslatePoint(default, Row).X
            select (site.Tab.Name, site.Small is null ? Row.Children.OfType<TextBlock>().Any(t => t.Text == site.Tab.Name && Row.Shows(t)) : button != site.Small)];

    static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public void Show(SiteBarView next)
    {
        // ページを読み直している間は、前のページのボタンを淡色で残す（並びが動かないように）。サイトを替えたら残さない
        if (next.Page is not null || next.Current != view?.Current)
            lastPage = next.Page;
        view = next;
        var key = string.Join(',', next.Sites.Select(s => s.Name)) + "|" + next.Current;
        if (key != layoutKey)
        {
            layoutKey = key;
            BuildSites(next);
        }
        foreach (var site in sites.Values)
            UpdateSite(site, next);
        ShowArrived(next);
        ShowActions(next);
    }

    /// <summary>サイトのアイコンが分かったとき。</summary>
    public void RefreshIcon(string source)
    {
        foreach (var site in sites.Values.Where(s => s.Tab.Source == source))
            foreach (var tile in site.Tiles)
                FillTile(tile, site.Tab, tile.Width);
    }

    // ───────────── 左: サイト ─────────────

    /// <summary>アイコンの大きさ（今いるサイトは札にするので、少し大きい）。</summary>
    const double IconSize = 28, CurrentSize = 34;

    /// <summary>幅が足りないときに省く段階: ほかのサイトの名前 → 広い間 → 今いるサイトの名前。</summary>
    const int NamesUntil = 2, WideUntil = 4, CurrentUntil = 5;

    void BuildSites(SiteBarView v)
    {
        var focused = sites.Values.Any(s => s.Button.IsKeyboardFocused || s.Small?.IsKeyboardFocused == true);
        foreach (var element in built)
            Row.Children.Remove(element);
        built.Clear();
        sites.Clear();
        var at = Row.Children.IndexOf(SiteReturnButton) + 1;
        foreach (var tab in v.Sites)
        {
            if (tab.Name == v.Current)
            {
                var now = BuildCurrent(tab);
                FitRow.SetUntil(now.Button, CurrentUntil);
                FitRow.SetFrom(now.Small!, CurrentUntil);
                Insert(now.Button);
                Insert(now.Small!);
            }
            else
            {
                var tile = Tile(tab, IconSize);
                var site = sites[tab.Name] = new Site(tab, SiteButton(tab, tile, current: false), [tile]);
                Insert(site.Button);
                var name = new TextBlock { Text = tab.Name, FontSize = 14, Margin = new Thickness(7, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Hand };
                name.MouseLeftButtonUp += (_, _) => SiteChosen?.Invoke(tab.Name);
                name.ContextMenuOpening += (_, e) =>
                {
                    e.Handled = true;
                    SiteMenuRequested?.Invoke(tab.Name, site.Button);
                };
                FitRow.SetUntil(name, NamesUntil);
                Insert(name);
            }
            var (wide, narrow) = (new Border { Width = 9 }, new Border { Width = 4 });
            FitRow.SetUntil(wide, WideUntil);
            FitRow.SetFrom(narrow, WideUntil);
            Insert(wide);
            Insert(narrow);
        }
        if (focused && sites.TryGetValue(v.Current, out var current))
            current.Button.Focus();

        void Insert(UIElement element)
        {
            Row.Children.Insert(at++, element);
            built.Add(element);
        }
    }

    /// <summary>今いるサイト。名前と件数の付いた札と、それも入らないほど狭いときの、アイコンだけの札。</summary>
    Site BuildCurrent(SiteTab tab)
    {
        var (tile, small) = (Tile(tab, CurrentSize), Tile(tab, IconSize));
        var loading = new LoadingIndicator { Diameter = CurrentSize, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var count = new TextBlock { FontSize = 13, LineHeight = 17, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        count.SetResourceReference(TextBlock.ForegroundProperty, "Accent2Brush");
        var name = new TextBlock { Text = tab.Name, FontSize = 14, FontWeight = FontWeights.Bold, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
        var face = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children =
            {
                new Grid { Children = { tile, loading } },
                new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { name, count } },
            },
        };
        var ring = new Border { BorderThickness = new Thickness(2), Padding = new Thickness(2), CornerRadius = new CornerRadius(IconSize / 2 + 4), Child = small };
        ring.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        return sites[tab.Name] = new Site(tab, SiteButton(tab, face, current: true), [tile, small], SiteButton(tab, ring, current: false), count, loading);
    }

    Button SiteButton(SiteTab tab, object content, bool current)
    {
        var button = new Button { Style = (Style)FindResource("SiteButton"), Tag = current, Content = content };
        AutomationProperties.SetName(button, tab.Name);
        button.Click += (_, _) => SiteChosen?.Invoke(tab.Name);
        // 右クリックと、キーボードのメニューのキー
        button.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            SiteMenuRequested?.Invoke(tab.Name, button);
        };
        return button;
    }

    /// <summary>サイトのアイコン（丸い地にサイトの絵。まだ読めていなければ、サイトの色の丸に頭文字）。</summary>
    Grid Tile(SiteTab tab, double size)
    {
        var tile = new Grid { Width = size, Height = size };
        FillTile(tile, tab, size);
        return tile;
    }

    void FillTile(Grid tile, SiteTab tab, double size)
    {
        tile.Children.Clear();
        var image = Icon(tab.Source);
        tile.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(size / 2),
            Background = image is not null ? TileBrush : (Brush)new BrushConverter().ConvertFromString(DownloadJob.ColorOf(tab.Source))!,
        });
        if (image is not null)
        {
            var side = Math.Round(size * 0.6);
            var picture = new Image { Source = image, Width = side, Height = side, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            tile.Children.Add(picture);
        }
        else
            tile.Children.Add(new TextBlock
            {
                Text = tab.Name[..1].ToUpperInvariant(), FontSize = Math.Round(size * 0.44), FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
    }

    static void UpdateSite(Site site, SiteBarView v)
    {
        var (tab, current) = (site.Tab, site.Tab.Name == v.Current);
        site.Button.ToolTip = tab.Name + (current && v.IsBrowser && tab.Source.Length > 0 ? "\nもう一度押すと、最初のページを開きます" : "");
        if (site.Count is not { } count || site.Loading is not { } loading)
            return;
        loading.IsActive = v is { IsBrowser: true, IsList: false } && (v.IsLoading || v.Page is null);
        count.Text = !v.IsBrowser ? "" : v.IsList ? "確認・保存の一覧" : v.Page is not { } page ? "読み込み中…"
            : page.Kind is SitePageKind.List or SitePageKind.Creator && page.Shown > 0 ? page.Fresh > 0 ? $"未確認 {page.Fresh}件" : "未確認なし" : "";
        count.MinWidth = count.Text.Length > 0 ? 76 : 0; // 読み込み中と件数で、後ろの並びがずれないように
        Set(count, count.Text.Length > 0);
        if (site.Small is { } small) // 名前と件数を省いた分は、乗せると出す
            small.ToolTip = count.Text.Length > 0 ? $"{site.Button.ToolTip}\n{count.Text}" : site.Button.ToolTip;
    }

    void ShowArrived(SiteBarView v)
    {
        ArrivedText.Text = v.IsModels ? v.Waiting > 0 ? $"ダウンロード中 {v.Waiting}" : "ダウンロード" : v.Waiting > 0 ? $"届いたもの {v.Arrived}/{v.Arrived + v.Waiting}" : v.Arrived > 0 ? $"届いたもの {v.Arrived}" : "届いたもの";
        ArrivedButton.Tag = v.IsArrivals;
        ArrivedButton.ToolTip = v.IsArrivals ? "ダウンロードの欄を閉じます"
            : v.IsModels ? "モデルと参考画像のダウンロードの進み具合を、右の欄に出します"
            : v.Waiting > 0 ? $"今日は {v.Arrived}件届き、あと {v.Waiting}件を保存しています。押すと右の欄に出します"
            : v.Arrived > 0 ? $"今日届いた {v.Arrived}件を、右の欄に出します" : "ダウンロードの欄を右に出します";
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

    // ───────────── 右: 確認済みにする・この作品を保存 ─────────────

    void ShowActions(SiteBarView v)
    {
        var page = v.Page ?? lastPage ?? new PageBarState(SitePageKind.None);
        var site = v is { IsBrowser: true, IsList: false };
        var item = site && page.Kind == SitePageKind.Item;
        var listing = site && page.Kind is SitePageKind.List or SitePageKind.Creator;

        Set(ReturnButton, v.Return is not null);
        ReturnText.Text = $"{v.Return}に戻る";
        ReturnButton.ToolTip = $"{v.Return}の画面に戻ります";
        Set(SiteReturnButton, v.SiteReturn is not null);
        SiteReturnText.Text = $"{v.SiteReturn}に戻る";
        SiteReturnButton.ToolTip = $"リンクを押した {v.SiteReturn} のページに戻ります";
        FitRow.SetUntil(SiteReturnButton, v.Return is null ? int.MaxValue : 1); // 2 つ並べて狭ければ省く（上の段の ← とサイトのアイコンでも戻れる）

        var hiding = listing && page.Seen > 0;
        Set(HideToggle, hiding);
        Set(HideText, hiding);
        HideToggle.IsChecked = v.Hide;
        HideText.Text = $"見たもの {page.Seen}件を{(v.CanHide ? "隠す" : "薄くする")}";
        HideToggle.ToolTip = HideText.ToolTip = v.CanHide
            ? "このページを開いたときに、もう確認済み・保存済みだった作品を隠します（隠さないときも、保存済みは灰色で出します）"
            : "このページを開いたときに、もう確認済みだった作品を薄くします（保存済みは、いつも灰色で出します）";
        AutomationProperties.SetName(HideToggle, HideText.Text);

        Set(FolderButton, v.IsBrowser && v.NeedsFolder);
        Set(MoreButton, v.IsBrowser);
        Set(PanelButton, v.Panel is not null);
        PanelButton.ToolTip = v.Panel == true ? "右の欄を閉じる" : "右の欄を出す（ページの中身・探し方・保存したもの）";
        AutomationProperties.SetName(PanelButton, v.Panel == true ? "右の欄を閉じる" : "右の欄を出す");

        Set(BulkButton, (item || site && page.Kind == SitePageKind.Creator) && page.Bulk.Length > 0);
        BulkText.Text = page.Bulk == PageBarState.Library ? "買った商品を全部保存" : item && page.Bulk != PageBarState.ThisUser ? $"「{page.Bulk}」を全部保存" : "この人の作品を全部保存";
        BulkButton.IsEnabled = v.Page is not null;

        var confirmed = page.Fresh == 0;
        Set(ConfirmButton, listing && page.Shown > 0);
        ConfirmButton.Content = confirmed ? "✓ 確認済み" : "確認済みにする";
        ConfirmButton.Style = (Style)FindResource(confirmed ? "BarButton" : "BarPrimary");
        ConfirmButton.ToolTip = confirmed ? "並んでいる作品は、もう確認済みです" : $"いま並んでいる {page.Shown}件を確認済みにします";
        ConfirmButton.IsEnabled = !confirmed && v.Page is not null && v.CanFinish;

        // 作品のページ: この作品を保存（待機中・保存中は、もう一度押すと取りやめ）
        var busy = page.Item is SiteItemState.Queued or SiteItemState.Busy;
        ItemText.Text = !item ? "" : page.Item switch
        {
            SiteItemState.Queued => "待機中",
            SiteItemState.Busy => page.Percent >= 0 ? $"保存中 {page.Percent}%" : "保存中",
            SiteItemState.Saved => v.ItemDone,
            SiteItemState.Failed => "保存できませんでした",
            SiteItemState.Stopped => "整理でよく消す作者です",
            _ => "",
        };
        Set(ItemText, ItemText.Text.Length > 0);
        ItemText.Foreground = (Brush)FindResource(page.Item switch { SiteItemState.Saved => "SuccessBrush", SiteItemState.Failed => "DangerTextBrush", SiteItemState.Stopped => "WarningBrush", _ => "Accent2Brush" });
        Set(ItemButton, item && (page.Item != SiteItemState.Saved || v.SavesAgain));
        ItemButton.Content = busy ? "取りやめる" : page.Item switch { SiteItemState.Failed => "もう一度保存", SiteItemState.Stopped => "それでも保存", SiteItemState.Saved => "もう一度保存…", _ => v.ItemLabel };
        ItemButton.Style = (Style)FindResource(busy || page.Item == SiteItemState.Saved ? "BarButton" : "BarPrimary");
        ItemButton.IsEnabled = v.Page is not null;

        Set(SiteModeButton, v is { IsBrowser: true, IsList: true });
    }

    static void Set(UIElement element, bool visible) => element.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    void OnReturn(object sender, RoutedEventArgs e) => ReturnChosen?.Invoke();
    void OnSiteReturn(object sender, RoutedEventArgs e) => SiteReturnChosen?.Invoke();
    void OnArrived(object sender, RoutedEventArgs e) => ArrivedChosen?.Invoke();
    void OnHideToggle(object sender, RoutedEventArgs e) => HideChanged?.Invoke(HideToggle.IsChecked == true);
    void OnHideText(object sender, MouseButtonEventArgs e) => HideChanged?.Invoke(HideToggle.IsChecked != true);
    void OnFolder(object sender, RoutedEventArgs e) => FolderChosen?.Invoke();
    void OnPanel(object sender, RoutedEventArgs e) => PanelChosen?.Invoke();
    void OnMore(object sender, RoutedEventArgs e) => MoreRequested?.Invoke(MoreButton);
    void OnBulk(object sender, RoutedEventArgs e) => BulkChosen?.Invoke();
    void OnConfirm(object sender, RoutedEventArgs e) => ConfirmChosen?.Invoke();
    void OnItem(object sender, RoutedEventArgs e) => ItemChosen?.Invoke();
    void OnSiteMode(object sender, RoutedEventArgs e) => SiteModeChosen?.Invoke();
}
