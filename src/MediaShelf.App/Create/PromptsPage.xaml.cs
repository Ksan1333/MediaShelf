using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>プロンプトの画面の左の一覧の行。Data は保存したプロンプト・ワイルドカード・キャラクターのどれか。</summary>
public sealed record PromptRow(object Data, string Title, string Side, string Text)
{
    /// <summary>一覧には出さないが、検索では見るもの。</summary>
    public string Also { get; init; } = "";

    /// <summary>左の字下げ（記事の見出しの下に並べるとき）。</summary>
    public Thickness Inset { get; init; }
}

/// <summary>参考プロンプトの記事の見出し。開いている間だけ、中のプロンプトを下に並べる。</summary>
/// <param name="genre">ジャンル（ジャンルを選んでいるときは空）。</param>
public sealed partial class PromptHead(string article, string genre, IReadOnlyList<PromptRow> rows) : ObservableObject
{
    public string Article { get; } = article;

    public string Genre { get; } = genre;

    public IReadOnlyList<PromptRow> Rows { get; } = rows;

    public int Count => Rows.Count;

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    public override string ToString() => $"{Article}（{Count:N0}）"; // 読み上げの名前
}

/// <summary>参考プロンプトのジャンルの 1 行（Key が null なら、すべて）。</summary>
public sealed record GenreRow(string? Key, string Name, int Count, string Group = "")
{
    public string Line => $"{Name}（{Count:N0}）";
}

/// <summary>
/// プロンプト（2026-12-16）。左に一覧、右に 1 つの詳細。保存したプロンプト・ワイルドカード・キャラクターは生成の記録（kiln.db）を直接読み書きし、
/// 傾向だけは生成エンジンに計算を頼む。
/// </summary>
public partial class PromptsPage : UserControl, ICreatePage
{
    internal enum Tab { Recipes, Library, Wildcards, Characters, Trends } // LoRA はモデルの画面へ移した（2026-12-22 ユーザー「LoRAをモデルに移して」）

    private static readonly string[] Labels = ["保存したプロンプト", "参考プロンプト", "ワイルドカード", "キャラクター", "傾向"];

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private List<PromptRow> _rows = [];
    private Tab _tab = Tab.Recipes;
    private string? _tag;
    private Func<bool>? _save;
    private bool _dirty, _filling, _modelsStale = true;
    private List<LocalModel> _models = [];

    public PromptsPage(ShellViewModel shell, CreateHub hub)
    {
        InitializeComponent();
        (_shell, _hub) = (shell, hub);
        SearchPart.SetResourceReference(StyleProperty, "BarSearch");
        for (var i = 0; i < Labels.Length; i++)
        {
            var tab = (Tab)i;
            var button = new RadioButton { Style = (Style)FindResource("PageTab"), Content = Labels[i], GroupName = "PromptTabs", IsChecked = i == 0 };
            button.Checked += (_, _) =>
            {
                SaveIfDirty();
                (_tab, _tag, _genre) = (tab, null, null);
                Loading = LoadAsync(null);
            };
            Tabs.Children.Add(button);
        }
        hub.ModelsChanged += OnModels;
        FormScroll.SizeChanged += (_, _) => PlaceSide();
        Both.SizeChanged += (_, _) => PlaceGenres();
    }

    public TextBox Search => SearchPart;

    internal Task Loading { get; private set; } = Task.CompletedTask;

    internal IReadOnlyList<PromptRow> Rows => _rows;

    /// <summary>一覧の行を選ぶ（テスト・見本の画面）。</summary>
    internal void PickRow(int at)
    {
        if (_tab == Tab.Library && _heads.FirstOrDefault(h => !h.IsOpen && h.Rows.Contains(_rows[at])) is { } head)
            Toggle(head);
        List.SelectedItem = _rows[at];
    }

    /// <summary>読み直す・タグで絞る・今出ている数（テスト用）。</summary>
    internal Task ReloadAsync() => Loading = LoadAsync(Now);

    internal void PickTag(string tag) => TagRow.Children.OfType<RadioButton>().First(b => b.Content as string == tag).IsChecked = true;

    internal int ShownRows => List.Items.Count;

    internal IReadOnlyList<PromptHead> Heads => _heads;

    internal void Open(Tab tab) => ((RadioButton)Tabs.Children[(int)tab]).IsChecked = true;

    public void OnShown()
    {
        _shell.CreateCountText = "";
        ShowCharactersTab();
        if (_shell.WantsCharacters)
        {
            _shell.WantsCharacters = false;
            if (_tab != Tab.Characters)
            {
                Open(Tab.Characters);
                return;
            }
        }
        if (!_dirty)
            Loading = LoadAsync(Now);
    }

    /// <summary>「キャラクター」のタブは、作ったものがあるか、開いているときだけ出す（2026-12-19 ユーザー決定。はじめの 1 人は「生成」の「キャラクターを足す」から作る）。</summary>
    private void ShowCharactersTab()
    {
        var any = _tab == Tab.Characters;
        try { any = any || _hub.IsReady && _hub.Store.Characters().Count > 0; }
        catch (SqliteException) { } // 読めない間は、出さない
        Tabs.Children[(int)Tab.Characters].Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        // 参考プロンプトも、取り込んだものがある間だけ
        Tabs.Children[(int)Tab.Library].Visibility = _tab == Tab.Library || PromptLibrary.Any(_hub.Store.DataDir) ? Visibility.Visible : Visibility.Collapsed;
    }

    public void OnHidden() => SaveIfDirty();

    public void Close()
    {
        SaveIfDirty();
        _hub.ModelsChanged -= OnModels;
    }

    private void OnModels() => _modelsStale = true;

