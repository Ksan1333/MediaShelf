using System.Text.Json;
using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>漫画の題名と作者を決める所（Wikipedia・国立国会図書館サーチ）。作品と作者の名前はすべて架空。</summary>
public sealed class SeriesLookupTests
{
    internal static string Wiki(string title, string reading, string author, string after = "") =>
        "{{Infobox animanga/Header|タイトル=" + title + "}}\n{{Infobox animanga/Manga\n| 作者 = " + author + "\n| 出版社 = 架空社\n}}\n" + after + "\n『'''" + title + "'''』（" + reading + "）は、架空の漫画。";

    internal static string Pages(params (string Title, string Text)[] pages) => JsonSerializer.Serialize(new
    {
        query = new { pages = pages.Select((p, i) => new { title = p.Title, index = i + 1, revisions = new[] { new { slots = new { main = new { content = p.Text } } } } }) },
    });

    [Fact]
    public void Article_GivesReadingAndAuthors()
    {
        var article = Assert.Single(SeriesLookup.ParseArticles(Pages(
            ("架空の海 (漫画)", Wiki("架空の海", "かくうのうみ、英: Sea", "[[架空 太郎|架空太郎]]（かくう たろう）<ref>注</ref><br />星野花子（作画）")),
            ("架空の町", "'''架空の町'''（かくうのまち）は、町。")))!); // 漫画の情報欄のない記事は使わない
        Assert.Equal(("架空の海", "かくうのうみ"), (article.Title, article.Readings[0]));
        Assert.Equal(["架空太郎", "星野花子"], article.Authors);
        Assert.Null(SeriesLookup.ParseArticles("""{"error":{"code":"maxlag"}}""")); // 混んでいる: 「見つからない」と覚えない
        Assert.Null(SeriesLookup.ParseArticles("<html>"));
        Assert.Empty(SeriesLookup.ParseArticles("""{"batchcomplete":true}""")!);
    }

    [Fact]
    public void Exact_NeedsTheWholeNameOfTheArticleItself()
    {
        IReadOnlyList<SeriesLookup.Article> Find(params (string, string)[] pages) => SeriesLookup.ParseArticles(Pages(pages))!;
        var sea = ("架空の海", Wiki("架空の海", "かくうのうみ", "架空太郎"));
        Assert.Equal("架空の海", SeriesLookup.Exact("Kakuu no Umi", Find(sea))?.Title);
        Assert.Equal("かのじょは海へ", SeriesLookup.Exact("Kanojo wa Umi e", Find(("かのじょは海へ", Wiki("かのじょは海へ", "かのじょはうみへ", "架空太郎"))))?.Title); // は・へ
        // 外伝: 本文に本編の読みが出てきても、記事の題名の読みが違えば入れない
        var side = ("外の話 架空の海外伝", Wiki("外の話 架空の海外伝", "そとのはなし かくうのうみがいでん", "星野花子") + "\n'''架空の海'''（かくうのうみ）の外伝。");
        Assert.Null(SeriesLookup.Exact("Kakuu no Umi", Find(side)));
        // 同じ読みの別の作品が 2 つ・短い名前は、自動では決めない
        Assert.Null(SeriesLookup.Exact("Kakuu no Umi", Find(sea, ("架空の膿", Wiki("架空の膿", "かくうのうみ", "星野花子")))));
        Assert.Null(SeriesLookup.Exact("K", Find(("けい", Wiki("けい", "けー", "架空太郎")))));
        Assert.Equal("架空の海", SeriesLookup.Exact("架空の海", Find(side, sea))?.Title);
    }

