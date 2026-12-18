using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>新刊の検知（国立国会図書館サーチ・Wikipedia）。作品の名前はすべて架空。</summary>
public sealed class NewReleasesTests
{
    [Theory]
    [InlineData("Hoshizora no Sokuryoushi", "ホシゾラ ノ ソクリョウシ")]
    [InlineData("Kissaten_de_Matteru", "キッサテン デ マッテル")]
    [InlineData("Tonari no Kanojo wa Shinpai-shou", "トナリ ノ カノジョ ワ シンパイ ショウ")]
    [InlineData("Ōsama Gēmu", "オウサマ ゲエム")]
    [InlineData("Kyou mo Ryokou", "キョウ モ リョコウ")]
    [InlineData("Matcha to Ojisan", "マッチャ ト オジサン")]
    [InlineData("Hon'ya no Neko", "ホン ヤ ノ ネコ")]
    public void Romaji_BecomesKatakana(string romaji, string katakana) => Assert.Equal(katakana, NewReleases.ToKatakana(romaji));

    [Theory]
    [InlineData("Quest Exchange")]   // q・x はローマ字にない
    [InlineData("Frieze")]           // fr は続かない
    [InlineData("")]
    public void NotRomaji_IsNull(string text) => Assert.Null(NewReleases.ToKatakana(text));

    [Fact]
    public void Readings_CompareWithoutSpacesAndLongVowels()
    {
        Assert.Equal(NewReleases.FoldReading("ホシゾラ ノ ソクリョウシ"), NewReleases.FoldReading("ホシゾラノソクリョシ"));
        Assert.Equal(NewReleases.FoldReading("オウサマ ゲエム"), NewReleases.FoldReading("オウサマ・ゲーム"));
        Assert.Equal(NewReleases.FoldReading("ホン ヤ ヲ"), NewReleases.FoldReading("ほんや お"));
    }

    [Theory]
    [InlineData("巻116", 116.0)]
    [InlineData("11", 11.0)]
    [InlineData("第3巻", 3.0)]
    [InlineData("１２", 12.0)]
    [InlineData("上", null)]
    [InlineData("FINAL", null)]
    [InlineData("Vol. 3", null)]
    [InlineData(null, null)]
    public void VolumeNumbers(string? text, double? number) => Assert.Equal(number, NewReleases.VolumeNumber(text));

    [Theory]
    [InlineData("2026.7", "2026-07")]
    [InlineData("2026-12-11", "2026-12-11")]
    [InlineData("[2026]", "2026")]
    [InlineData("２０２２．０８", "2022-08")]
    [InlineData("〔２０１３．１２〕", "2013-12")]
    [InlineData("不明", null)]
    public void IssuedDates(string text, string? issued) => Assert.Equal(issued, NewReleases.IssuedOf(text));

