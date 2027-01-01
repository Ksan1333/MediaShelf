using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>同人誌・CG 集を DLsite の題名で探すときの、探す所と決め方（docs/design/features/doujin-info.md）。品はすべて架空。</summary>
public class DlsiteBooksTests
{
    private static readonly string[] Circle = ["架空サークル"], Nobody = [];

    private static DlsiteCandidate Work(int n, string title, string maker = "架空サークル", params string[] people) => new($"RJ0100000{n}", title, maker, people.Length > 0 ? people : null);

    private static (string? Sure, string Others) Choose(string title, string[] people, params DlsiteCandidate[] found)
    {
        var (sure, others) = DlsiteBooks.Choose(title, people, DlsiteBooks.Rank(title, people, found));
        return (sure?.Work.Id, string.Join(' ', others.Select(o => o.Work.Id[^1])));
    }

    [Fact]
    public void SameTitleAndCircle_IsSure()
    {
        Assert.Equal(("RJ01000001", ""), Choose("架空の海の物語", Circle, Work(1, "架空の海の物語！"), Work(2, "架空の海の物語", "別の架空サークル")));
        // 作家の名前でも、短い題名でもよい
        Assert.Equal(("RJ01000001", ""), Choose("海", ["架空 作者"], Work(1, "海", "別の名前のサークル", "架空作者")));
        // 同じサークルの同じ題名が 2 つあれば、決めない
        Assert.Equal((null, "1 2"), Choose("架空の海の物語", Circle, Work(1, "架空の海の物語"), Work(2, "架空の海の物語")));
    }

    [Fact]
    public void SameTitle_WithoutAKnownPerson_IsSureOnlyWhenLongAndAlone()
    {
        Assert.Equal(("RJ01000001", ""), Choose("架空の海の長い物語", Nobody, Work(1, "架空の海の長い物語")));
        Assert.Equal((null, "1"), Choose("架空の海の物語", Nobody, Work(1, "架空の海の物語"))); // 7 文字
        Assert.Equal((null, "1 2"), Choose("架空の海の長い物語", Nobody, Work(1, "架空の海の長い物語"), Work(2, "架空の海の長い物語", "別の架空サークル")));
    }

    /// <summary>保存したサイトの付けた英字の名前は、店の日本語の名前と比べられないだけなので、違う人とはみなさない。比べられる名前は比べる。</summary>
    [Theory]
    [InlineData("架空の海の長い物語", "架空サークル", "架空 波子", true)] // 漢字の作家とは比べられない
    [InlineData("架空の海の長い物語", "架空サークル", null, true)] // サークルは作家ではないので、違って当たり前
    [InlineData("架空の海の長い物語", "架空サークル", "ほしのかくう", true)] // 読みが同じ
    [InlineData("架空の海の長い物語", "架空サークル", "カクーホシノ", true)] // 姓と名の順と、伸ばす音
    [InlineData("架空の海の長い物語", "架空サークル", "まったくべつのひと", false)]
    [InlineData("架空の海の長い物語", "架空サークル", "Hoshino Kakuu", true)]
    [InlineData("架空の海の長い物語", "架空サークル", "Betsujin", false)]
    [InlineData("架空の海の物語", "架空サークル", "架空 波子", false)] // 7 文字
    public void ARomanizedName_IsComparedOnlyWhereItCanBe(string title, string maker, string? author, bool isSure)
    {
        var work = Work(1, title, maker, author is null ? [] : [author]);
        var (sure, others) = DlsiteBooks.Choose(title, [], DlsiteBooks.Rank(title, [], [work]), ["kakuu hoshino"]);
        Assert.Equal((isSure, isSure ? 0 : 1), (sure is not null, others.Count));
        // 同じ題名の品がいくつもあれば、決めない
        Assert.Null(DlsiteBooks.Choose(title, [], DlsiteBooks.Rank(title, [], [work, Work(2, title, "別の架空サークル")]), ["kakuu hoshino"]).Sure);
    }

    [Theory]
    [InlineData("かくう", "かくう波子", true)]
    [InlineData("かくう波子", "かくう", true)]
    [InlineData("波子", "かくう波子", false)] // 後ろだけ同じ
    [InlineData("か", "かくう波子", false)]
    public void TheSameAuthor_MayBeWrittenInPart(string own, string author, bool isSure)
    {
        Assert.Equal(isSure, Choose("架空の海の長い物語", [own], Work(1, "架空の海の長い物語", "架空サークル", author)).Sure is not null);
        Assert.Null(Choose("架空の海の物語", [own], Work(1, "架空の海の物語", "架空サークル", author)).Sure); // 短い題名
        Assert.Null(Choose("架空の海の長い物語", [own], Work(1, "架空の海の長い物語", author)).Sure); // サークルの名前は、一部が同じでも別のサークルがある
    }

    /// <summary>店に 1 作目しか見つからなくても、続きの本には入れない。</summary>
    [Fact]
    public void ALaterBook_IsNeverTheFirstOne() =>
        Assert.Equal((null, "1"), Choose("架空の海の長い物語2", Circle, Work(1, "架空の海の長い物語")));

