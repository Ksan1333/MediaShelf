using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// サイトの中を、言葉とジャンルで探す段と窓（2027-01-01 ユーザー希望「全てのサイトで文字での検索ができるようにし、ジャンルがあるサイトでは、そのジャンルを複数選択して検索できるように」）。
/// 言葉・ジャンルはすべて架空で、外のサイトにはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class SiteSearchTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>段 1 つと、そこで開いたページ・出した文・覚えたもの。</summary>
    private sealed class Row
    {
        public List<string> Opened { get; } = [];
        public string Said { get; private set; } = "";
        public string? Recent { get; set; }
        public string Address { get; set; } = "";
        public SiteSearchBar Bar { get; }

        public Row(string source, SiteGenreBook? book = null) => Bar = new SiteSearchBar(source, Sources.DisplayName(source))
        {
            Open = url => { Opened.Add(url); Address = url; Bar!.Follow(url); }, Status = text => Said = text, Address = () => Address, Book = () => book,
            ReadRecent = () => Recent, KeepRecent = text => Recent = text,
        };

        public void Press(string name) => Click(Bar.Children.OfType<Chip>().Single(c => c.Text == name));
    }

    private static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static string[] Texts(IEnumerable<Chip> chips) => [.. chips.Select(c => c.Text)];

    private static T[] Find<T>(DependencyObject parent) where T : DependencyObject =>
        [.. LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>().SelectMany(c => c is T t ? Find<T>(c).Prepend(t) : Find<T>(c))];

    /// <summary>窓の札・ボタンを押す。</summary>
    private static void Press(SiteGenreDialog dialog, string name) => Click(Find<ButtonBase>(dialog.Content).First(b => (b as Chip)?.Text == name || b.Content as string == name));

    private static void Type(SiteGenreDialog dialog, string words, string button)
    {
        dialog.Box.Text = words;
        Press(dialog, button);
    }

    private static string Unescaped(string url) => Uri.UnescapeDataString(url);

    [Fact]
    public void TheBar_OpensTheSiteOnce_WhenAsked() => UiThread.Run(() =>
    {
        var row = new Row(Sources.Dlsite);
        Assert.Equal(["ジャンル", "すべて含む"], Texts(row.Bar.Chips));
        row.Press("探す");
        Assert.Empty(row.Opened); // 何も入っていない: 開かずに知らせる
        Assert.Contains("探す言葉を入れるか、ジャンルを選んで", row.Said);

        row.Bar.Words.Text = " 海の 物語 ";
        row.Bar.PickAny(true); // 替えただけでは開かない
        Assert.Empty(row.Opened);
        Assert.Equal(["ジャンル", "どれか含む"], Texts(row.Bar.Chips));
        row.Press("探す");
        Assert.Equal("https://www.dlsite.com/home/fsr/=/language/jp/keyword/海の+物語/", Unescaped(Assert.Single(row.Opened)));
        row.Bar.Find("山"); // URL の欄に入れた言葉
        Assert.Equal(("山", 2), (row.Bar.Words.Text, row.Opened.Count));
        return Task.CompletedTask;
    });

    [Fact]
    public void WhatASiteDoesNotHave_StaysInPlace_ButDim() => UiThread.Run(() =>
    {
        foreach (var source in new[] { Sources.Dlsite, Sources.Booth, Sources.Pixiv, Sources.X, Sources.Misskey, Sources.YouTube })
        {
            var chips = new Row(source).Bar.Chips;
            var shape = SiteQueries.ShapeOf(source)!;
            Assert.Equal((shape.HasGenres, shape.PicksAny), (chips[0].IsEnabled, chips[1].IsEnabled));
            Assert.All(chips, c => Assert.Equal(c.IsEnabled ? 1 : 0.4, c.Opacity));
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void TheBar_ShowsTheConditionsOfThePage() => UiThread.Run(() =>
    {
        var row = new Row(Sources.Booth);
        row.Bar.Follow("https://booth.pm/ja/browse/%E3%83%9C%E3%82%A4%E3%82%B9?q=%E6%B5%B7&tags%5B%5D=%E9%9B%A8");
        Assert.Equal("海", row.Bar.Words.Text);
        Assert.Equal("タグ・種類 2", row.Bar.Chips[0].Text);
        Assert.Equal("雨・ボイス", row.Bar.Chips[0].ToolTip);
        Assert.True(row.Bar.Chips[0].IsOn);
        row.Bar.Follow("https://booth.pm/ja/items/1234567"); // 商品のページへ移っても、入れてあるものは残る
        Assert.Equal(("海", "タグ・種類 2"), (row.Bar.Words.Text, row.Bar.Chips[0].Text));
        row.Bar.Follow("https://booth.pm/ja/items"); // 条件のない一覧
        Assert.Equal(("", "タグ・種類"), (row.Bar.Words.Text, row.Bar.Chips[0].Text));
        return Task.CompletedTask;
    });

    [Fact]
    public void Pixiv_KeepsTagsApartFromWords_AfterItsOwnSearch() => UiThread.Run(() =>
    {
        var row = new Row(Sources.Pixiv);
        row.Bar.Words.Text = "海";
        row.Bar.Ask = dialog =>
        {
            Assert.Equal("海", dialog.Query.Words);
            Type(dialog, "雨 傘", "足す"); // pixiv のタグは空白で区切る
            Type(dialog, "漫画", "除く");
            Assert.Equal(["雨", "傘", "除く：漫画"], Texts(dialog.Chips.Chosen));
            Type(dialog, "傘", "除く"); // 含むほうから外れる
            Assert.Equal(["雨", "除く：漫画", "除く：傘"], Texts(dialog.Chips.Chosen));
            Click(dialog.Chips.Chosen[2]);
            return dialog.Query;
        };
        row.Bar.Choose();
        Assert.Equal("https://www.pixiv.net/tags/海 雨 -漫画/artworks", Unescaped(Assert.Single(row.Opened)));
        Assert.Equal(("海", "タグ 2"), (row.Bar.Words.Text, row.Bar.Chips[0].Text));
        row.Bar.Follow(row.Opened[0] + "?order=date"); // サイトで並び順を替えても、分け方はそのまま
        Assert.Equal(("海", "タグ 2"), (row.Bar.Words.Text, row.Bar.Chips[0].Text));
        row.Bar.Follow("https://www.pixiv.net/tags/%E6%98%9F%20%E7%A9%BA/artworks"); // サイトの中で、別の検索をした
        Assert.Equal(("星 空", "タグ"), (row.Bar.Words.Text, row.Bar.Chips[0].Text));
        return Task.CompletedTask;
    });

    /// <summary>売り場の「ジャンルで探す」のページ（架空）。</summary>
    private static string GenrePage(string extra = "") => "<h2 class=\"versatility_linklist_title\">架空の見せ場</h2><ul class=\"versatility_linklist\">"
        + string.Concat(Enumerable.Range(0, 40).Select(i => $"<li><a href=\"/home/works/genre/=/genre/{100 + i}\">架空{i}<span>({i})</span></a></li>")) + "</ul>"
        + $"<h2 class=\"versatility_linklist_title\">架空の場面</h2><ul class=\"versatility_linklist\"><li><a href=\"/home/works/genre/=/genre/900\">海辺{extra}<span>(1,200)</span></a></li></ul>";

    private sealed class FakeShop(Func<string> page) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(Answer) { Content = new StringContent(page()) });
        }
    }

    [Fact]
    public void Dlsite_PicksGenresFromTheList_AndRemembersThem() => UiThread.Run(async () =>
    {
        var shop = new FakeShop(() => GenrePage());
        var book = new SiteGenreBook(_temp.Combine("collect"), () => new ShopReader(new HttpClient(shop), gap: TimeSpan.Zero), () => false);
        var row = new Row(Sources.Dlsite, book) { Address = "https://play.dlsite.com/" };
        SiteGenreDialog? shown = null;
        row.Bar.Ask = dialog => { shown = dialog; return null; };
        row.Bar.Choose(); // やめたときは、何も開かない
        Assert.Empty(row.Opened);
        await shown!.LoadAsync();
        Assert.Equal(["https://www.dlsite.com/home/genre/list"], shop.Asked);
        Assert.Equal(41, shown.Chips.List.Count);

        shown.Filter.Text = "海";
        Assert.Equal(["海辺"], Texts(shown.Chips.List));
        Click(shown.Chips.List[0]);
        shown.Filter.Text = "";
        Press(shown, "架空7");
        Press(shown, "架空8");
        Press(shown, "架空8"); // もう一度押すと外れる
        Press(shown, "どれか含む");
        Assert.Equal(["海辺", "架空7"], Texts(shown.Chips.Chosen));
        Assert.Equal(["海辺", "架空7"], Texts(shown.Chips.List.Where(c => c.IsOn).OrderByDescending(c => c.Text)));

        row.Bar.Words.Text = "夏";
        row.Bar.Ask = _ => shown.Query with { Words = "夏" };
        row.Bar.Choose();
        Assert.Equal("https://www.dlsite.com/home/fsr/=/language/jp/keyword/夏/genre_and_or/or/genre[0]/900/genre[1]/107/", Unescaped(Assert.Single(row.Opened)));
        Assert.Equal(["900", "107"], RecentGenre.Read(row.Recent).Select(g => g.Id));

        // 次に開いたとき: 控えから出し、サイトは読まない。前に選んだものが「最近選んだもの」に出る
        row.Bar.Ask = dialog => { shown = dialog; return null; };
        row.Bar.Choose();
        await shown.LoadAsync();
        Assert.Single(shop.Asked);
        Assert.Equal(41, shown.Chips.List.Count);
        Assert.Equal(["海辺", "架空7"], Texts(shown.Chips.Chosen));
        Assert.Equal(2, shown.Chips.Recent.Count);
        Assert.All(shown.Chips.Recent, c => Assert.True(c.IsOn));
        Press(shown, "消す");
        Assert.Empty(shown.Chips.Recent);
        Assert.Null(row.Recent);
    });

    /// <summary>サイトの画面で選んだジャンルは、URL に番号しかないので、控えの一覧から名前を引く。</summary>
    [Fact]
    public void Dlsite_NamesTheNumbersFromTheKeptList() => UiThread.Run(async () =>
    {
        var genres = new SiteGenres(_temp.Combine("collect", "cache"));
        Assert.True(genres.Save(Sources.Dlsite, "home", SiteGenres.Read(Sources.Dlsite, GenrePage())));
        var row = new Row(Sources.Dlsite, new SiteGenreBook(_temp.Combine("collect"), () => null, () => false)) { Address = "https://www.dlsite.com/home/" };
        row.Bar.Follow("https://www.dlsite.com/home/fsr/=/language/jp/genre_and_or/and/genre%5B0%5D/900/genre%5B1%5D/777/");
        await CollectWindow.WaitAsync(() => row.Bar.Chips[0].ToolTip is "海辺・777", "ジャンルの名前");
        Assert.Equal("ジャンル 2", row.Bar.Chips[0].Text);
    });

    [Fact]
    public void AListThatCannotBeRead_IsExplained_AndTheOldOneIsKept() => UiThread.Run(async () =>
    {
        var shop = new FakeShop(() => GenrePage()) { Answer = HttpStatusCode.Forbidden };
        var reader = new ShopReader(new HttpClient(shop), gap: TimeSpan.Zero);
        var row = new Row(Sources.Dlsite, new SiteGenreBook(_temp.Combine("collect"), () => reader, () => true));
        SiteGenreDialog? shown = null;
        row.Bar.Ask = dialog => { shown = dialog; return null; };
        row.Bar.Choose();
        await shown!.LoadAsync();
        Assert.Equal(["https://www.dlsite.com/maniax/genre/list"], shop.Asked); // 「R-18 の店・品も見る」がオンなら、R-18 の売り場の一覧
        Assert.Contains(Find<TextBlock>(shown.Content), t => t.Text.StartsWith("一覧を読めませんでした", StringComparison.Ordinal) && t.Visibility == Visibility.Visible);
        await shown.LoadAsync();
        Assert.Single(shop.Asked); // 断られた店は休ませ、続けて聞かない
    });

    /// <summary>「R-18 の店・品も見る」がオフの間は、R-18 の売り場で選んだジャンルを「最近選んだもの」に出さない。</summary>
    [Fact]
    public void RecentGenres_FromTheAdultFloor_AreHiddenWhenItIsOff() => UiThread.Run(() =>
    {
        var recent = RecentGenre.Write([new("1", "架空の甲", IsAdult: true), new("2", "架空の乙")]);
        foreach (var adult in new[] { false, true })
        {
            var row = new Row(Sources.Dlsite, new SiteGenreBook(_temp.Combine("collect"), () => null, () => adult)) { Recent = recent };
            row.Bar.Ask = dialog =>
            {
                Assert.Equal(adult ? ["架空の甲", "架空の乙"] : ["架空の乙"], Texts(dialog.Chips.Recent));
                Click(dialog.Chips.Recent[^1]);
                return dialog.Query;
            };
            row.Bar.Choose();
            Assert.Contains(adult ? "/maniax/fsr/" : "/home/fsr/", Assert.Single(row.Opened));
            Assert.Equal(adult, RecentGenre.Read(row.Recent).Single(g => g.Id == "2").IsAdult); // 選んだ売り場で覚え直す
            Assert.Contains(RecentGenre.Read(row.Recent), g => g.Id == "1"); // 隠したものも、消さない
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void Booth_TakesTypedTags_AndOneKind() => UiThread.Run(async () =>
    {
        var kinds = "<div class=\"container categories\"><nav>" + string.Concat(Enumerable.Range(0, 30).Select(i => $"<a href=\"https://booth.pm/ja/browse/%E6%9E%B6%E7%A9%BA{i}?sort=new\">架空{i}(1,{i:000})</a>")) + "</nav></div>";
        var book = new SiteGenreBook(_temp.Combine("collect"), () => new ShopReader(new HttpClient(new FakeShop(() => kinds)), gap: TimeSpan.Zero), () => false);
        var row = new Row(Sources.Booth, book);
        SiteGenreDialog? shown = null;
        row.Bar.Ask = dialog => { shown = dialog; return null; };
        row.Bar.Choose();
        await shown!.LoadAsync();
        Assert.Equal(30, shown.Chips.List.Count);
        Type(shown, "雨の 音", "足す"); // BOOTH のタグには空白も入る
        Press(shown, "架空3");
        Press(shown, "架空4"); // 種類は 1 つだけ
        Assert.Equal(["雨の 音", "種類：架空4"], Texts(shown.Chips.Chosen));
        Assert.Equal(["架空4"], Texts(shown.Chips.List.Where(c => c.IsOn)));
        row.Bar.Ask = _ => shown.Query;
        row.Bar.Choose();
        Assert.Equal("https://booth.pm/ja/browse/架空4?tags[]=雨の 音", Unescaped(Assert.Single(row.Opened)));
        Assert.Equal("タグ・種類 2", row.Bar.Chips[0].Text);
    });

    /// <summary>集めるの画面では、検索の形が分かっているサイトの全部に、同じ段が同じ場所に出る。上の URL の欄に言葉を入れたときも、同じ検索になる。</summary>
    [Fact]
    public void EverySiteWithASearch_HasTheBar_AndTheAddressBoxUsesIt() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true);
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            foreach (var (tab, source, url) in new[]
            {
                ("pixiv", Sources.Pixiv, "https://www.pixiv.net/tags/架空 の言葉/artworks"), ("X", Sources.X, "https://x.com/search?q=架空 の言葉"),
                ("Misskey", Sources.Misskey, "https://misskey.io/search?q=架空 の言葉"), ("DLsite", Sources.Dlsite, "https://www.dlsite.com/home/fsr/=/language/jp/keyword/架空+の言葉/"),
                ("BOOTH", Sources.Booth, "https://booth.pm/ja/search/架空 の言葉"),
            })
            {
                collect.View.SelectTab(tab);
                var page = (SitePage)collect.Created[tab];
                Assert.NotNull(page.Search);
                await CollectWindow.WaitAsync(() => collect.Opened(source).Count > 0, $"{tab} の最初のページ");
                await CollectWindow.WaitAsync(() => page.Search.IsVisible, $"{tab} の探す段");
                Assert.True(collect.View.OpenTyped("架空 の言葉"));
                await CollectWindow.WaitAsync(() => collect.Opened(source).Select(Unescaped).Contains(url), $"{tab} の検索");
                Assert.Equal("架空 の言葉", page.Search.Words.Text);
            }
            foreach (var tab in new[] { "hitomi.la", "ASMR Online" }) // 今までの検索・絞り込みのまま
            {
                collect.View.SelectTab(tab);
                Assert.Null(((SitePage)collect.Created[tab]).Search);
            }

            // YouTube は、言葉なら既定のブラウザーで探し、動画の ID なら保存する
            collect.View.SelectTab("YouTube");
            var panel = (PlaylistPanel)collect.Created["YouTube"];
            var outside = new List<string>();
            panel.OpenOutside = outside.Add;
            Assert.True(collect.View.OpenTyped("programming"));
            Assert.Equal(["https://www.youtube.com/results?search_query=programming"], outside);
            Assert.Empty(collect.Downloads.Jobs);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