    private const string Rss = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcndl="http://ndl.go.jp/dcndl/terms/" xmlns:dcterms="http://purl.org/dc/terms/"
             xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" version="2.0"><channel>
          <item><title>星空の測量士</title><link>https://ndlsearch.ndl.go.jp/books/R1</link><category>図書</category><category>紙</category>
            <dc:title>星空の測量士</dc:title><dcndl:titleTranscription>ホシゾラ ノ ソクリョウシ</dcndl:titleTranscription><dcndl:volume>3</dcndl:volume>
            <dc:publisher>架空書房</dc:publisher><dcndl:publicationPlace>JP</dcndl:publicationPlace><dcterms:issued>2025.11</dcterms:issued>
            <dc:identifier xsi:type="dcndl:ISBN">978-4-00-000003-0</dc:identifier></item>
          <item><title>星空の測量士</title><link>https://ndlsearch.ndl.go.jp/books/R2</link><category>図書</category>
            <dc:title>星空の測量士</dc:title><dcndl:titleTranscription>ホシゾラノソクリョウシ004</dcndl:titleTranscription><dcndl:volume>巻4</dcndl:volume>
            <dc:publisher>架空書房</dc:publisher><dcterms:issued>2027-01-09</dcterms:issued></item>
          <item><title>星空の測量士</title><link>https://ndlsearch.ndl.go.jp/books/R2b</link><category>図書</category>
            <dc:title>星空の測量士</dc:title><dcndl:titleTranscription>ホシゾラ ノ ソクリョウシ</dcndl:titleTranscription><dcndl:volume>4</dcndl:volume>
            <dc:publisher>架空書房</dc:publisher><dcndl:publicationPlace>JP</dcndl:publicationPlace><dcterms:issued>2027.1</dcterms:issued></item>
          <item><title>星空の測量士 : 公式ファンブック</title><link>https://ndlsearch.ndl.go.jp/books/R3</link><category>図書</category>
            <dc:title>星空の測量士 : 公式ファンブック</dc:title><dcndl:titleTranscription>ホシゾラ ノ ソクリョウシ : コウシキ ファン ブック</dcndl:titleTranscription>
            <dc:publisher>架空書房</dc:publisher><dcndl:publicationPlace>JP</dcndl:publicationPlace><dcterms:issued>2026.3</dcterms:issued></item>
          <item><title>星空の測量士</title><link>https://ndlsearch.ndl.go.jp/books/R4</link><category>映像資料</category>
            <dc:title>星空の測量士</dc:title><dcndl:titleTranscription>ホシゾラ ノ ソクリョウシ</dcndl:titleTranscription><dcndl:volume>9</dcndl:volume>
            <dc:publisher>架空ビデオ</dc:publisher><dcterms:issued>2026.5</dcterms:issued></item>
          <item><title>Hoshizora no sokuryoushi.</title><link>https://ndlsearch.ndl.go.jp/books/R5</link><category>図書</category>
            <dc:title>Hoshizora no sokuryoushi.</dc:title><dcndl:titleTranscription>ホシゾラ ノ ソクリョウシ</dcndl:titleTranscription><dcndl:volume>8</dcndl:volume>
            <dc:publisher>Fictional Press</dc:publisher><dcndl:publicationPlace>US</dcndl:publicationPlace><dcterms:issued>[2026]</dcterms:issued></item>
          <item><title>星空の測量士 超合本版（１）</title><link>https://ndlsearch.ndl.go.jp/books/R6</link><category>図書</category>
            <dc:title>星空の測量士 超合本版（１）</dc:title><dcndl:titleTranscription>ホシゾラノソクリョウシチョウガッポンバン001</dcndl:titleTranscription>
            <dc:publisher>架空書房</dc:publisher><dcterms:issued>2026-06-09</dcterms:issued></item>
          <item><title>測量の歴史</title><link>https://ndlsearch.ndl.go.jp/books/R7</link><category>図書</category>
            <dc:title>測量の歴史</dc:title><dcndl:titleTranscription>ソクリョウ ノ レキシ</dcndl:titleTranscription><dcndl:volume>2</dcndl:volume>
            <dc:publisher>架空書房</dc:publisher><dcndl:publicationPlace>JP</dcndl:publicationPlace><dcterms:issued>2026.2</dcterms:issued></item>
        </channel></rss>
        """;

    [Fact]
    public void Ndl_ReadsBooks()
    {
        var books = NewReleases.ParseNdl(Rss);
        Assert.Equal(8, books.Count);
        var first = books[0];
        Assert.Equal(("星空の測量士", 3.0, "2025-11", "978-4-00-000003-0", true, true), (first.Title, first.Volume!.Value, first.Issued, first.Isbn, first.IsBook, first.Domestic));
        Assert.False(books[4].IsBook);
        Assert.False(books[5].Domestic);
        Assert.True(books[1].Domestic);   // 出版地がなくても、日本語の出版社なら国内
    }

    [Fact]
    public void Match_ByReading_KeepsOnlyTheNumberedDomesticBooksOfThatTitle()
    {
        var found = NewReleases.Match(NewReleases.ToKatakana("Hoshizora_no_Sokuryoushi")!, isReading: true, NewReleases.ParseNdl(Rss));
        Assert.NotNull(found);
        Assert.Equal("星空の測量士", found.Value.Title);
        Assert.Equal([3.0, 4.0], found.Value.Volumes.Select(v => v.Volume));
        Assert.Equal("2027-01-09", found.Value.Volumes[1].Issued);   // 同じ巻は、日付の細かいほう
    }

    [Fact]
    public void Match_ByJapaneseTitle()
    {
        var found = NewReleases.Match("星空の測量士", isReading: false, NewReleases.ParseNdl(Rss));
        Assert.Equal([3.0, 4.0], found!.Value.Volumes.Select(v => v.Volume));
        Assert.Null(NewReleases.Match("ほかの作品", isReading: false, NewReleases.ParseNdl(Rss)));
    }

    [Fact]
    public void Wikipedia_GivesJapaneseTitlesInSearchOrder()
    {
        const string json = """
            {"query":{"pages":[
              {"title":"Starry Surveyor (TV series)","index":2,"langlinks":[{"lang":"ja","title":"星空の測量士 (アニメ)"}]},
              {"title":"List of Starry Surveyor chapters","index":3},
              {"title":"Starry Surveyor","index":1,"langlinks":[{"lang":"ja","title":"星空の測量士 (漫画)"}]},
              {"title":"Starry Surveyor characters","index":4,"langlinks":[{"lang":"ja","title":"星空の測量士の登場人物"}]}
            ]}}
            """;
        Assert.Equal(["星空の測量士"], NewReleases.ParseWikipedia(json));
        Assert.Empty(NewReleases.ParseWikipedia("{}"));
        Assert.Empty(NewReleases.ParseWikipedia("<html>混み合っています</html>"));
    }

    [Theory]
    [InlineData("Hoshizora_no_Sokuryoushi", "Hoshizora no Sokuryoushi")]
    [InlineData("[Kakuu Taro] Hoshizora no Sokuryoushi (JP)", "Hoshizora no Sokuryoushi")]
    [InlineData("[raw]", null)]
    public void SearchNames(string baseTitle, string? name) => Assert.Equal(name, NewReleases.SearchName(baseTitle));

    [Fact]
    public void Due_AfterAWeek_OrAMonthWhenNotFound()
    {
        var now = DateTimeOffset.Parse("2026-12-18T12:00:00+09:00");
        Assert.True(NewReleases.IsDue(null, now));
        Assert.False(NewReleases.IsDue(new SeriesCheck("k", "q", now.AddDays(-6), "星空の測量士", []), now));
        Assert.True(NewReleases.IsDue(new SeriesCheck("k", "q", now.AddDays(-7), "星空の測量士", []), now));
        Assert.False(NewReleases.IsDue(new SeriesCheck("k", "q", now.AddDays(-20), null, []), now));
    }

    [Fact]
    public void Store_KeepsChecksAcrossRestarts()
    {
        var dir = Directory.CreateTempSubdirectory("msnr-");
        try
        {
            var path = Path.Combine(dir.FullName, "new-releases.json");
            var at = DateTimeOffset.Parse("2026-12-18T12:00:00+09:00");
            new NewReleaseStore(path).Put(new SeriesCheck("hoshizora", "ホシゾラ", at, "星空の測量士", [new ReleaseVolume(4, "星空の測量士", "2027-01-09", "https://ndlsearch.ndl.go.jp/books/R2", null)]));
            var again = new NewReleaseStore(path).Get("hoshizora");
            Assert.Equal(("星空の測量士", 4.0, at), (again!.Title, again.Volumes[0].Volume, again.CheckedAt));
            File.WriteAllText(path, "{壊れた");
            Assert.Empty(new NewReleaseStore(path).All());
        }
        finally { dir.Delete(true); }
    }
}
