using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>
/// Kiln から移したサイトの右の欄。このページ（モデル・画像・投稿・Hugging Face のリポジトリの中身。SitePanel.Page.cs）・
/// 保存したもの（Civitai のコレクション。SitePanel.Saved.cs）・ダウンロード（モデルと参考画像の進み具合。SitePanel.Downloads.cs）。中身は生成エンジンに頼んで読む（ComfyUI は起動しない）。
/// </summary>
internal sealed partial class SitePanel : DockPanel
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly SemaphoreSlim Fetching = new(4);
    private static readonly Dictionary<string, WeakReference<BitmapSource>> Pictures = [];

    private readonly FrameworkElement _owner;
    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly CreateSite _site;
    private readonly Action<string> _status;
    private readonly FormParts _parts;
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    private readonly Button _fold;
    private readonly DispatcherTimer _later;

    /// <summary>読んだ中身（読めなかったときは、理由の文）。</summary>
    private readonly Dictionary<SiteItem, object> _answers = [];
    private SiteItem? _item, _pageItem, _loading;
    private (SiteItem? Item, string Tab) _drawn;
    private string _tab = "page";
    private bool _pinned, _folded;

    public SitePanel(FrameworkElement owner, ShellViewModel shell, CreateHub hub, CreateSite site, Action<string> status)
    {
        (_owner, _shell, _hub, _site, _status, _parts) = (owner, shell, hub, site, status, new FormParts(owner, () => { }));
        _fold = new Button { Style = _parts.Style("NavButton"), Width = 32, Height = 32, FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
        (_fold.Content, _fold.ToolTip) = ("", "右の欄を閉じる");
        AutomationProperties.SetName(_fold, "右の欄を閉じる");
        _fold.Click += (_, _) => TogglePanel!();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        SetDock(_fold, Dock.Right);
        head.Children.Add(_fold);
        head.Children.Add(_tabs);
        SetDock(head, Dock.Top);
        Children.Add(head);
        Children.Add(_scroll);
        (string Tab, string Label)[] tabs = site.IsCivitai ? [("page", "このページ"), ("saved", "保存したもの"), (DownloadsTab, "ダウンロード")] : [("page", "このページ"), (DownloadsTab, "ダウンロード")];
        foreach (var (tab, label) in tabs)
        {
            var button = new RadioButton { Style = _parts.Style("PageTab"), Content = label, GroupName = "site-" + site.Id, IsChecked = tab == _tab, Uid = tab, Margin = new Thickness(0, 0, 16, 0) };
            button.Checked += (_, _) => { _tab = tab; Draw(); TabChanged?.Invoke(); };
            _tabs.Children.Add(button);
        }
        // 進み具合・手持ちは続けて何度も変わるので、まとめて描き直す
        _later = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(300) };
        _later.Tick += (_, _) =>
        {
            if (IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed)
                return; // 押している間に作り直すと、押したことが消える（離してから描く）
            _later.Stop();
            Draw();
        };
        hub.DownloadsChanged += Later;
        hub.ModelsChanged += () => { _answers.Clear(); Later(); }; // 手持ちかどうかが変わった
        hub.EngineEvent += OnEngineEvent;
    }

    /// <summary>ページを開く。</summary>
    public required Action<string> Open { get; init; }

    /// <summary>Civitai の画像・投稿を、参考画像に保存する。</summary>
    public required Func<object, Task> SaveImages { get; init; }

    public required Action TogglePanel { get; init; }

    /// <summary>手持ちのモデル（画面が読み直したら入れる）。</summary>
    public CreateSites.Mine Mine { get; set; } = new([], [], [], []);

    public bool IsFolded
    {
        get => _folded;
        set
        {
            var opened = _folded && !value;
            _folded = value;
            Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            if (value)
                (_pinned, _item) = (false, _pageItem); // 押したものを見せていたら、ページのものに戻す
            else if (opened)
                Draw(); // 閉じている間に移ったページの中身
        }
    }

    /// <summary>少しあとで描き直す。選ぶ欄を開いている間は描き直さない（欄が閉じてしまう）。</summary>
    private void Later()
    {
        if (!_folded && IsVisible && !(IsKeyboardFocusWithin && Keyboard.FocusedElement is ComboBox or ComboBoxItem or TextBox))
            _later.Start();
    }

    private void OnEngineEvent(string name, JsonElement data)
    {
        if (name == "civitai-saved-scan" && _scan is { } scan)
            scan.Text = $"{data.GetProperty("done").GetInt32() + 1} / {data.GetProperty("total").GetInt32()}「{data.GetProperty("name").GetString()}」を読んでいます";
        else if (name == "civitai-sync" && IsVisible && data.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            _status("Civitai のアカウントに反映できませんでした: " + errors[0].GetString());
    }

    // ---- 出すもの ----

    /// <summary>出すものを替える。pinned なら、ページの上で押したもの（ページを移るまで出しておく）。</summary>
    public void Show(SiteItem? item, bool pinned = false)
    {
        if (pinned)
            ShowPageTab();
        else
        {
            if (_pinned && item == _pageItem)
                return; // 押したものを見せている間は、同じページからの知らせでは戻さない
            _pageItem = item;
        }
        _pinned = pinned;
        if (item == _item && _scroll.Content is not null)
            return;
        _item = item;
        Draw();
    }

    /// <summary>「このページ」に替える。</summary>
    public void ShowPageTab() => _tabs.Children.OfType<RadioButton>().First(b => b.Uid == "page").IsChecked = true;

    internal void Pose(SiteItem? item, object? answer)
    {
        if (item is not null && answer is not null)
            _answers[item] = answer;
        (_item, _pageItem) = (item, item);
        Draw();
    }

    private void Draw()
    {
        if (_folded)
            return;
        if (_tab == DownloadsTab)
        {
            DrawDownloads();
            return;
        }
        var top = _drawn == (_item, _tab) ? _scroll.VerticalOffset : 0;
        _drawn = (_item, _tab);
        var body = new StackPanel { Margin = new Thickness(0, 0, 10, 20) };
        if (_tab == "saved")
            DrawSaved(body);
        else
            DrawPage(body);
        _scroll.Content = body;
        _scroll.ScrollToVerticalOffset(top);
    }

    // ---- 部品 ----

    private const string Main = "PrimaryButton";

    /// <summary>ボタン。大事なもの（<see cref="Main"/>）も、隣の小さなボタンと同じ高さにそろえる。</summary>
    private Button Press(string label, Action run, string style = "SmallButton")
    {
        var last = long.MinValue / 2;
        var button = _parts.Button(label, () =>
        {
            if (Environment.TickCount64 - last < 700)
                return; // 続けて押しても、同じものを二度頼まない
            last = Environment.TickCount64;
            run();
        }, style);
        if (style == Main)
            (button.Margin, button.Padding, button.FontSize) = (new Thickness(0, 0, 8, 8), new Thickness(14, 5, 14, 6), 13);
        return button;
    }

    private static FrameworkElement Left(FrameworkElement element)
    {
        element.HorizontalAlignment = HorizontalAlignment.Left;
        return element;
    }

    /// <summary>空でないものを「・」でつなぐ。</summary>
    private static string Join(params string?[] texts) => string.Join("・", texts.Where(t => !string.IsNullOrEmpty(t)));

    private StackPanel Card(StackPanel body)
    {
        var card = new StackPanel();
        body.Children.Add(new Border { Style = _parts.Style("Card"), Padding = new Thickness(12, 9, 12, 4), Margin = new Thickness(0, 0, 0, 8), Child = card });
        return card;
    }

    private void ReadOnly(StackPanel body, string name, string text)
    {
        var box = new TextBox { Style = _parts.Style("Area"), Text = text.Length > 0 ? text : "（なし）", IsReadOnly = true, MaxHeight = 220 };
        AutomationProperties.SetName(box, name);
        body.Children.Add(box);
    }

    /// <summary>サイトの絵（小さい版を取って出す。R-18 をぼかす設定なら、ぼかす）。</summary>
    private Border Picture(string url, int width, double height, bool video = false)
    {
        var image = new Image { Stretch = Stretch.Uniform, Effect = CreatePages.Blur(_shell) };
        var grid = new Grid { Children = { image }, ClipToBounds = true };
        if (video)
            grid.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xC0, 0x1C, 0x1C, 0x1E)), CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 2, 7, 2), Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Child = new TextBlock { Text = "動画", FontSize = 12, Foreground = Brushes.White },
            });
        _ = LoadPictureAsync(image, CreateSites.Thumb(url, width, video));
        return new Border { CornerRadius = new CornerRadius(10), Background = _parts.Brush("Surface2Brush"), Height = height, Margin = new Thickness(0, 0, 0, 8), Child = grid };
    }

    /// <summary>見本の画面・テストで、サイトの代わりに出す絵。</summary>
    internal static Func<string, BitmapSource>? DemoPicture { get; set; }

    private static async Task LoadPictureAsync(Image target, string url)
    {
        if (DemoPicture is { } demo)
        {
            target.Source = demo(url);
            return;
        }
        if (Pictures.TryGetValue(url, out var known) && known.TryGetTarget(out var ready))
        {
            target.Source = ready;
            return;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
            return;
        await Fetching.WaitAsync();
        try
        {
            var bytes = await Http.GetByteArrayAsync(uri);
            var picture = await Task.Run(() =>
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 640;
                image.StreamSource = new MemoryStream(bytes);
                image.EndInit();
                image.Freeze();
                return image;
            });
            Pictures[url] = new WeakReference<BitmapSource>(picture);
            target.Source = picture;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or NotSupportedException or IOException or ArgumentException or InvalidOperationException
            or System.Runtime.InteropServices.COMException) { } // 絵が取れなければ、空の枠のまま
        finally { Fetching.Release(); }
    }
}
