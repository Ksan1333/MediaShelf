using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.Collect.Creators;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの中を探す段（<see cref="SiteSearchBar"/>）と、Pawchive の「作者で調べる」「タイトルで調べる」（2026-12-31 ユーザー希望）。
/// Pawchive の作者は、この PC にある作者の一覧の控えから探すので、サイトを開かずに候補が出る。タイトルは、サイトの投稿の検索を開く。
/// </summary>
internal sealed partial class SitePage
{
    SiteSearchBar? search;

    /// <summary>言葉とジャンルで探す段（<see cref="SiteQueries.ShapeOf"/> のあるサイトだけ）。</summary>
    internal SiteSearchBar? Search => search;

    /// <summary>ジャンルの一覧（集めるの画面が入れる）。</summary>
    public SiteGenreBook? GenreBook { get; init; }

    SiteSearchBar? MakeSearch() => SiteQueries.ShapeOf(site) is null ? null : new SiteSearchBar(site, Sources.DisplayName(site))
    {
        Open = Open, Status = status, Address = () => Address, Book = () => GenreBook,
        ReadRecent = () => store.GetSetting(SettingKeys.RecentGenres(site)), KeepRecent = text => store.SetSetting(SettingKeys.RecentGenres(site), text),
    };

    /// <summary>探す段は、作品のページでも出す（ほかのサイトへ出ている間と、取込リストの間だけ隠す）。</summary>
    void ShowSearch()
    {
        if (search is null)
            return;
        StripHost.Visibility = IsList || IsAway ? Visibility.Collapsed : Visibility.Visible;
        search.Follow(Address);
    }

    /// <summary>上の URL の欄に入れた言葉で、このサイトの中を探す。探し方の分からないサイトなら false。</summary>
    public bool Find(string words)
    {
        if (search is not null)
            search.Find(words);
        else if (SearchUrl(site, words) is { } url)
            Open(url);
        else
            return false;
        return true;
    }

    /// <summary>候補に出す作者の数。</summary>
    const int AuthorChoices = 40;

    Ui.TextBox? findBox;
    FrameworkElement? finder;

    /// <summary>言葉を入れる欄（Pawchive だけ）。</summary>
    internal Ui.TextBox? FindBox => findBox;

    /// <summary>出している作者の候補（テスト用）。</summary>
    internal ContextMenu? AuthorMenu { get; private set; }

    FrameworkElement MakeFinder()
    {
        findBox = new Ui.TextBox { PlaceholderText = "作者の名前か、題名の言葉", Width = 280, Height = 32, MinHeight = 32, Padding = new Thickness(10, 0, 6, 0), VerticalContentAlignment = VerticalAlignment.Center, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        AutomationProperties.SetName(findBox, "調べる言葉");
        findBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            _ = FindAuthorsAsync();
        };
        var byAuthor = new Chip("作者で調べる", glyph: "\uE77B") { Margin = new Thickness(0, 0, 8, 0), ToolTip = "名前の合う作者を並べ、選んだ人のページを開く（Enter でも）" };
        byAuthor.Click += (_, _) => _ = FindAuthorsAsync();
        var byTitle = new Chip("タイトルで調べる", glyph: "\uE721") { ToolTip = "この言葉の入った投稿を探す" };
        byTitle.Click += (_, _) => FindTitles();
        AutomationProperties.SetName(byAuthor, byAuthor.Text);
        AutomationProperties.SetName(byTitle, byTitle.Text);
        return new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), Children = { findBox, byAuthor, byTitle } };
    }

    /// <summary>欄の言葉。空なら、入れるように知らせて null。</summary>
    string? WordsToFind()
    {
        var words = findBox?.Text.Trim() ?? "";
        if (words.Length > 0)
            return words;
        status("調べる言葉を入れてから押してください。");
        findBox?.Focus();
        return null;
    }

    void FindTitles()
    {
        if (WordsToFind() is { } words && SearchUrl(site, words) is { } url)
            Navigate(url);
    }

    /// <summary>名前の合う作者の候補を出す。1 人だけで名前も同じなら、すぐその人のページを開く。</summary>
    async Task FindAuthorsAsync()
    {
        if (WordsToFind() is not { } words)
            return;
        IReadOnlyList<PawchiveCreators.Entry> found = [];
        var known = false;
        // 控えにいなければ、控えを新しくしてから探し直す（取り直すのは 1 日に 1 回まで）
        foreach (var fresh in new[] { false, true })
        {
            if (PawchiveNames is null || await PawchiveNames(fresh) is not { } names)
                continue;
            known = true;
            found = await Task.Run(() => names.Search(words, AuthorChoices + 1));
            if (found.Count > 0)
                break;
        }
        if (!known)
        {
            Navigate(ArtistsUrl(words)); // 一覧がないときは、サイトの作者の一覧で探す
            return;
        }
        if (found.Count == 0)
        {
            status($"「{words}」という名前の作者は、Pawchive の作者の一覧に見つかりませんでした。");
            return;
        }
        if (found is [var only] && only.IsNamed(words))
        {
            Navigate(only.Url);
            return;
        }
        var menu = new ContextMenu { PlacementTarget = findBox, Placement = PlacementMode.Bottom, Style = (Style)items!.FindResource("DarkContextMenu"), MaxHeight = 560 };
        foreach (var one in found.Take(AuthorChoices))
            Add(one.Name.Trim(), one.Service, one.Url);
        menu.Items.Add(new Separator());
        Add(found.Count > AuthorChoices ? "ほかにもいます。サイトの作者の一覧で探す" : "サイトの作者の一覧で探す", "", ArtistsUrl(words));
        AuthorMenu = menu;
        menu.IsOpen = true;

        void Add(string text, string service, string url)
        {
            var entry = new MenuItem { Header = (text.Length > 60 ? text.Cut(60) + "…" : text).Replace("_", "__", StringComparison.Ordinal), InputGestureText = service };
            entry.Click += (_, _) => Navigate(url);
            menu.Items.Add(entry);
        }
    }

    static string ArtistsUrl(string words) => $"https://pawchive.pw/artists?q={Uri.EscapeDataString(words)}&service=&sort_by=favorited&order=desc";
}