    [Fact]
    public void AnotherCircleOrAnotherPart_IsNeverSure()
    {
        Assert.Equal((null, "1"), Choose("架空の海の長い物語", Circle, Work(1, "架空の海の長い物語", "別の架空サークル")));
        Assert.Equal((null, "1"), Choose("架空の海の長い物語(上)", Circle, Work(1, "架空の海の長い物語(下)")));
        Assert.Equal((null, "1"), Choose("架空の海の長い物語", Circle, Work(1, "架空の海の長い物語【総集編】"))); // かっこの中を外して、初めて同じになる
        Assert.Equal(("RJ01000002", ""), Choose("架空の海の長い物語 (2)", Circle, Work(1, "架空の海の長い物語"), Work(2, "架空の海の長い物語2")));
    }

    [Fact]
    public void SimilarTitles_AreOfferedOnly()
    {
        // 似かたは 0.8 から。サークルが同じなら 0.6 から
        var far = Work(1, "架空の海の物語と朝の歌", "別の架空サークル");
        var score = DlsiteLookup.Score("架空の海の物語と夜の風", far.Title);
        Assert.InRange(score, DlsiteBooks.SimilarBySamePerson, DlsiteBooks.Similar - 0.01);
        Assert.Equal((null, ""), Choose("架空の海の物語と夜の風", Circle, far));
        Assert.Equal((null, "2"), Choose("架空の海の物語と夜の風", Circle, far, far with { Id = "RJ01000002", Maker = "架空サークル" }));
        Assert.Equal((null, ""), Choose("架空の海の物語", Circle, Work(1, "まったく違う題名")));
        Assert.Equal(6, DlsiteBooks.Choose("架空の海の長い物語", Nobody, DlsiteBooks.Rank("架空の海の長い物語", Nobody, Enumerable.Range(1, 9).Select(n => Work(n, "架空の海の長い物語")))).Others.Count);
    }

    [Theory]
    [InlineData(BookAge.General, true, "home")]
    [InlineData(BookAge.General, false, "home")]
    [InlineData(BookAge.Unknown, true, "maniax")] // 全年齢の品も、maniax の検索に入る
    [InlineData(BookAge.Unknown, false, "home")]
    [InlineData(BookAge.Adult, true, "maniax")]
    [InlineData(BookAge.Adult, false, null)] // 題名を送らない
    public void Floor_FollowsTheAge(BookAge age, bool adult, string? floor) => Assert.Equal(floor, DlsiteBooks.FloorOf(age, adult));

    [Fact]
    public void SearchPage_LooksForComicsAndIllustrationsAtOnce()
    {
        var page = DlsiteBooks.SearchPage("架空の海 物語(上)", "home");
        Assert.Equal("https://www.dlsite.com/home/fsr/=/language/jp/keyword/架空の海+物語/work_type_category[0]/comic/work_type_category[1]/illust/", Uri.UnescapeDataString(page.Url));
        Assert.DoesNotContain("%20", page.Url, StringComparison.Ordinal); // DLsite は断る
        Assert.Equal((Shops.Dlsite, false, true), (page.Shop, page.Adult, DlsiteBooks.SearchPage("架空", "maniax").Adult));
    }

    [Fact]
    public void AuthorsAreRead_FromTheResultsAndTheWork()
    {
        const string html = """
            <li data-component="search-result-item" data-list_item_product_id="RJ01000001">
            <a class="search-result-title-link" href="https://www.dlsite.com/home/work/=/product_id/RJ01000001.html" title="架空の海の物語">x</a>
            <dd class="maker_name"><a href="https://www.dlsite.com/home/circle/profile/=/maker_id/RG00001.html">架空サークル</a>
            <a href="https://www.dlsite.com/home/fsr/=/keyword_creater/%22x%22">架空 作者</a></dd></li>
            <li data-component="search-result-item" data-list_item_product_id="RJ01000002">
            <a class="search-result-title-link" href="https://www.dlsite.com/home/work/=/product_id/RJ01000002.html" title="架空の森の物語">x</a></li>
            """;
        var found = Shops.DlsiteWorksOn(html);
        Assert.Equal(["架空 作者"], found[0].People!);
        Assert.Null(found[1].People);

        static DlsiteWork Read(string creators) => Dlsite.ParseProduct($$"""[{"workno":"RJ01000001","work_name":"x","creaters":{{creators}}}]""", "RJ01000001")!;
        Assert.Equal(["架空作者"], Read("""{"created_by":[{"name":"架空作者"}],"illust_by":[{"name":"架空絵師"}]}""").Authors!);
        Assert.Equal(["架空絵師"], Read("""{"illust_by":[{"name":"架空絵師"}]}""").Authors!);
        Assert.Empty(Read("[]").Authors!);
    }

    /// <summary>作家の項目がない、前の dlsite-info.json も読める。</summary>
    [Fact]
    public void OldRecordsWithoutAuthors_AreStillRead()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var work = new DlsiteWork("RJ01000001", "架空の音声", "home", null, "架空サークル", "RJ01000001", 0, null);
            new DlsiteInfoStore(path).Put(new("RJ01000001", "架空の音声", DateTimeOffset.Now, DlsiteInfoState.Sure, work, [new("RJ01000002", "似た架空の音声", "架空サークル")]));
            var old = File.ReadAllText(path);
            File.WriteAllText(path, System.Text.RegularExpressions.Regex.Replace(old, @",?\s*""(?:Authors|People)"":\s*null", ""));
            Assert.DoesNotContain("Authors", File.ReadAllText(path), StringComparison.Ordinal);
            var read = new DlsiteInfoStore(path).Get("RJ01000001")!;
            Assert.Equal((null, null, "似た架空の音声"), (read.Work!.Authors, read.Choices[0].People, read.Choices[0].Title));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