    private PromptRow? Selected => List.SelectedItem as PromptRow;

    /// <summary>右に出しているもの（参考プロンプトは、記事をしまうと一覧では選ばれていない）。</summary>
    private object? Now => Selected?.Data ?? (_tab == Tab.Library ? _formData : null);

    private object? _formData;

    // ---- 一覧 ----

    private async Task LoadAsync(object? pick)
    {
        ShowCharactersTab();
        var trends = _tab == Tab.Trends;
        Both.Visibility = trends ? Visibility.Collapsed : Visibility.Visible;
        TrendScroll.Visibility = trends ? Visibility.Visible : Visibility.Collapsed;
        AddButton.Visibility = _tab is Tab.Trends or Tab.Library ? Visibility.Collapsed : Visibility.Visible;
        if (trends)
        {
            await LoadTrendsAsync();
            return;
        }
        await _hub.UpgradeDatabaseAsync();
        AddButton.IsEnabled = _hub.IsReady;
        try
        {
            // モデルの一覧が要るのは「キャラクター」だけ（退避先が遅い外付けのとき、ほかのタブまで待たせない）
            if (_modelsStale && _tab == Tab.Characters)
            {
                _models = await Task.Run(() => _hub.IsReady ? _hub.Models.List() : []);
                _modelsStale = false;
                if (_tab != Tab.Characters)
                    return; // 読んでいる間に、ほかのタブへ移った
            }
            if (_tab == Tab.Library)
            {
                var library = await Task.Run(() => PromptLibrary.Read(_hub.Store.DataDir));
                if (_tab != Tab.Library)
                    return; // 読んでいる間に、ほかのタブへ移った
                _rows = [.. library.Select(p => new PromptRow(p, p.Title, "", OneLine(p.Prompt)) { Also = p.Article + "\n" + p.Prompt, Inset = new Thickness(16, 0, 0, 0) })];
            }
            else
                _rows = _hub.IsReady ? Read() : [];
        }
        catch (Exception e) when (e is SqliteException or KilnSettingsBrokenException or IOException or UnauthorizedAccessException)
        {
            _rows = [];
            _shell.StatusText = "読めませんでした: " + e.Message;
        }
        ShowGenres();
        ShowTags();
        ShowRows(pick);
    }

    // ---- 参考プロンプトのジャンル（2026-12-22 ユーザー希望「ジャンルごとに分けてほしい」） ----

    private string? _genre;

    private void ShowGenres()
    {
        PlaceGenres();
        if (_tab != Tab.Library)
            return;
        List<LibraryPrompt> all = [.. _rows.Select(r => r.Data).OfType<LibraryPrompt>()];
        var genres = PromptLibrary.Genres(all);
        var grouped = genres.Any(g => g.Genre.Contains('：'));
        List<GenreRow> rows = [new(null, "すべて", all.Count), .. genres.Select(g => (g, At: PromptLibrary.Split(g.Genre, grouped))).Select(x => new GenreRow(x.g.Genre, x.At.Name, x.g.Count, x.At.Group))];
        if (!rows.Exists(r => r.Key == _genre))
            _genre = null;
        _filling = true;
        (Genres.ItemsSource, GenrePick.ItemsSource) = (Grouped(rows), Grouped(rows));
        Genres.SelectedItem = GenrePick.SelectedItem = rows.Find(r => r.Key == _genre);
        _filling = false;
    }

