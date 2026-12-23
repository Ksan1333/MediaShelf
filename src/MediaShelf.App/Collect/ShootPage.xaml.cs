using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect;

/// <summary>日付の見出し。</summary>
public sealed record ShootDay(DateOnly Date, int Count)
{
    private static readonly CultureInfo Japanese = CultureInfo.GetCultureInfo("ja-JP");

    public string Text => Date.ToString(Date.Year == DateTime.Today.Year ? "M/d（ddd）" : "yyyy/M/d（ddd）", Japanese);

    public string CountText => $"{Count:N0} 件";
}

/// <summary>カードの 1 段。</summary>
public sealed record ShootCards(IReadOnlyList<ShootRow> Rows);

/// <summary>日程の 1 件（カード）。絵は、画面に出てから読む。</summary>
public sealed class ShootRow : ObservableObject
{
    private readonly Action<ShootRow> load;
    private ImageSource? picture;
    private bool asked;

    internal ShootRow(ShootItem item, IReadOnlyList<CreatorSummary> people, Action<ShootRow> load) => (Item, People, this.load) = (item, people, load);

    public ImageSource? Picture
    {
        get
        {
            if (!asked)
            {
                asked = true;
                load(this);
            }
            return picture;
        }
    }

    public double BlurRadius { get; private set; }

    public bool IsBlurred => BlurRadius > 0;

    public Visibility NoPictureVisibility => picture is null ? Visibility.Visible : Visibility.Collapsed;

    internal void SetPicture(ImageSource? value, double blur)
    {
        (picture, BlurRadius) = (value, blur);
        OnPropertyChanged(nameof(Picture));
        OnPropertyChanged(nameof(BlurRadius));
        OnPropertyChanged(nameof(IsBlurred));
        OnPropertyChanged(nameof(NoPictureVisibility));
    }

    internal ShootItem Item { get; }

    /// <summary>名前が入っている、登録した人。</summary>
    internal IReadOnlyList<CreatorSummary> People { get; }

    public string Title => Item.Entry.Title;

    /// <summary>コスプレイベントは場所、撮影会は主催者（場所が分かればそれも）。</summary>
    public string Detail => Item.Source.Kind == ShootKind.Cosplay ? Item.Entry.Place : string.Join("　", new[] { Item.Source.Name, Item.Entry.Place }.Where(t => t.Length > 0));

    public string Hint => $"{Title}\n{Detail}\n押すと、主催者のページを開きます";

    public bool IsCancelled => Title.Contains("中止", StringComparison.Ordinal);

    public Visibility NewVisibility => Item.IsNew ? Visibility.Visible : Visibility.Collapsed;

    public Visibility PersonVisibility => People.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>「イベント › 撮影会」の画面。日程は <see cref="ShellViewModel.ShootState"/> から出す。</summary>
public sealed partial class ShootPage : UserControl
{
    private readonly ShellViewModel shell;
    private readonly Action<string> openUrl, register;
    private readonly Func<string, string?> accountOf;
    private readonly Func<long, CreatorSummary?> personOf;
    private readonly HashSet<(long, ShootEntry)> fresh = []; // この画面を出している間は「新着」の札を残す
    private readonly Dictionary<string, Task<ImageSource?>> pictures = []; // 読んだ絵（URL ごと）
    private string? picked;
    private List<(DateOnly Date, List<ShootRow> Rows)> days = [];

    /// <summary>絵の読み方（見本・テストで差し替える）。</summary>
    internal static Func<string, Task<ImageSource?>>? PicturesForSnapshot { get; set; }

