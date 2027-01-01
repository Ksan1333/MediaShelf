using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.Collect.Creators;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトのジャンルを選ぶ窓（docs/design/features/site-search.md）。札を押すと入り切りし、「探す」で 1 回だけサイトを開く。
/// 一覧のあるサイト（DLsite・Civitai・BOOTH の種類）は札から、タグのサイト（pixiv・BOOTH・Hugging Face）は名前を入れて足す。
/// </summary>
internal sealed class SiteGenreDialog
{
    /// <summary>これより多い一覧には、絞り込む欄を出す。</summary>
    const int Many = 24;

    readonly string source;
    readonly SiteSearchShape shape;
    readonly List<RecentGenre> recent;
    readonly Ui.TextBox box, filter;
    readonly WrapPanel chosenRow = new(), recentRow = new();
    readonly StackPanel list = new();
    readonly FrameworkElement recentPart;
    readonly TextBlock message = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
    readonly List<(Chip Chip, string Key, FrameworkElement Group)> shown = [];
    readonly Dictionary<bool, Button> ways = [];
    SiteQuery query;
    Window? window;

    public SiteGenreDialog(string source, string name, SiteSearchShape shape, SiteQuery query, Dictionary<string, string> names, IReadOnlyList<RecentGenre> recent)
    {
        (this.source, this.shape, this.query, Names) = (source, shape, query, names);
        this.recent = [.. recent];
        Title = $"{name} の{shape.Label}" + (shape.KindLabel.Length > 0 ? $"と{shape.KindLabel}" : "");
        message.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");

        box = new Ui.TextBox { PlaceholderText = $"{shape.Label}を入れて Enter", FontSize = 14, Width = 320, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(box, $"足す{shape.Label}");
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || box.Text.Trim().Length == 0)
                return; // 空のときの Enter は、「探す」
            e.Handled = true;
            Type(without: false);
        };
        var typing = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14), Visibility = shape.Types ? Visibility.Visible : Visibility.Collapsed };
        typing.Children.Add(box);
        typing.Children.Add(Press("足す", "この名前のものを含む", () => Type(without: false)));
        if (shape.Excludes)
            typing.Children.Add(Press("除く", "この名前のものを除く", () => Type(without: true)));

        filter = new Ui.TextBox { PlaceholderText = "一覧を絞り込む", FontSize = 14, Width = 320, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(filter, "一覧を絞り込む");
        filter.TextChanged += (_, _) => Narrow();
        filter.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || filter.Text.Trim().Length == 0)
                return;
            e.Handled = true;
            if (shown.Where(s => s.Chip.Visibility == Visibility.Visible).ToList() is not [var only])
                return; // まだ 1 つに絞れていない
            only.Chip.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            filter.Text = "";
        };

        var forget = new Chip("消す") { ToolTip = "最近選んだものの記録を消す", Margin = new Thickness(0, 0, 8, 8) };
        forget.Click += (_, _) => ForgetRecent();
        var recentHead = new DockPanel();
        DockPanel.SetDock(forget, Dock.Right);
        recentHead.Children.Add(forget);
        recentHead.Children.Add(Head("最近選んだもの"));
        recentPart = new StackPanel { Children = { recentHead, recentRow } };

        var find = new Button { Content = "探す", Padding = new Thickness(24, 7, 24, 7), IsDefault = true, FontSize = 14 };
        find.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        find.Click += (_, _) => Close(true);
        var cancel = new Button { Content = "やめる", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(6, 0, 0, 0), IsCancel = true, FontSize = 14 };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        cancel.Click += (_, _) => Close(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { find, cancel } };
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Right);
        bottom.Children.Add(buttons);
        var way = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Visibility = shape.PicksAny ? Visibility.Visible : Visibility.Hidden };
        foreach (var (text, any, tip) in new[] { ("すべて含む", false, "選んだものを、すべて含むもの"), ("どれか含む", true, "選んだものの、どれか 1 つでも含むもの") })
        {
            var button = ways[any] = new Button { Content = text, ToolTip = tip, FontSize = 13, Width = double.NaN, MinWidth = 108 };
            button.SetResourceReference(FrameworkElement.StyleProperty, "SegmentButton");
            button.SetResourceReference(Control.FontFamilyProperty, "UiFont");
            AutomationProperties.SetName(button, text);
            button.Click += (_, _) =>
            {
                this.query = this.query with { Any = any };
                ShowChosen();
            };
            way.Children.Add(button);
        }
        bottom.Children.Add(way);

        var top = new StackPanel { Children = { typing, Head("選んだもの"), chosenRow, recentPart, filter, message } };
        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(top);
        root.Children.Add(bottom);
        root.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        ShowChosen();
        Put(SiteGenres.Fixed(source), SiteGenres.FixedKinds(source));
        message.Visibility = Visibility.Collapsed;
    }

    public string Title { get; }

    /// <summary>窓の中身。</summary>
    internal FrameworkElement Content { get; }

    /// <summary>番号から名前を引く表（読んだ一覧の分も足す）。</summary>
    public Dictionary<string, string> Names { get; }

    /// <summary>控えにある一覧。</summary>
    public required Func<Task<IReadOnlyList<SiteGenre>>> Known { get; init; }

    /// <summary>古ければ、サイトから読み直した一覧。</summary>
    public required Func<CancellationToken, Task<IReadOnlyList<SiteGenre>?>> Read { get; init; }

    /// <summary>「最近選んだもの」を消す。</summary>
    public required Action Forget { get; init; }

    /// <summary>今選んでいる条件。</summary>
    internal SiteQuery Query => query;

    internal Ui.TextBox Box => box;

    internal Ui.TextBox Filter => filter;

    /// <summary>選んだもの・最近選んだもの・一覧の札（テスト用。一覧は、絞り込みで隠したものを除く）。</summary>
    internal (IReadOnlyList<Chip> Chosen, IReadOnlyList<Chip> Recent, IReadOnlyList<Chip> List) Chips =>
        ([.. chosenRow.Children.OfType<Chip>()], [.. recentRow.Children.OfType<Chip>()], [.. shown.Where(s => s.Chip.Visibility == Visibility.Visible).Select(s => s.Chip)]);

    /// <summary>窓を出し、「探す」なら決めた条件を返す。</summary>
    public SiteQuery? Show(Window? owner)
    {
        using var stop = new CancellationTokenSource();
        window = Create(owner);
        window.Loaded += (_, _) =>
        {
            (shape.Types ? box : filter).Focus();
            _ = LoadAsync(stop.Token);
        };
        var ok = window.ShowDialog() == true;
        stop.Cancel();
        return ok ? query : null;
    }

    Window Create(Window? owner)
    {
        var made = new Window
        {
            Title = Title, Content = Content, Width = 760, Height = HasList ? 640 : 420, MinWidth = 520, MinHeight = 320, Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        DialogTheme.Apply(made);
        return made;
    }

    void Close(bool ok)
    {
        if (window is not null)
            window.DialogResult = ok;
    }

    /// <summary>サイトの一覧を出すサイトか（札を並べる場所がいるか）。</summary>
    bool HasList => SiteGenres.Fixed(source).Count + SiteGenres.FixedKinds(source).Count > 0 || SiteGenres.PageOf(source, "") is not null;

    /// <summary>控えの一覧を出し、古ければ読み直したもので出し直す。</summary>
    internal async Task LoadAsync(CancellationToken ct = default)
    {
        if (SiteGenres.PageOf(source, "") is null)
            return; // 一覧のないサイトか、決まった札だけのサイト
        try
        {
            var known = await Known();
            ct.ThrowIfCancellationRequested();
            Put(known);
            Say(known.Count > 0 ? "" : "一覧を読んでいます…");
            if (await Read(ct) is { } fresh)
                Put(fresh);
            else if (known.Count == 0)
            {
                Say("一覧を読めませんでした。時間をおいて、もう一度開いてください。");
                return;
            }
            Say("");
        }
        catch (OperationCanceledException) { } // 読んでいる間に窓を閉じた
    }

    void ForgetRecent()
    {
        recent.Clear();
        Forget();
        ShowChosen();
    }

    void Say(string text)
    {
        message.Text = text;
        message.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>サイトから読んだ一覧を並べる（名前を自分で入れるサイトでは、1 つだけ選ぶ分け方の一覧）。</summary>
    void Put(IReadOnlyList<SiteGenre> read) => Put(shape.Types ? [] : read, shape.Types ? read : []);

    /// <param name="genres">いくつでも選べるもの。</param>
    /// <param name="kinds">1 つだけ選ぶもの。</param>
    void Put(IReadOnlyList<SiteGenre> genres, IReadOnlyList<SiteGenre> kinds)
    {
        list.Children.Clear();
        shown.Clear();
        foreach (var group in genres.GroupBy(g => g.Group))
            Add(group.Key, group, g => Toggle(g.Id));
        if (kinds.Count > 0)
            Add($"{shape.KindLabel}（1 つ）", kinds, k => query = query with { Kind = query.Kind == k.Id ? "" : k.Id });
        filter.Visibility = shown.Count > Many ? Visibility.Visible : Visibility.Collapsed;
        foreach (var genre in genres)
            Names[genre.Id] = genre.Name;
        Narrow();
        ShowChosen();

        void Add(string head, IEnumerable<SiteGenre> of, Action<SiteGenre> press)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            var part = new StackPanel();
            if (head.Length > 0)
                part.Children.Add(Head(head));
            part.Children.Add(row);
            foreach (var genre in of)
            {
                var chip = new Chip(genre.Name) { Margin = new Thickness(0, 0, 8, 8), DataContext = genre };
                AutomationProperties.SetName(chip, genre.Name);
                chip.Click += (_, _) =>
                {
                    press(genre);
                    ShowChosen();
                };
                row.Children.Add(chip);
                shown.Add((chip, SearchKeys.Normalize(genre.Name), part));
            }
            list.Children.Add(part);
        }
    }

    /// <summary>一覧を、欄の言葉の入ったものだけにする。</summary>
    void Narrow()
    {
        var key = SearchKeys.Normalize(filter.Text.Trim());
        foreach (var (chip, name, _) in shown)
            chip.Visibility = name.Contains(key, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var group in shown.GroupBy(s => s.Group))
            group.Key.Visibility = group.Any(s => s.Chip.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>欄に入れた名前を、選んだものに足す（pixiv では、除くものにもできる）。</summary>
    void Type(bool without)
    {
        var name = box.Text.Trim();
        // pixiv のタグと検索の言葉は空白で区切るので、空白のあるものは分けて足す
        foreach (var one in source == Sources.Pixiv ? name.Split(' ', '　').Where(p => p.Length > 0) : name.Length > 0 ? [name] : [])
        {
            query = query with { Genres = [.. query.Genres.Where(g => g != one)], Without = [.. query.Without.Where(g => g != one)] };
            query = without ? query with { Without = [.. query.Without, one] } : query with { Genres = [.. query.Genres, one] };
        }
        box.Text = "";
        box.Focus();
        ShowChosen();
    }

    void Toggle(string id) => query = query with { Genres = query.Genres.Contains(id) ? [.. query.Genres.Where(g => g != id)] : [.. query.Genres, id] };

    /// <summary>選んだものの段と、札の印を合わせる。</summary>
    void ShowChosen()
    {
        chosenRow.Children.Clear();
        foreach (var id in query.Genres)
            Put(Names.GetValueOrDefault(id, id), () => Toggle(id));
        foreach (var name in query.Without)
            Put($"除く：{name}", () => query = query with { Without = [.. query.Without.Where(w => w != name)] });
        if (query.Kind is { Length: > 0 } kind)
            Put($"{shape.KindLabel}：{SiteGenres.FixedKinds(source).FirstOrDefault(k => k.Id == kind)?.Name ?? kind}", () => query = query with { Kind = "" });
        if (chosenRow.Children.Count == 0)
        {
            var none = new TextBlock { Text = "まだ選んでいません", FontSize = 13, Margin = new Thickness(0, 7, 0, 16) };
            none.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
            chosenRow.Children.Add(none);
        }
        recentRow.Children.Clear();
        foreach (var genre in recent)
        {
            var chip = new Chip(genre.Name) { IsOn = query.Genres.Contains(genre.Id), Margin = new Thickness(0, 0, 8, 8) };
            AutomationProperties.SetName(chip, genre.Name);
            chip.Click += (_, _) =>
            {
                Names[genre.Id] = genre.Name;
                Toggle(genre.Id);
                ShowChosen();
            };
            recentRow.Children.Add(chip);
        }
        recentPart.Visibility = recent.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (chip, _, _) in shown)
            chip.Tag = chip.DataContext is SiteGenre genre && (query.Genres.Contains(genre.Id) || query.Kind == genre.Id);
        foreach (var (any, button) in ways)
            button.Tag = any == query.Any;

        void Put(string text, Action remove)
        {
            var chip = new Chip(text, glyphAfter: "\uE711") { Tag = true, ToolTip = "外す", Margin = new Thickness(0, 0, 8, 8) };
            AutomationProperties.SetName(chip, $"{text} を外す");
            chip.Click += (_, _) =>
            {
                remove();
                ShowChosen();
            };
            chosenRow.Children.Add(chip);
        }
    }

    static TextBlock Head(string text) => new() { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8), VerticalAlignment = VerticalAlignment.Center };

    static Button Press(string text, string tip, Action act)
    {
        var button = new Button { Content = text, ToolTip = tip, Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0), FontSize = 14 };
        button.SetResourceReference(FrameworkElement.StyleProperty, "BarButton");
        button.Click += (_, _) => act();
        return button;
    }

    /// <summary>見本の画面を描くための窓（ジャンルはすべて架空）。</summary>
    internal static Window CreateSample(string source)
    {
        var (name, shape) = (source == Sources.Dlsite ? "DLsite" : Sources.DisplayName(source), SiteQueries.ShapeOf(source)!);
        SiteGenre[] all = [.. new[] { ("架空の見せ場", "海 雨の音 星空 旅 図書館 喫茶店 とても長い名前の付いている架空のジャンル 手紙 灯台 汽車"), ("架空の場面", "朝 夕方 夜 春 夏 秋 冬 森 山 川 町 市場 港 学校 古い家 庭") }
            .SelectMany((g, i) => g.Item2.Split(' ').Select((n, j) => new SiteGenre(source == Sources.Dlsite ? $"{i}{j:00}" : n, n, source == Sources.Dlsite ? g.Item1 : "")))];
        var typed = new[] { "海", "星空" };
        var query = new SiteQuery("", shape.Types ? typed : ["001", "102"]) { Without = shape.Excludes ? ["雨の音"] : [], Kind = shape.KindLabel.Length > 0 ? "旅" : "" };
        var dialog = new SiteGenreDialog(source, name, shape, query, [], [new(all[3].Id, all[3].Name), new(all[10].Id, all[10].Name)])
        {
            Known = () => Task.FromResult<IReadOnlyList<SiteGenre>>(all), Read = _ => Task.FromResult<IReadOnlyList<SiteGenre>?>(null), Forget = () => { },
        };
        if (SiteGenres.PageOf(source, "") is not null)
            dialog.Put(all);
        var window = dialog.Create(null);
        (((FrameworkElement)window.Content).Width, ((FrameworkElement)window.Content).Height) = (window.Width - 32, window.Height - 72);
        return window;
    }
}