    [Fact]
    public void English_MatchesTheTitleOrTheFirstRomaji()
    {
        var articles = SeriesLookup.ParseEnglish("""
            {"query":{"pages":[
              {"title":"Sea of Nowhere (manga)","index":1,"extract":"Sea of Nowhere (Japanese: 架空の海, Hepburn: Kakū no Umi) is a manga. A spin-off, Hepburn: Soto no Hanashi","langlinks":[{"lang":"ja","title":"架空の海"}]},
              {"title":"No Japanese page","index":2,"extract":""}]}}
            """)!;
        var article = Assert.Single(articles);
        Assert.Equal(1, SeriesLookup.Match("Kakuu no Umi", article));
        Assert.Equal(1, SeriesLookup.Match("Sea of Nowhere", article));
        Assert.True(SeriesLookup.Match("Kakuu no Umi Anthology", article) is < 1 and var near && SeriesLookup.IsSimilar(near)); // 一部だけが同じ: 候補
        Assert.False(SeriesLookup.IsSimilar(SeriesLookup.Match("Mattaku Betsu no Hanashi", article)));
        Assert.False(SeriesLookup.IsSimilar(SeriesLookup.Match("S", article))); // 1 文字だけの名前
    }

    private static BookRecord Book(string title, string reading, double? volume, params string[] creators) =>
        new(title, reading, volume, "2026", "架空社", true, true, "https://ndlsearch.ndl.go.jp/books/1", null) { Creators = creators };

    [Fact]
    public void Books_OneTitleWithEnoughVolumes_IsSure()
    {
        BookRecord[] books =
        [
            Book("架空の海", "カクウ ノ ウミ", 1, "架空, 太郎, 1980-"), Book("架空の海 2", "カクウ ノ ウミ 2", 2, "架空, 太郎", "解説, 一郎"), Book("架空の海", "カクウ ノ ウミ", 3, "架空, 太郎"),
            Book("架空の海ファンブック", "カクウ ノ ウミ ファンブック", null, "星野, 花子"),
        ];
        var (sure, others) = SeriesLookup.FromBooks("カクウ ノ ウミ", true, books, 3);
        Assert.Equal(("架空の海", 0), (sure?.Title, others.Count));
        Assert.Equal(["架空太郎"], sure!.Authors); // 1 巻だけの名前は入れない

        Assert.Null(SeriesLookup.FromBooks("カクウ ノ ウミ", true, books, 9).Sure); // 9 巻を持っているのに 3 巻までしか出ていない: 別の作品
        var two = SeriesLookup.FromBooks("カクウ ノ ウミ", true, [.. books, Book("架空の膿", "カクウ ノ ウミ", 5, "星野, 花子")], 3);
        Assert.Null(two.Sure);
        Assert.Equal(["架空の海", "架空の膿"], two.Others.Select(o => o.Title)); // 同じ読み: 選んでもらう
    }

    [Theory]
    [InlineData("架空, 太郎", "架空太郎")]
    [InlineData("架空, 太郎, 1980-2020", "架空太郎")]
    [InlineData("架空太郎 著", "架空太郎")]
    [InlineData("ほしの", "ほしの")]
    [InlineData("架空編集部", null)]
    [InlineData("Doe, John", null)]
    public void Creator_BecomesAPlainName(string text, string? name) => Assert.Equal(name, SeriesLookup.CreatorName(text));

    [Fact]
    public void Store_RemembersAndChecksAgainOnlyWhatWasNotFound()
    {
        var folder = Directory.CreateTempSubdirectory("mediashelf-series-").FullName;
        try
        {
            var path = Path.Combine(folder, "data", "series-info.json");
            var now = DateTimeOffset.Parse("2026-12-19T12:00:00+09:00");
            var store = new SeriesInfoStore(path);
            store.Put(new("A", "Kakuu no Umi", now, SeriesInfoState.Sure, "架空の海", ["架空太郎"], []));
            store.Put(new("B", "Nashi", now, SeriesInfoState.NotFound, null, [], []));
            var again = new SeriesInfoStore(path);
            Assert.Equal(("架空の海", "架空太郎", true), (again.Get("A")!.Title, again.Get("A")!.Authors[0], again.Get("A")!.IsUsed));
            Assert.Contains("架空の海", File.ReadAllText(path)); // 人が読める形
            Assert.Equal((false, false, true, true), (SeriesLookup.IsDue(again.Get("A"), now.AddYears(1)), SeriesLookup.IsDue(again.Get("B"), now.AddDays(29)), SeriesLookup.IsDue(again.Get("B"), now.AddDays(30)), SeriesLookup.IsDue(null, now)));
            File.WriteAllText(path, "{こわれた");
            Assert.Empty(new SeriesInfoStore(path).All());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