    /// <param name="personOf">登録した人（消した人なら null）。</param>
    /// <param name="accountOf">その名前（別名義も）で登録した人の、X のアカウント。</param>
    /// <param name="register">この名前で作者に登録する窓を出す。</param>
    internal ShootPage(ShellViewModel shell, Action<string> openUrl, Func<long, CreatorSummary?> personOf, Action<string> register, Func<string, string?> accountOf)
    {
        this.accountOf = accountOf;
        (this.shell, this.openUrl, this.personOf, this.register) = (shell, openUrl, personOf, register);
        InitializeComponent();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.ShootState)) Dispatcher.InvokeAsync(Refresh);
            else if (e.PropertyName == nameof(ShellViewModel.IsShootPage) && !shell.IsShootPage)
            {
                fresh.Clear();
                pictures.Clear(); // 離れたら、絵を手放す（次に開いたとき、保存したファイルから読む）
                (days, List.ItemsSource) = ([], null);
            }
            else if (e.PropertyName == nameof(ShellViewModel.IsShootPage)) Refresh();
            else if (e.PropertyName is nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.BlurStrength) or nameof(ShellViewModel.RevealOnHover)) Refresh();
        };
        Refresh();
    }

    /// <summary>検索欄を、画面の上の検索バーの場所へ移す。</summary>
    internal void PlaceParts(ContentControl boxHost)
    {
        if (ReferenceEquals(boxHost.Content, SearchBox))
            return;
        SearchBox.SetResourceReference(StyleProperty, "BarSearch");
        (SearchBox.Width, SearchBox.Margin) = (double.NaN, new Thickness(0));
        (SearchBox.Parent as Panel)?.Children.Remove(SearchBox);
        boxHost.Content = SearchBox;
    }

    private bool IsCosplay => ShowCosplay.IsChecked == true;

    /// <summary>今の範囲（撮影会かコスプレイベント）で絞る前のもの。</summary>
    private IReadOnlyList<ShootItem> Source => [.. shell.ShootState.Items.Where(i => i.Source.Kind == ShootKind.Cosplay == IsCosplay)];

    /// <summary>撮影会は主催者、コスプレイベントは都道府県で絞る。</summary>
    private string GroupOf(ShootItem item) => IsCosplay ? item.Entry.Area.Length > 0 ? item.Entry.Area : "場所が分からないもの" : item.Source.Name;

    internal void Refresh()
    {
        if (!IsInitialized)
            return;
        var state = shell.ShootState;
        foreach (var item in state.Items.Where(i => i.IsNew))
            fresh.Add((item.Source.Id, item.Entry));
        if (shell.IsShootPage && state.Items.Any(i => i.IsNew))
        {
            shell.MarkShootsSeen();
            shell.PutShoots(state with { Items = [.. state.Items.Select(i => i with { IsNew = false })] }); // ホームのカードも消す
            return; // 書き換えた一覧で、もう一度ここに来る
        }

        ShowStudio.Content = $"撮影会 {state.Items.Count(i => i.Source.Kind == ShootKind.Studio):N0}";
        ShowCosplay.Content = state.Sources.Any(s => s.Kind == ShootKind.Cosplay) ? $"コスプレイベント {state.Items.Count(i => i.Source.Kind == ShootKind.Cosplay):N0}" : "コスプレイベント";
        var source = Source;
        OnlyPeople.Content = $"登録した人 {source.Count(i => i.People.Count > 0):N0}";
        OnlyPeople.Visibility = IsCosplay || source.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (picked is not null && !source.Any(i => GroupOf(i) == picked))
            picked = null;
        PickText.Text = picked ?? (IsCosplay ? "都道府県" : "主催者");
        PickButton.Tag = picked is not null; // 絞り込んでいるときは、青い枠
        PickButton.Visibility = source.Select(GroupOf).Distinct().Count() > 1 ? Visibility.Visible : Visibility.Collapsed;
        AddButton.Visibility = IsCosplay ? Visibility.Collapsed : Visibility.Visible;

        FindOnX.Visibility = IsCosplay || string.IsNullOrWhiteSpace(SearchBox.Text) ? Visibility.Collapsed : Visibility.Visible;
        FindOnXText.Text = $"「{SearchBox.Text.Trim()}」の撮影会を X で探す";
        var words = SearchBox.Text.Nfkc().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var shown = source.Where(i => (picked is null || GroupOf(i) == picked) && (IsCosplay || OnlyPeople.IsChecked != true || i.People.Count > 0)
            && words.All(w => $"{i.Entry.Title} {i.Entry.Place} {i.Source.Name}".Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
        RevealOnHover = shell.RevealOnHover;
        days = [.. shown.GroupBy(i => i.Entry.Date).Select(day => (day.Key, day.Select(i => new ShootRow(i with { IsNew = i.IsNew || fresh.Contains((i.Source.Id, i.Entry)) }, [.. i.People.Select(personOf).OfType<CreatorSummary>()], LoadPicture)).ToList()))];
        Arrange();

        var failed = state.Sources.Where(s => s.Error is not null && s.Kind == ShootKind.Cosplay == IsCosplay).ToList();
        ErrorText.Text = string.Join('\n', failed.Select(s => $"「{s.Name}」を読めませんでした：{s.Error}（{(state.Items.Any(i => i.Source.Id == s.Id) ? "前に読めた日程を出しています。" : "")}1 日に 1 回、読み直します）"));
        ErrorText.Visibility = failed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowEmpty(source.Count, shown.Count);
        shell.ShootCountText = $"{(IsCosplay ? "コスプレイベント" : "撮影会")} {shown.Count:N0} 件";
    }

    // ───────────── カードの並びと絵 ─────────────

    private const double CardWidth = 230, PictureRatio = 0.68; // 主催者の絵は 3:2 か 4:3 が多い

    public static readonly DependencyProperty CardColumnsProperty = DependencyProperty.Register(nameof(CardColumns), typeof(int), typeof(ShootPage), new PropertyMetadata(4));
    public static readonly DependencyProperty CardImageHeightProperty = DependencyProperty.Register(nameof(CardImageHeight), typeof(double), typeof(ShootPage), new PropertyMetadata(156.0));
    public static readonly DependencyProperty RevealOnHoverProperty = DependencyProperty.Register(nameof(RevealOnHover), typeof(bool), typeof(ShootPage), new PropertyMetadata(false));

    public int CardColumns { get => (int)GetValue(CardColumnsProperty); private set => SetValue(CardColumnsProperty, value); }

    public double CardImageHeight { get => (double)GetValue(CardImageHeightProperty); private set => SetValue(CardImageHeightProperty, value); }

    public bool RevealOnHover { get => (bool)GetValue(RevealOnHoverProperty); private set => SetValue(RevealOnHoverProperty, value); }

    private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Math.Max(0, List.ActualWidth - SystemParameters.VerticalScrollBarWidth);
        var columns = Math.Max(1, (int)((width + 10) / (CardWidth + 10)));
        CardImageHeight = Math.Round((width / columns - 10) * PictureRatio);
        if (columns == CardColumns)
            return;
        CardColumns = columns;
        Arrange();
    }

    /// <summary>絵の上の角を、カードと同じ丸さに切る。</summary>
    private void OnPictureSizeChanged(object sender, SizeChangedEventArgs e) =>
        ((UIElement)sender).Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height + 10), 10, 10);

    private void Arrange() => List.ItemsSource = days.SelectMany(d => new object[] { new ShootDay(d.Date, d.Rows.Count) }.Concat(d.Rows.Chunk(CardColumns).Select(r => new ShootCards(r)))).ToList();

    /// <summary>撮影会の絵のぼかし（R-18 として、設定に従う。コスプレイベントの絵はぼかさない）。</summary>
    private double BlurOf(ShootRow row) => row.Item.Source.Kind == ShootKind.Studio && shell.BlurEnabled && shell.BlurFrom <= AgeRating.R18 ? shell.BlurRadius : 0;

    private async void LoadPicture(ShootRow row)
    {
        var url = row.Item.Entry.Image;
        if (url.Length == 0)
            return;
        if (!pictures.TryGetValue(url, out var loading))
            pictures[url] = loading = PicturesForSnapshot?.Invoke(url) ?? ReadPictureAsync(url);
        if (await loading is { } image)
            row.SetPicture(image, BlurOf(row));
    }

    private Task<ImageSource?> ReadPictureAsync(string url) => shell.Shoots is not { } watcher ? Task.FromResult<ImageSource?>(null) : ReadPictureAsync(watcher, url, shell.CheckShoots);

    private static Task<ImageSource?> ReadPictureAsync(ShootWatcher watcher, string url, bool fetch) =>
        Task.Run(async () => await watcher.PictureAsync(url, CancellationToken.None, fetch) is { } path ? SitePicture.Load(path, 480) : null);

    private void ShowEmpty(int all, int shown)
    {
        EmptyPane.Visibility = shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        var hasStudio = shell.ShootState.Sources.Any(s => s.Kind == ShootKind.Studio);
        (EmptyTitle.Text, EmptyText.Text) = all > 0 ? ("合う日程はありません", IsCosplay || string.IsNullOrWhiteSpace(SearchBox.Text) ? "絞り込みか、検索の言葉を変えてください。" : "登録した主催者のページにはありません。上の「X で探す」で、本人やほかの主催者の告知を探せます。")
            : IsCosplay ? Loading is { IsCompleted: false } ? ("読んでいます…", "コスナビから、全国のコスプレイベントの日程を読んでいます。") : ("コスプレイベントの日程は、まだありません", "右上の「…」の「今すぐ読む」で、もう一度読めます。")
            : hasStudio ? ("これからの日程はありません", "登録した主催者のページを、1 日に 1 回読みます。")
            : ("主催者を登録すると、日程がここに並びます", "撮影会の主催者の、スケジュールのページの URL を入れてください。1 日に 1 回読みます。\n登録できるのは、出演者が 18 歳以上だと書いてある主催者だけです。\n予約は、主催者のページで行います。");
        EmptyAdd.Visibility = all == 0 && !IsCosplay && !hasStudio ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>コスプレイベントの一覧を、初めて読んでいるところ。</summary>
    internal Task? Loading { get; private set; }

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized)
            return;
        if (!ReferenceEquals(sender, OnlyPeople))
            picked = null;
        // 初めて「コスプレイベント」を開いたときに、一覧を足して読む（使わない人の PC からは読みに行かない）
        if (IsCosplay && Loading is null && !shell.ShootState.Sources.Any(s => s.Kind == ShootKind.Cosplay) && shell.Shoots is { } watcher)
            Loading = LoadCosplayAsync(watcher);
        Refresh();
    }

    private async Task LoadCosplayAsync(ShootWatcher watcher)
    {
        try { await Task.Run(() => watcher.AddCosplayAsync(CancellationToken.None)); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or System.IO.IOException or InvalidOperationException) { shell.StatusText = "コスプレイベントを読めませんでした：" + ex.Message; }
        await shell.LoadShootsAsync();
        _ = Dispatcher.InvokeAsync(() => { Loading = null; Refresh(); });
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => Refresh();

    // ───────────── 選ぶ・開く ─────────────

    private ContextMenu Menu(UIElement target) => new() { PlacementTarget = target, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu"), MaxHeight = 560 };

    private static MenuItem Item(string text, Action run, bool isChecked = false)
    {
        var item = new MenuItem { Header = text, IsChecked = isChecked };
        item.Click += (_, _) => run();
        return item;
    }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        var menu = Menu(PickButton);
        menu.Items.Add(Item(IsCosplay ? "すべての都道府県" : "すべての主催者", () => Pick(null), picked is null));
        menu.Items.Add(new Separator());
        foreach (var (name, count) in Source.CountBy(GroupOf).OrderByDescending(g => g.Value).ThenBy(g => g.Key, StringComparer.CurrentCulture).Select(g => (g.Key, g.Value)))
            menu.Items.Add(Item($"{name}　{count:N0}", () => Pick(name), name == picked));
        menu.IsOpen = true;
    }

    /// <summary>撮影会かコスプレイベントに切り替える（見本・テスト用）。</summary>
    internal void ShowKind(ShootKind kind) => (kind == ShootKind.Cosplay ? ShowCosplay : ShowStudio).IsChecked = true;

    internal void Pick(string? group)
    {
        picked = group;
        Refresh();
    }

    private static ShootRow? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as ShootRow;

    private void OnRowClick(object sender, MouseButtonEventArgs e)
    {
        if (RowOf(sender) is { } row)
            openUrl(row.Item.Entry.Url);
    }

    private void OnRowRightClick(object sender, MouseButtonEventArgs e)
    {
        if (RowOf(sender) is not { } row)
            return;
        e.Handled = true;
        var menu = MenuOf(row);
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    internal ContextMenu MenuOf(ShootRow row)
    {
        var menu = Menu(this);
        menu.Items.Add(Item("主催者のページを開く", () => openUrl(row.Item.Entry.Url)));
        menu.Items.Add(Item("名前をコピー", () => { try { Clipboard.SetText(row.Title); } catch (System.Runtime.InteropServices.ExternalException) { } }));
        if (row.Item.Source.Kind == ShootKind.Studio)
        {
            menu.Items.Add(new Separator());
            foreach (var person in row.People)
            {
                menu.Items.Add(Item($"「{person.Name}」の作者のページを開く", () => shell.OpenAuthorByName(person.Name)));
                menu.Items.Add(Item($"「{person.Name}」の撮影会を X で探す", () => openUrl(CreatorSearch.ShootUrl(person.Name, person.Accounts.FirstOrDefault(a => a.Source == Sources.X)?.AccountId))));
            }
            if (row.People.Count == 0)
                menu.Items.Add(Item("この名前の撮影会を X で探す", () => openUrl(CreatorSearch.ShootUrl(row.Title, null))));
            if (row.People.Count == 0)
                menu.Items.Add(Item("この名前で作者に登録…", () => register(row.Title)));
        }
        return menu;
    }

    /// <summary>検索欄の名前の撮影会を、X で探す（登録した人なら、本人のアカウントの投稿も）。</summary>
    private void OnFindOnX(object sender, RoutedEventArgs e)
    {
        if (SearchBox.Text.Trim() is { Length: > 0 } name)
            openUrl(CreatorSearch.ShootUrl(name, accountOf(name)));
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        var menu = Menu(MoreButton);
        menu.Items.Add(Item("今すぐ読む", () => _ = ReadNowAsync()));
        var studios = shell.ShootState.Sources.Where(s => s.Kind == ShootKind.Studio).ToList();
        if (studios.Count > 0)
            menu.Items.Add(new Separator());
        foreach (var source in studios)
        {
            var item = new MenuItem { Header = source.Name };
            item.Items.Add(Item("スケジュールのページを開く", () => openUrl(source.Url)));
            item.Items.Add(new MenuItem { Header = $"年齢の記載：{source.Statement}", IsEnabled = false });
            item.Items.Add(Item("この主催者を外す…", () => _ = RemoveAsync(source)));
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private async Task ReadNowAsync()
    {
        shell.StatusText = "日程を読んでいます…";
        await shell.ReadShootsAsync(force: true);
        shell.StatusText = "日程を読み直しました。";
    }

    private async Task RemoveAsync(ShootSource source)
    {
        if (shell.Shoots is not { } watcher || MessageBox.Show(Window.GetWindow(this), $"「{source.Name}」の日程を消し、これからは読まないようにします。外しますか？",
                "MediaShelf - 主催者を外す", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        await Task.Run(() => watcher.Remove(source.Id));
        await shell.LoadShootsAsync();
        shell.StatusText = $"「{source.Name}」を外しました。";
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (shell.Shoots is not { } watcher || ShootDialog.Show(Window.GetWindow(this), watcher) is not { } name)
            return;
        shell.StatusText = $"「{name}」を登録しました。1 日に 1 回、日程を読みます。";
        _ = shell.LoadShootsAsync();
    }
}
