using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.Collect.Creators;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの中を、言葉とジャンルで探す段（2027-01-01 ユーザー希望「全てのサイトで文字での検索ができるようにし、ジャンルがあるサイトでは、そのジャンルを複数選択して検索できるように」）。
/// どのサイトでも同じ並びで出し、そのサイトにないものは淡色にする。サイトを開くのは、「探す」か Enter を押したときの 1 回だけ（<see cref="SiteQueries"/>）。
/// </summary>
internal sealed class SiteSearchBar : StackPanel
{
    readonly string source;
    readonly string name;
    readonly SiteSearchShape shape;
    readonly Ui.TextBox words;
    readonly StackPanel chips = new() { Orientation = Orientation.Horizontal };

    /// <summary>番号から名前を引く表（DLsite の URL には番号しかない）。</summary>
    readonly Dictionary<string, string> names = new(StringComparer.Ordinal);

    /// <summary>選んでいる条件（言葉は、欄に入っているもの）。</summary>
    SiteQuery query = SiteQuery.Empty;

    /// <summary>最後に探した条件と、その URL。</summary>
    (SiteQuery Query, string Url)? asked;

    string followed = "";

    /// <param name="name">画面に出すサイトの名前。</param>
    /// <param name="note">段の右に添える文（なければ空）。</param>
    public SiteSearchBar(string source, string name, string note = "")
    {
        (this.source, this.name) = (source, name);
        shape = SiteQueries.ShapeOf(source) ?? throw new ArgumentException(source, nameof(source));
        Orientation = Orientation.Horizontal;
        Margin = new Thickness(0, 0, 0, 8);
        words = new Ui.TextBox
        {
            PlaceholderText = $"{name} を言葉で探す", Width = 280, Height = 32, MinHeight = 32, Padding = new Thickness(10, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
        };
        AutomationProperties.SetName(words, "探す言葉");
        words.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            Find();
        };
        var find = new Chip("探す", glyph: "\uE721") { ToolTip = "この条件の一覧を開く（言葉の欄で Enter でも）" };
        AutomationProperties.SetName(find, find.Text);
        find.Click += (_, _) => Find();
        foreach (var child in new UIElement[] { words, chips, find })
            Children.Add(child);
        if (note.Length > 0)
        {
            var text = new TextBlock { Text = note, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            text.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
            Children.Add(text);
        }
        ShowChips();
    }

    /// <summary>条件の一覧を開く。</summary>
    public required Action<string> Open { get; init; }

    public required Action<string> Status { get; init; }

    /// <summary>今開いているページ（並び順などを引き継ぐ）。</summary>
    public Func<string> Address { get; init; } = () => "";

    /// <summary>ジャンルの一覧（なければ、自分で入れるサイトだけで選べる）。</summary>
    public Func<SiteGenreBook?> Book { get; init; } = () => null;

    /// <summary>「最近選んだもの」を覚えておく場所。</summary>
    public Func<string?> ReadRecent { get; init; } = () => null;

    public Action<string?> KeepRecent { get; init; } = _ => { };

    /// <summary>ジャンルの窓を出して、決めた条件を返す（やめたら null。テストで差し替える）。</summary>
    internal Func<SiteGenreDialog, SiteQuery?>? Ask { get; set; }

    internal Ui.TextBox Words => words;

    /// <summary>選んでいる条件。</summary>
    internal SiteQuery Query => query with { Words = words.Text.Trim() };

    /// <summary>「ジャンル」「すべて含む」の札。</summary>
    internal IReadOnlyList<Chip> Chips => [.. chips.Children.OfType<Chip>()];

    bool IsAdult => Book()?.IsAdult == true;

    // ───────────── 探す ─────────────

    /// <summary>今の条件で探す。</summary>
    public void Find()
    {
        var now = Query;
        if (SiteQueries.Url(source, now, Address(), IsAdult) is not { } url)
        {
            Status(shape.HasGenres ? $"探す言葉を入れるか、{shape.Label}を選んでから押してください。" : "探す言葉を入れてから押してください。");
            words.Focus();
            return;
        }
        asked = (now, url);
        Open(url);
    }

    /// <summary>上の URL の欄に入れた言葉で探す（選んでいるジャンルは、そのまま使う）。</summary>
    public void Find(string text)
    {
        words.Text = text;
        Find();
    }

    /// <summary>開いているページの条件を、欄と札に出す。検索のページでなければ、入れてあるものを残す。</summary>
    public void Follow(string url)
    {
        if (url == followed)
            return; // 同じページの知らせは、何度も届く
        followed = url;
        if (SiteQueries.Read(source, url) is not { } now)
            return;
        // 自分で探した一覧なら、選んだ形のまま出す（pixiv の URL では、言葉とタグを見分けられない）
        if (asked is { } last && Plain(SiteQueries.Read(source, last.Url)) == Plain(now))
            now = last.Query;
        if (!words.IsKeyboardFocusWithin) // 書いている間は変えない
            words.Text = now.Words;
        query = now;
        ShowChips();
        if (now.Genres.Any(g => !names.ContainsKey(g)) && source == Sources.Dlsite)
            _ = NameAsync();
    }

    string? Plain(SiteQuery? of) => of is null ? null : SiteQueries.Url(source, of) ?? "";

    /// <summary>サイトの画面で選んだジャンルの名前を、控えから引く（控えがなければ、番号のまま）。</summary>
    async Task NameAsync()
    {
        if (Book() is not { } book || await book.KnownAsync(source, Floor) is not { Count: > 0 } known)
            return;
        Learn(known.Select(g => (g.Id, g.Name)));
        ShowChips();
    }

    string Floor => SiteQueries.FloorOf(source, Address(), IsAdult);

    void Learn(IEnumerable<(string Id, string Name)> found)
    {
        foreach (var (id, text) in found)
            names[id] = text;
    }

    string NameOf(string id) => names.GetValueOrDefault(id, id);

    // ───────────── 札 ─────────────

    void ShowChips()
    {
        chips.Children.Clear();
        var chosen = query.Genres.Select(NameOf).Concat(query.Without.Select(w => $"除く：{w}")).Concat(query.Kind.Length > 0 ? [NameOfKind(query.Kind)] : []).ToList();
        var label = !shape.HasGenres ? "ジャンル" : shape.KindLabel.Length > 0 ? $"{shape.Label}・{shape.KindLabel}" : shape.Label;
        var genre = new Chip(chosen.Count > 0 ? $"{label} {chosen.Count}" : label, glyphAfter: "\uE70D")
        {
            IsOn = chosen.Count > 0, IsEnabled = shape.HasGenres, Margin = new Thickness(0, 0, 8, 0),
            ToolTip = !shape.HasGenres ? $"{name} には、選べるジャンルがありません" : chosen.Count > 0 ? string.Join("・", chosen) : $"{label}を選ぶ（いくつでも）",
        };
        genre.Click += (_, _) => Choose();
        var any = new Chip(query.Any ? "どれか含む" : "すべて含む", glyphAfter: "\uE70D")
        {
            IsOn = query.Any, IsEnabled = shape.PicksAny, Margin = new Thickness(0, 0, 8, 0),
            ToolTip = shape.PicksAny ? $"{shape.Label}を 2 つ以上選んだときの探し方" : shape.HasGenres ? $"{name} では、選んだものをすべて含むものだけを探せます" : $"{name} には、選べるジャンルがありません",
        };
        any.Click += (_, _) => OpenAnyMenu(any);
        foreach (var chip in new[] { genre, any })
        {
            AutomationProperties.SetName(chip, chip.Text);
            ToolTipService.SetShowOnDisabled(chip, true);
            chip.Opacity = chip.IsEnabled ? 1 : 0.4; // 使えないものも、淡色で同じ場所に残す
            chips.Children.Add(chip);
        }
    }

    string NameOfKind(string id) => SiteGenres.FixedKinds(source).FirstOrDefault(k => k.Id == id)?.Name ?? id;

    void OpenAnyMenu(Chip target)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };
        foreach (var (text, value) in new[] { ("すべて含む", false), ("どれか含む", true) })
        {
            var entry = new MenuItem { Header = text, IsChecked = query.Any == value };
            entry.Click += (_, _) => PickAny(value);
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    /// <summary>「すべて含む」と「どれか含む」を替える（開くのは「探す」を押したとき）。</summary>
    internal void PickAny(bool value)
    {
        query = query with { Any = value };
        ShowChips();
    }

    // ───────────── ジャンルの窓 ─────────────

    /// <summary>ジャンルの窓を出し、決めたらすぐ探す。</summary>
    internal void Choose()
    {
        var recent = RecentGenre.Read(ReadRecent());
        Learn(recent.Select(g => (g.Id, g.Name)));
        var dialog = new SiteGenreDialog(source, name, shape, Query, new Dictionary<string, string>(names), [.. recent.Where(g => IsAdult || !g.IsAdult)])
        {
            Known = () => Book() is { } book ? book.KnownAsync(source, Floor) : Task.FromResult<IReadOnlyList<SiteGenre>>([]),
            Read = ct => Book() is { } book ? book.ReadAsync(source, Floor, ct) : Task.FromResult<IReadOnlyList<SiteGenre>?>(null),
            Forget = () => KeepRecent(null),
        };
        if ((Ask is { } ask ? ask(dialog) : dialog.Show(Window.GetWindow(this))) is not { } chosen)
            return;
        Learn(dialog.Names.Select(n => (n.Key, n.Value)));
        query = chosen;
        ShowChips();
        if (chosen.Genres.Count > 0)
        {
            var adult = SiteQueries.IsAdultFloor(Floor);
            KeepRecent(RecentGenre.Write(RecentGenre.Add(RecentGenre.Read(ReadRecent()), chosen.Genres.Select(g => new RecentGenre(g, NameOf(g), adult)))));
        }
        if (!Query.IsEmpty)
            Find();
    }
}