    /// <summary>「服」「人物」などの見出しで分けて並べる（2026-12-23 ユーザー希望「グループ分けして見やすくしてほしい」）。</summary>
    private static ListCollectionView Grouped(List<GenreRow> rows)
    {
        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(GenreRow.Group)));
        return view;
    }

    // ---- 記事ごとの見出し（2026-12-23） ----

    /// <summary>これ以下に絞れていれば、どの記事も開いて出す。</summary>
    private const int OpenAllUpTo = 60;

    private IReadOnlyList<PromptHead> _heads = [];
    private ObservableCollection<object> _lines = [];

    /// <summary>自分で開いた記事（検索・絞り込みをやめても、開いたままにする）。</summary>
    private readonly HashSet<string> _openArticles = [];

    /// <summary>参考プロンプトを、記事の見出しの下にまとめて並べる。</summary>
    private void ShowLibrary(List<PromptRow> shown, object? pick)
    {
        var order = PromptLibrary.Genres(_rows.Select(r => r.Data).OfType<LibraryPrompt>()).Select((g, i) => (g.Genre, i)).ToDictionary(x => x.Genre, x => x.i);
        _heads = [.. shown.GroupBy(r => r.Data is LibraryPrompt p ? (p.Genre, p.Article) : default)
            .OrderBy(g => order.GetValueOrDefault(g.Key.Genre)).ThenBy(g => g.Key.Article, StringComparer.CurrentCulture)
            .Select(g => new PromptHead(g.Key.Article, _genre is null ? g.Key.Genre : "", [.. g]))];
        var all = shown.Count <= OpenAllUpTo || _heads.Count == 1;
        foreach (var head in _heads)
            head.IsOpen = all || _openArticles.Contains(head.Article);
        _lines = [.. _heads.SelectMany(h => h.IsOpen ? h.Rows.Prepend<object>(h) : [h])];
        var row = shown.Find(r => Same(r.Data, pick)) ?? (all ? _heads.FirstOrDefault()?.Rows[0] : null);
        _filling = true;
        List.ItemsSource = _lines;
        List.SelectedItem = row is not null && _lines.Contains(row) ? row : null;
        _filling = false;
        _shell.CreateCountText = $"{shown.Count:N0} 件・{_heads.Count:N0} 記事";
        ShowForm(row?.Data);
    }

    private void Toggle(PromptHead head)
    {
        var at = _lines.IndexOf(head) + 1;
        if (at == 0)
            return;
        head.IsOpen = !head.IsOpen;
        _filling = true; // しまっても、右の詳細はそのまま
        if (head.IsOpen)
        {
            _openArticles.Add(head.Article);
            for (var i = 0; i < head.Count; i++)
                _lines.Insert(at + i, head.Rows[i]);
        }
        else
        {
            _openArticles.Remove(head.Article);
            for (var i = head.Count - 1; i >= 0; i--)
                _lines.RemoveAt(at + i);
        }
        _filling = false;
    }

    private void OnListPressed(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(List, (DependencyObject)e.OriginalSource) is not ListBoxItem { DataContext: PromptHead head })
            return;
        Toggle(head);
        _filling = true; // 見出しは選ばず、右に出しているものの行を選んだままにする
        List.SelectedItem = _lines.OfType<PromptRow>().FirstOrDefault(r => Same(r.Data, _formData));
        _filling = false;
    }

    private void OnListKey(object sender, KeyEventArgs e)
    {
        if (List.SelectedItem is not PromptHead head || !(e.Key is Key.Enter or Key.Space || e.Key == Key.Right && !head.IsOpen || e.Key == Key.Left && head.IsOpen))
            return;
        Toggle(head);
        e.Handled = true;
    }

    /// <summary>ジャンルは左に並べ、幅が足りないときは一覧の上の欄にする。</summary>
    private void PlaceGenres()
    {
        var (library, wide) = (_tab == Tab.Library, Both.ActualWidth is 0 or >= 800);
        Genres.Visibility = library && wide ? Visibility.Visible : Visibility.Collapsed;
        GenrePick.Visibility = library && !wide ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGenre(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || ((System.Windows.Controls.Primitives.Selector)sender).SelectedItem is not GenreRow row)
            return;
        _genre = row.Key;
        _filling = true;
        Genres.SelectedItem = GenrePick.SelectedItem = row;
        _filling = false;
        ShowRows(Now);
    }

    private bool InGenre(PromptRow row) => row.Data is not LibraryPrompt p || _genre is null || p.Genre == _genre;

    private List<PromptRow> Read() => _tab switch
    {
        Tab.Recipes => [.. _hub.Store.Recipes().Select(r => new PromptRow(r, r.Name, $"{r.Uses:N0} 回", r.Body))],
        Tab.Wildcards => [.. _hub.Store.Wildcards().Select(w => new PromptRow(w, w.Name, $"{w.Items.Length:N0} 語", string.Join(", ", w.Items)))],
        Tab.Characters => [.. _hub.Store.Characters().Select(c => new PromptRow(c, c.Name, CreatePages.BaseLabel(c.BaseModel), c.Tags))],
        _ => [],
    };

    /// <summary>一覧の 1 行に出す分だけ（改行があると、行が高くなる）。</summary>
    private static string OneLine(string text) => (text.Length > 160 ? text[..160] : text).ReplaceLineEndings(" ");

    private static IEnumerable<string> TagsOf(PromptRow row) => row.Data switch
    {
        KilnRecipe r => r.Tags,
        LibraryPrompt p => p.Tags,
        _ => [],
    };

    private void ShowTags()
    {
        TagRow.Children.Clear();
        var tags = _rows.SelectMany(TagsOf).GroupBy(t => t).OrderByDescending(g => g.Count()).Take(14).Select(g => g.Key).ToList();
        if (_tag is { } now && !tags.Contains(now))
        {
            // 選んでいたタグの付いたものがもうなければ、絞り込みをやめる（札も出ないので、空の一覧から戻れなくなる）
            if (_rows.Exists(r => TagsOf(r).Contains(now)))
                tags.Add(now);
            else
                _tag = null;
        }
        if (tags.Count == 0)
            return;
        foreach (var tag in tags.Prepend(null))
        {
            var chip = new RadioButton { Style = (Style)FindResource("Choice"), Height = 28, Padding = new Thickness(11, 0, 11, 0), Margin = new Thickness(0, 0, 6, 6), GroupName = "PromptTags", Content = tag ?? "すべて", IsChecked = tag == _tag };
            chip.Checked += (_, _) =>
            {
                var now = SaveBeforeLeaving(Now);
                _tag = tag;
                ShowRows(now);
            };
            TagRow.Children.Add(chip);
        }
    }

    private static bool Same(object a, object? b) => (a, b) switch
    {
        (KilnRecipe x, KilnRecipe y) => x.Id == y.Id,
        (KilnCharacter x, KilnCharacter y) => x.Id == y.Id,
        (KilnWildcard x, KilnWildcard y) => x.Name == y.Name,
        (LibraryPrompt x, LibraryPrompt y) => x == y,
        _ => false,
    };

    private void ShowRows(object? pick)
    {
        var words = SearchPart.Text.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        var shown = _rows.Where(r => InGenre(r) && (_tag is null || TagsOf(r).Contains(_tag)))
            .Where(r => words.All(w => r.Title.Contains(w, StringComparison.OrdinalIgnoreCase) || r.Text.Contains(w, StringComparison.OrdinalIgnoreCase) || r.Also.Contains(w, StringComparison.OrdinalIgnoreCase) || TagsOf(r).Any(t => t.Contains(w, StringComparison.OrdinalIgnoreCase)))).ToList();
        if (_tab == Tab.Library)
        {
            ShowLibrary(shown, pick);
            return;
        }
        _filling = true;
        List.ItemsSource = shown;
        List.SelectedItem = shown.Find(r => Same(r.Data, pick)) ?? shown.FirstOrDefault();
        _filling = false;
        _shell.CreateCountText = $"{shown.Count:N0} 件";
        ShowForm(Selected?.Data);
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (_tab != Tab.Trends)
            ShowRows(SaveBeforeLeaving(Now));
    }

    private void OnPicked(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || List.SelectedItem is PromptHead) // 見出しへ矢印で移っただけなら、右はそのまま
            return;
        var pick = Selected?.Data;
        if (_dirty)
            ShowRows(SaveBeforeLeaving(pick)); // 一覧も、保存した内容に替える
        else
            ShowForm(pick);
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        SaveIfDirty();
        _filling = true;
        List.SelectedItem = null;
        _filling = false;
        ShowForm(_tab switch
        {
            Tab.Recipes => new KilnRecipe(0, "", "", "illustrious", [], "", 0, 0, 0),
            Tab.Characters => new KilnCharacter(0, "", "illustrious", "", [], null, "", 0),
            _ => new KilnWildcard("", []),
        });
    }

    // ---- 右の詳細 ----

    /// <summary>直したまま別のものを選んだら、そこまでの内容を保存する（名前がなければ仮の名前を付ける。書いたものを捨てない）。</summary>
    private bool SaveIfDirty()
    {
        _leaving = true;
        var saved = _dirty && _save is { } save && save();
        _leaving = false;
        if (saved)
            _shell.StatusText = "直した内容を保存しました";
        _dirty = false;
        return saved;
    }

    private bool _leaving;

    /// <summary>直した内容を保存して、一覧の中身も新しくする。</summary>
    private object? SaveBeforeLeaving(object? pick)
    {
        if (!SaveIfDirty())
            return pick;
        try { _rows = Read(); }
        catch (Exception e) when (e is SqliteException or KilnSettingsBrokenException) { _shell.StatusText = "読めませんでした: " + e.Message; }
        return pick;
    }

    private void ShowForm(object? data)
    {
        Form.Children.Clear();
        Side.Children.Clear();
        Bar.Children.Clear();
        PlaceSide();
        (_save, _dirty, _formData) = (null, false, data);
        _shotsTurn++;
        switch (data)
        {
            case KilnRecipe r: RecipeForm(r); break;
            case LibraryPrompt p: LibraryForm(p); break;
            case KilnWildcard w: WildcardForm(w); break;
            case KilnCharacter c: CharacterForm(c); break;
            default:
                Form.Children.Add(new TextBlock
                {
                    Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 30, 0, 0), TextAlignment = TextAlignment.Center,
                    Text = !_hub.IsReady ? "「生成」の準備をすると使えます。" : _heads.Count > 0 && _tab == Tab.Library ? "左の記事を開いて、プロンプトを選んでください。" : _rows.Count > 0 ? "合うものがありません。" : _tab switch
                    {
                        Tab.Recipes => "気に入ったプロンプトを保存しておくと、あとから「生成」に入れられます。「＋ 新しく作る」か、「生成」のプロンプトの上と「生成結果」の「保存」で足します。",
                        Tab.Wildcards => "プロンプトに __名前__ と書くと、生成するたびにここの語から1つを選びます。",
                        Tab.Characters => "見た目のタグとLoRAを組にして覚えておくと、「生成」でまとめて入れられます。",
                        _ => "",
                    },
                });
                break;
        }
        _dirty = false;
        FormScroll.ScrollToTop();
    }

    private TextBlock Label(string text, double top = 14)
    {
        var label = new TextBlock { Style = (Style)FindResource("FieldLabel"), Margin = new Thickness(0, top, 0, 6) };
        FormParts.Fill(label, text, (Brush)FindResource("SubtleTextBrush"));
        Form.Children.Add(label);
        return label;
    }

    private TextBox Field(string label, string value, string hint = "", double height = 0, double top = 14)
    {
        Label(label, top);
        var box = new TextBox { Style = (Style)FindResource(height > 0 ? "Area" : "Field"), Tag = hint, Text = value };
        if (height > 0)
            box.MinHeight = height;
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        box.TextChanged += (_, _) => _dirty = true;
        Form.Children.Add(box);
        return box;
    }

    private ComboBox Pick<T>(string label, IReadOnlyList<(T Value, string Text)> options, T value, double width = 260)
    {
        Label(label);
        var box = new ComboBox { Style = (Style)FindResource("Pick"), Width = width, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        foreach (var (v, text) in options)
            box.Items.Add(new ComboBoxItem { Content = text, Tag = v });
        box.SelectedIndex = options.ToList().FindIndex(o => EqualityComparer<T>.Default.Equals(o.Value, value));
        box.SelectionChanged += (_, _) => _dirty = true;
        Form.Children.Add(box);
        return box;
    }

    private static string Picked(ComboBox box, string fallback) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private Button BarButton(string text, Action act, string style = "SmallButton", Dock dock = Dock.Left)
    {
        var button = new Button { Style = (Style)FindResource(style), Content = text, Margin = new Thickness(dock == Dock.Right ? 8 : 0, 0, dock == Dock.Left ? 8 : 0, 0) };
        button.Click += (_, _) => act();
        DockPanel.SetDock(button, dock);
        Bar.Children.Add(button);
        Bar.LastChildFill = false;
        return button;
    }

    private static string[] Split(string text) => [.. text.Split([',', '、', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct()];

    /// <summary>書いて、一覧を読み直す。書けなければ false。</summary>
    private bool Write(Action write)
    {
        try
        {
            write();
            return true;
        }
        catch (Exception e) when (e is SqliteException or KilnSettingsBrokenException)
        {
            _shell.StatusText = "保存できませんでした: " + e.Message;
            return false;
        }
    }

    /// <param name="content">名前のほかに書いたもの。</param>
    private bool Named(TextBox name, string content)
    {
        if (name.Text.Trim().Length > 0)
            return true;
        if (_leaving)
        {
            if (content.Trim().Length == 0)
                return false;
            name.Text = $"名前なし {DateTime.Now:M月d日 HH時mm分ss秒}";
            return true;
        }
        _shell.StatusText = "名前を入れてください";
        name.Focus();
        return false;
    }

    private void SaveNow(Func<object?> data)
    {
        if (_save?.Invoke() != true)
            return;
        _dirty = false;
        _shell.StatusText = "保存しました";
        Loading = LoadAsync(data());
    }

    private void Remove(string name, Action delete)
    {
        if (!_shell.ConfirmCreate($"「{name}」を削除しますか？", "保存した内容を消します。生成した画像には触れません。", [], "削除する") || !Write(delete))
            return;
        _dirty = false;
        _shell.StatusText = $"「{name}」を削除しました";
        Loading = LoadAsync(null);
    }

    /// <summary>参考プロンプト。読むだけで、直したいときは「保存したプロンプト」に写す。</summary>
    private void LibraryForm(LibraryPrompt p)
    {
        Form.Children.Add(new TextBlock { Text = p.Title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("TextBrush") });
        Form.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 6, 0, 0), Text = p.Site.Length > 0 ? $"{p.Article}（{p.Site}）" : p.Article });
        if (p.Url.Length > 0)
        {
            var open = new Button { Style = (Style)FindResource("SmallButton"), Content = "元の記事を開く", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            open.Click += (_, _) => CreatePages.OpenUrl(p.Url);
            Form.Children.Add(open);
        }
        var body = Field("プロンプト", p.Prompt, height: 150);
        body.IsReadOnly = true;
        BarButton("このプロンプトで生成", () => _shell.OpenGenerate(new GeneratePreset { Label = p.Title, Body = p.Prompt }), "PrimaryButton");
        BarButton("保存したプロンプトに入れる", () =>
        {
            var baseModel = (_hub.Ui<GenerateState>("generate") ?? new GenerateState()).BaseModel;
            if (Write(() => _hub.Store.SaveRecipe(new KilnRecipe(0, p.Title, p.Prompt, baseModel, [], $"{p.Article}\n{p.Url}".Trim(), 0, 0, 0))))
                _shell.StatusText = $"「{p.Title}」を「保存したプロンプト」に入れました";
        }).IsEnabled = _hub.IsReady;
        BarButton("コピー", () => _shell.StatusText = CreatePages.Copy(p.Prompt) ? "プロンプトをコピーしました" : "コピーできませんでした（ほかのアプリがクリップボードを使っています）");
        SideLoading = SamplesAsync(p);
    }

    /// <summary>参考プロンプトの作例。控えがなければ 1 枚ずつ取り、取れたものから出す。続けて選んでいる間は取りに行かない。</summary>
    private async Task SamplesAsync(LibraryPrompt p)
    {
        var turn = _shotsTurn;
        List<(string Name, string Url)> all = [.. p.Images.Select(url => (Name: PromptLibrary.PictureName(p, url), Url: url)).Where(i => i.Name is not null).Select(i => (i.Name!, i.Url)).DistinctBy(i => i.Item1)];
        if (all.Count == 0)
            return;
        var label = new TextBlock { Style = (Style)FindResource("FieldLabel"), Margin = new Thickness(0, 0, 0, 6), Text = p.Shared ? "同じ見出しの作例" : "作例" };
        var note = new TextBlock { Style = (Style)FindResource("Sub"), Text = "作例を読み込んでいます…" };
        var wall = new ShotWall(this, _shell, 300, "作例");
        Side.Children.Add(label);
        Side.Children.Add(note);
        Side.Children.Add(wall);
        PlaceSide();
        var folder = PromptLibrary.PicturesOf(_hub.Store.DataDir);
        var cache = new Collect.Downloads.ThumbnailCache(folder);
        List<Shot> shots = [];
        var waited = false;
        foreach (var (name, url) in all)
        {
            if (!waited && !File.Exists(Path.Combine(folder, name)))
            {
                waited = true;
                await Task.Delay(300);
            }
            if (turn != _shotsTurn)
                return;
            var file = await cache.FetchNamedAsync(name, url, p.Url, CancellationToken.None);
            if (turn != _shotsTurn)
                return;
            if (file is null)
                continue;
            shots.Add(new Shot(file, file, 0, p.Title));
            wall.Show(shots);
        }
        note.Text = shots.Count == all.Count ? "" : shots.Count > 0 ? "読めなかった作例があります。" : "作例を読めませんでした。「元の記事を開く」で見られます。";
        note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        await wall.Loading;
    }

    private void RecipeForm(KilnRecipe recipe)
    {
        var now = recipe;
        var name = Field("名前", recipe.Name, "ニックネームのような短い名前", top: 0);
        var model = Pick("ベースモデル", CreatePages.BaseModels, recipe.BaseModel);
        var body = Field("プロンプト", recipe.Body, "英語のタグをカンマで区切って書きます", 150);
        WildNote(body);
        var tags = Field("タグ（カンマで区切る）", string.Join(", ", recipe.Tags), "人物, 夜");
        var note = Field("メモ", recipe.Note, height: 60);
        KilnRecipe Now() => now with { Name = name.Text.Trim(), BaseModel = Picked(model, "illustrious"), Body = body.Text.Trim(), Tags = Split(tags.Text), Note = note.Text.Trim() };
        _save = () => Named(name, body.Text) && Write(() => now = Now() with { Id = _hub.Store.SaveRecipe(Now()) });
        if (recipe.Id != 0)
            SideLoading = ShotsAsync(recipe.Body);

        BarButton("このプロンプトで生成", () =>
        {
            SaveIfDirty();
            if (now.Id != 0)
                Write(() => _hub.Store.UseRecipe(now.Id));
            _shell.OpenGenerate(new GeneratePreset { Label = now.Name.Length > 0 ? now.Name : "プロンプト", Body = body.Text.Trim(), BaseModel = Picked(model, "illustrious") });
        }, "PrimaryButton");
        BarButton("保存", () => SaveNow(() => now));
        if (recipe.Id == 0)
            return;
        BarButton("複製", () =>
        {
            SaveIfDirty();
            var copy = now with { Id = 0, Name = now.Name + "（複製）", Uses = 0 };
            if (Write(() => copy = copy with { Id = _hub.Store.SaveRecipe(copy) }))
                Loading = LoadAsync(copy);
        });
        BarButton("削除", () => Remove(recipe.Name, () => _hub.Store.DeleteRecipe(recipe.Id)), "DangerButton", Dock.Right);
    }

    /// <summary>プロンプトの中の __名前__ と {名前} の説明を、その下に出す。</summary>
    private void WildNote(TextBox body)
    {
        List<KilnWildcard> known = [];
        try { known = [.. _hub.Store.Wildcards()]; }
        catch (SqliteException) { } // 読めない間は、説明を出さない
        var note = new TextBlock { Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 6, 0, 0) };
        void Show()
        {
            var lines = PromptTags.Wildcards(body.Text).Select(n => known.Find(w => w.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) is { } w
                ? $"__{n}__：{w.Items.Length:N0} 語から毎回1つ（{string.Join("、", w.Items.Take(4))}…）" : $"__{n}__：この名前のワイルドカードがありません").ToList();
            if (PromptTags.Variables(body.Text) is { Count: > 0 } variables)
                lines.Add($"{string.Join("・", variables.Select(v => $"{{{v}}}"))}：生成するときに言葉を入れます");
            note.Text = string.Join("\n", lines);
        }
        body.TextChanged += (_, _) => Show();
        Show();
        Form.Children.Add(note);
    }

    /// <summary>近い画像の欄を、広いときは右に、狭いときは下に置く。画像がなければ、入力の欄を 900px まで広げる。</summary>
    private void PlaceSide()
    {
        var beside = Side.Children.Count > 0 && FormScroll.ActualWidth >= 820;
        SideColumn.Width = beside ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(Side, beside ? 1 : 0);
        Grid.SetRow(Side, beside ? 0 : 1);
        Side.Margin = beside ? new Thickness(28, 0, 0, 0) : new Thickness(0, 18, 0, 0);
        FormColumn.MaxWidth = beside ? double.PositiveInfinity : 900;
    }

    /// <summary>このプロンプトに近い画像（新しい順に 16 枚）。</summary>
    private Task ShotsAsync(string body)
    {
        var words = PromptTags.OfImage(body).Take(6).ToArray(); // 品質タグは画像の側で数えないので、入れると 1 枚も合わない
        return words.Length == 0 ? Task.CompletedTask
            : SideShotsAsync(() => [.. _hub.Store.Out(new OutFilter(OutTab.Adopted) { Tags = words }, 16).Select(i => i.Image).OfType<KilnImage>()], "このプロンプトに近い画像");
    }

    /// <summary>右（狭ければ下）に絵を並べる。読めない・1 枚もなければ出さない。</summary>
    private async Task SideShotsAsync(Func<List<KilnImage>> load, string title)
    {
        var turn = ++_shotsTurn;
        var items = await Task.Run(() =>
        {
            try { return load(); }
            catch (SqliteException) { return []; }
        });
        if (items.Count == 0 || turn != _shotsTurn)
            return;
        var label = new TextBlock { Style = (Style)FindResource("FieldLabel"), Margin = new Thickness(0, 0, 0, 6) };
        FormParts.Fill(label, $"{title}（{items.Count:N0} 枚）", (Brush)FindResource("SubtleTextBrush"));
        var wall = new ShotWall(this, _shell, 200);
        wall.Show(items.Select(i => Shot.Of(new ResultItem(i))));
        Side.Children.Clear();
        Side.Children.Add(label);
        Side.Children.Add(wall);
        PlaceSide();
        await wall.Loading;
    }

    /// <summary>近い画像の読み込み（テスト・見本の画面）。</summary>
    internal Task SideLoading { get; private set; } = Task.CompletedTask;

    private int _shotsTurn;

    private void WildcardForm(KilnWildcard wildcard)
    {
        var now = wildcard;
        var name = Field("名前（プロンプトには __名前__ と書きます）", wildcard.Name, "hairstyle", top: 0);
        var items = Field("語（1行に1つ）", string.Join(Environment.NewLine, wildcard.Items), "ponytail", 320);
        items.TextWrapping = TextWrapping.NoWrap;
        _save = () =>
        {
            if (!Named(name, items.Text))
                return false;
            var next = new KilnWildcard(name.Text.Trim().Trim('_'), [.. items.Text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)]);
            if (next.Items.Length == 0)
            {
                _shell.StatusText = "語を1つ以上入れてください";
                return false;
            }
            bool Taken(string wanted) => wanted != now.Name && _hub.Store.Wildcards().Any(w => w.Name == wanted);
            for (var n = 2; _leaving && Taken(next.Name); n++)
                next = next with { Name = $"{name.Text.Trim().Trim('_')}_{n}" };
            if (Taken(next.Name))
            {
                _shell.StatusText = $"「{next.Name}」はもうあります";
                return false;
            }
            return Write(() =>
            {
                _hub.Store.SaveWildcard(next.Name, next.Items);
                if (now.Name.Length > 0 && now.Name != next.Name)
                    _hub.Store.SaveWildcard(now.Name, []);
                now = next;
            });
        };
        BarButton("保存", () => SaveNow(() => now), "PrimaryButton");
        if (wildcard.Name.Length == 0)
            return;
        BarButton("プロンプトに書く形をコピー", () => _shell.StatusText = CreatePages.CopyText($"__{now.Name}__", $"「__{now.Name}__」"));
        BarButton("削除", () => Remove(wildcard.Name, () => _hub.Store.SaveWildcard(wildcard.Name, [])), "DangerButton", Dock.Right);
    }

    private void CharacterForm(KilnCharacter character)
    {
        var now = character;
        var name = Field("名前", character.Name, "ニックネーム", top: 0);
        var model = Pick("ベースモデル", CreatePages.BaseModels, character.BaseModel);
        var tags = Field("見た目のタグ", character.Tags, "1girl, short hair, blue eyes", 90);
        var loras = Field("LoRA（1行に1つ。名前:強さ）", string.Join(Environment.NewLine, character.Loras.Select(l => $"{l.Name}:{l.Strength.ToString("0.##", CultureInfo.InvariantCulture)}")), "名前.safetensors:0.8", 70);
        var add = new Button { Style = (Style)FindResource("SmallButton"), Content = "LoRAを選んで足す", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        add.Click += (_, _) => LoraMenu(add, m => loras.Text = (loras.Text.TrimEnd() + Environment.NewLine + m.Name + ":0.8").TrimStart());
        Form.Children.Add(add);
        (string, string)[] none = [("", "決めない")];
        List<(string, string)> checkpoints = [.. none, .. _models.Where(m => m.Kind == "Checkpoint").Select(m => (m.Name, m.Title))];
        // 今は手元にないモデル・区切りの違う名前も選んだままにする（選べないと、ほかを直して保存しただけで消える）
        var chosen = character.Checkpoint is { Length: > 0 } saved ? checkpoints.Find(c => FormParts.SameName(c.Item1, saved)).Item1 : "";
        if (chosen is null)
            checkpoints.Add((chosen = character.Checkpoint!, CreatePages.Short(character.Checkpoint) + "（見つかりません）"));
        var checkpoint = Pick("モデル", checkpoints, chosen, 420);
        var note = Field("メモ", character.Note, height: 60);
        KilnCharacter Now() => now with
        {
            Name = name.Text.Trim(), BaseModel = Picked(model, "illustrious"), Tags = tags.Text.Trim(), Loras = [.. ParseLoras(loras.Text)],
            Checkpoint = Picked(checkpoint, "") is { Length: > 0 } c ? c : null, Note = note.Text.Trim(),
        };
        _save = () => Named(name, tags.Text + loras.Text) && Write(() => now = Now() with { Id = _hub.Store.SaveCharacter(Now()) });

        BarButton("このキャラクターで生成", () =>
        {
            SaveIfDirty();
            var c = Now();
            _shell.OpenGenerate(new GeneratePreset { Label = c.Name, Prepend = c.Tags, BaseModel = c.BaseModel, Checkpoint = c.Checkpoint, AddLoras = [.. c.Loras.Select(l => new LoraSpec(l.Name, l.Strength))] });
        }, "PrimaryButton");
        BarButton("保存", () => SaveNow(() => now));
        if (character.Id != 0)
            BarButton("削除", () => Remove(character.Name, () => _hub.Store.DeleteCharacter(character.Id)), "DangerButton", Dock.Right);
    }

    /// <summary>「名前:強さ」の行を読む（強さがなければ 1.0）。</summary>
    internal static IEnumerable<KilnLora> ParseLoras(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var at = line.LastIndexOf(':');
            yield return at > 0 && double.TryParse(line[(at + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var strength)
                ? new KilnLora(line[..at].Trim(), strength) : new KilnLora(line, 1);
        }
    }

    private void LoraMenu(FrameworkElement target, Action<LocalModel> pick)
    {
        var menu = CreatePages.Menu(target);
        CreatePages.FillLoras(menu, _models, pick);
        menu.IsOpen = true;
    }

    // ---- 傾向 ----

    private sealed record TrendGroup(string Key, int Count, int Fired, int High, double? AvgRating);

    private sealed record LikedTag(string Tag, int High, int All, double Lift);

    private sealed record TrendsResult(int Total, int Kept, int Rated, int High, TrendGroup[] Checkpoints, TrendGroup[] Loras, TrendGroup[] Samplers, TrendGroup[] Sizes, TrendGroup[] StepGroups, TrendGroup[] CfgGroups, LikedTag[] LikedTags);

    private int _trendTurn;

    private async Task LoadTrendsAsync()
    {
        var turn = ++_trendTurn;
        Trend.Children.Clear();
        void Note(string text) => Trend.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 20, 0, 0), Text = text });
        _shell.CreateCountText = "";
        if (!_hub.HasEngine || !_hub.IsReady)
        {
            Note("傾向の集計には生成エンジンが必要です。「生成」の準備の画面から追加できます。");
            return;
        }
        Note("集計しています…");
        TrendsResult trends;
        try { trends = await _hub.CallAsync<TrendsResult>("trends", TrendArgs); }
        catch (EngineException e)
        {
            if (turn != _trendTurn)
                return;
            Trend.Children.Clear();
            Note(e.Message);
            return;
        }
        if (_tab != Tab.Trends || turn != _trendTurn)
            return;
        ShowTrends(trends);
    }

    private sealed record TrendSummary(string[] Points, string[] Next);

    /// <summary>傾向の要点と次に試すことを、ローカルLLMに書いてもらう欄。</summary>
    private FrameworkElement SummaryCard()
    {
        var body = new StackPanel();
        var go = new Button { Style = (Style)FindResource("SmallButton"), Content = "LLMにまとめてもらう", HorizontalAlignment = HorizontalAlignment.Left, Margin = default, IsEnabled = _hub.HasLlm };
        go.ToolTip = _hub.HasLlm ? "傾向の要点と、次に試すとよいことを書いてもらいます" : "設定の「作る」でローカルLLMを選ぶと使えます";
        ToolTipService.SetShowOnDisabled(go, true);
        body.Children.Add(go);
        go.Click += async (_, _) =>
        {
            (go.IsEnabled, go.Content) = (false, "まとめています…");
            while (body.Children.Count > 1)
                body.Children.RemoveAt(1);
            try
            {
                var summary = await _hub.CallAsync<TrendSummary>("trend_summary", TrendArgs);
                Lines("分かったこと", summary.Points);
                Lines("次に試すこと", summary.Next);
            }
            catch (EngineException e) { Lines("まとめられませんでした", [e.Message]); }
            (go.IsEnabled, go.Content) = (true, "もう一度まとめてもらう");
        };
        return new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 0, 12), Child = body };

        void Lines(string title, string[] lines)
        {
            if (lines.Length == 0)
                return;
            body.Children.Add(new TextBlock { Style = (Style)FindResource("Section"), FontSize = 14, Text = title, Margin = new Thickness(0, 12, 0, 4) });
            foreach (var line in lines)
                body.Children.Add(new TextBlock { Text = "・" + line, FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) });
        }
    }

    /// <summary>見本の画面: 架空の傾向（本物は生成エンジンが数える）。</summary>
    internal void PoseTrends() => ShowTrends(new(240, 168, 60, 22, [new("架空の絵柄モデル.safetensors", 150, 112, 16, 3.9), new("架空の写実モデル.safetensors", 90, 56, 6, 3.4)],
        [new("架空の水彩.safetensors", 80, 64, 11, 4.1)], [new("euler_ancestral", 200, 144, 20, 3.8)], [new("832x1216", 190, 140, 18, 3.8)], [new("28", 220, 158, 21, 3.8)], [new("5.5", 180, 133, 17, 3.8)],
        [new("sunset", 9, 24, 2.1), new("window", 6, 20, 1.6)]));

    private static object TrendArgs => new { threshold = 4, model = (string?)null, tzOffset = (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalMinutes };

    private void ShowTrends(TrendsResult t)
    {
        Trend.Children.Clear();
        if (t.Total == 0)
        {
            Trend.Children.Add(new TextBlock { Style = (Style)FindResource("Sub"), Text = "生成した画像がたまると、残りやすい設定がここに出ます。" });
            return;
        }
        Trend.Children.Add(new TextBlock
        {
            Style = (Style)FindResource("Sub"), Margin = new Thickness(0, 0, 0, 12),
            Text = $"生成した {t.Total:N0} 枚のうち、採用 {t.Kept:N0} 枚（{Share(t.Kept, t.Total)}）。★を付けた {t.Rated:N0} 枚のうち、★4以上は {t.High:N0} 枚です。棒は採用になった割合です。",
        });
        Trend.Children.Add(SummaryCard());
        var grid = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, -12, 0) };
        Trend.Children.Add(grid);
        void Card(string title, IEnumerable<(string Name, double Share, string Text)> rows)
        {
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Style = (Style)FindResource("Section"), FontSize = 14, Text = title, Margin = new Thickness(0, 0, 0, 10) });
            foreach (var (name, share, text) in rows)
            {
                var head = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
                var side = new TextBlock { Text = text, FontSize = 13, Foreground = (Brush)FindResource("SubtleTextBrush") };
                DockPanel.SetDock(side, Dock.Right);
                head.Children.Add(side);
                head.Children.Add(new TextBlock { Text = name, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = name, Margin = new Thickness(0, 0, 10, 0) });
                body.Children.Add(head);
                body.Children.Add(new ProgressBar { Style = (Style)FindResource("ThinProgressBar"), Value = share * 100, Margin = new Thickness(0, 0, 0, 10) });
            }
            if (body.Children.Count > 1)
                grid.Children.Add(new Border { Style = (Style)FindResource("Card"), Margin = new Thickness(0, 0, 12, 12), Child = body });
        }
        static string Share(int part, int all) => all == 0 ? "—" : $"{part * 100.0 / all:0}%";
        static IEnumerable<(string, double, string)> Groups(TrendGroup[] groups, bool file = false) => groups.Where(g => g.Count >= 3).Take(10)
            .Select(g => (file ? CreatePages.Short(g.Key) : g.Key, (double)g.Fired / g.Count, $"{Share(g.Fired, g.Count)}・{g.Count:N0} 枚" + (g.AvgRating is { } avg ? $"・★{avg:0.0}" : "")));
        Card("モデル", Groups(t.Checkpoints, file: true));
        Card("LoRA", Groups(t.Loras, file: true));
        Card("サンプラー", Groups(t.Samplers));
        Card("大きさ", Groups(t.Sizes));
        Card("ステップ数", Groups(t.StepGroups));
        Card("CFG", Groups(t.CfgGroups));
        Card("★4以上の画像に多いタグ", t.LikedTags.Take(12).Select(g => (g.Tag, g.All == 0 ? 0 : (double)g.High / g.All, $"{g.High:N0} / {g.All:N0} 枚")));
    }
}
