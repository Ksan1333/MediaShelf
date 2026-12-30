using System.Windows;
using System.Windows.Controls;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>ジャンルの表の 1 枚。</summary>
/// <param name="Share">いちばん多いものを 1 としたときの大きさ（下の棒）。</param>
public sealed record ComikeGenreTile(ComikeGenre Genre, string Detail, double Share, bool IsPicked)
{
    public string Name => Genre.Name;

    public string CountText => $"{Genre.Count:N0}";

    public string FavoriteText => $"★ {Genre.Favorites:N0}";

    public Visibility FavoriteVisibility => Genre.Favorites > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string Hint => $"{Name}\n{Genre.Count:N0} サークル{(Genre.Favorites > 0 ? $"（お気に入り {Genre.Favorites:N0}）" : "")}\n{Detail}\n押すと、このサークルを並べます";
}

/// <summary>ジャンルの表の、日ごとのまとまり（原作は 1 つだけで、見出しなし）。</summary>
public sealed record ComikeGenreGroup(string Title, IReadOnlyList<ComikeGenreTile> Tiles, int Columns)
{
    public Visibility TitleVisibility => Title.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>ジャンルと原作の表（2026-12-23 ユーザー決定「ジャンルの表から選ぶ」「原作でも選べる」）。「ジャンル」のボタンの中から開く。</summary>
public partial class ComikePage
{
    /// <summary>札の幅の目安。原作は日ごとの数を出すので、広くする。</summary>
    double GenreTileWidth => ByOriginal.IsChecked == true ? 290 : 236;

    /// <summary>絞り込みの原作（<see cref="genre"/> とは、どちらか片方だけ）。</summary>
    string? original;

    bool HasGenres { get; set; }

    void OnGenreKind(object sender, RoutedEventArgs e) => ShowGenres();

    void OnGenrePaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && Mode == View.Genres && ColumnsOfGenres() != (GenreGroups.ItemsSource as List<ComikeGenreGroup>)?.FirstOrDefault()?.Columns)
            ShowGenres();
    }

    int ColumnsOfGenres() => Math.Max(1, (int)((GenrePane.ActualWidth - SystemParameters.VerticalScrollBarWidth) / GenreTileWidth));

    /// <summary>表を作る。数は、お気に入りだけなどの絞り込みに関係なく、この回の全部。検索の言葉は、ジャンルの名前に当てる。</summary>
    void ShowGenres()
    {
        if (loading || !IsInitialized || Mode != View.Genres)
            return;
        var marked = favorites.Select(f => f.Circle.Id).ToHashSet();
        var byGenre = ComikeGenres.ByGenre(circles, comike.DayCount, marked);
        var byOriginal = ComikeGenres.ByOriginal(circles, comike.DayCount, marked);
        ByGenre.Content = $"ジャンル {byGenre.Count:N0}";
        ByOriginal.Content = $"原作 {byOriginal.Count:N0}";
        ByOriginal.IsEnabled = byOriginal.Count > 0;
        if (byOriginal.Count == 0)
            ByGenre.IsChecked = true;
        var originals = ByOriginal.IsChecked == true;
        var words = ComikeEntry.WordsOf(SearchBox.Text);
        var all = originals ? byOriginal : byGenre;
        var found = all.Where(g => string.Join(' ', ComikeEntry.WordsOf(g.Name)) is var name && words.All(w => name.Contains(w, StringComparison.Ordinal))).ToList();
        var most = Math.Max(1, all.Count > 0 ? all[0].Count : 1);
        var (columns, picked) = (ColumnsOfGenres(), originals ? original : genre);
        ComikeGenreTile Tile(ComikeGenre g) => new(g, DetailOf(g), (double)g.Count / most, g.Name == picked);

        // ジャンルは 1 日にまとまって置かれるので、日で分ける。原作はどの日にもいるので、多い順に並べる
        GenreGroups.ItemsSource = originals || comike.DayCount == 1
            ? found.Count == 0 ? [] : new List<ComikeGenreGroup> { new("", [.. found.Select(Tile)], columns) }
            : found.GroupBy(g => g.MainDay).OrderBy(g => g.Key).Select(g => new ComikeGenreGroup($"{comike.DayText(g.Key)}　{g.Sum(x => x.Count):N0} サークル", [.. g.Select(Tile)], columns)).ToList();
        GenreNote.Text = originals ? $"原作が書いてあるのは、{circles.Count:N0} サークルのうち {circles.Count(c => c.Originals.Count > 0):N0} です。" : "";
        NoGenres.Text = found.Count == 0 && words.Count > 0 ? $"「{SearchBox.Text.Trim()}」の入った{(originals ? "原作" : "ジャンル")}はありません。" : "";
    }

    /// <summary>「東4・東5」か、いくつもの日にいるなら「1日目 1,200・2日目 1,395」。</summary>
    string DetailOf(ComikeGenre g)
    {
        if (g.PerDay.Count(n => n > 0) > 1)
            return string.Join("・", g.PerDay.Select((n, i) => (Day: i + 1, Count: n)).Where(d => d.Count > 0).Select(d => $"{ComikeEvent.DayName(d.Day)} {d.Count:N0}"));
        return string.Join("・", comike.Halls.Where(h => g.Halls.Contains(h.Key)).Select(h => h.Name.Replace("ホール", "")));
    }

    void OnGenreTile(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ComikeGenreTile tile)
            OpenGenre(tile.Genre, ByOriginal.IsChecked == true);
    }

    /// <summary>詳しい欄のジャンル・原作の札を押した：この回のそのサークルを並べる（作者別のタグの札と同じ使い方）。</summary>
    void OpenKind(string name, bool isOriginal)
    {
        var marked = favorites.Select(f => f.Circle.Id).ToHashSet();
        var all = isOriginal ? ComikeGenres.ByOriginal(circles, comike.DayCount, marked) : ComikeGenres.ByGenre(circles, comike.DayCount, marked);
        if (all.FirstOrDefault(g => g.Name == name) is { } picked)
            OpenGenre(picked, isOriginal);
    }

    /// <summary>表で選んだ: この回のすべてのサークルから、全部のホールを並べる。いくつもの日にいるものは「すべての日」で出す。ジャンルをやめたら、前の見かたに戻す。</summary>
    internal void OpenGenre(ComikeGenre picked, bool isOriginal)
    {
        LeaveReview();
        before ??= Now();
        loading = true;
        (genre, original) = isOriginal ? (null, picked.Name) : (picked.Name, (string?)null);
        ShowEverything.IsChecked = true;
        OnlyMust.IsChecked = OnlyWant.IsChecked = OnlyMaybe.IsChecked = false;
        SearchBox.Text = ""; // ジャンルの名前を探した言葉では、サークルが出ない
        searchTimer.Stop();
        backToAllDays = false;
        DayTabs.SelectedIndex = picked.PerDay.Count(n => n > 0) > 1 ? 0 : Math.Clamp(picked.MainDay, 1, comike.DayCount);
        HallTabs.SelectedIndex = 0;
        MapMode.IsChecked = false;
        over = null;
        loading = false;
        Select(null);
        FilterChanged();
    }
}
