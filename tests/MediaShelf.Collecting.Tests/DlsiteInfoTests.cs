using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

public class DlsiteInfoTests
{
    [Theory]
    [InlineData("[RJ01234567] 架空の耳かき屋さん", "RJ01234567", "架空の耳かき屋さん")]
    [InlineData("rj123456_架空の耳かき屋さん", "RJ123456", "架空の耳かき屋さん")]
    [InlineData("[架空サークル] 【耳かき】架空の耳かき屋さん (1)", null, "【耳かき】架空の耳かき屋さん")]
    [InlineData("[架空サークル]", null, "[架空サークル]")]
    [InlineData("XRJ123456 架空", null, "XRJ123456 架空")]
    public void NameOf_TakesOffTheNumberAndTheCircle(string name, string? id, string title) =>
        Assert.Equal((id, title), (DlsiteLookup.IdIn(name), DlsiteLookup.NameOf(name)));

    [Theory]
    [InlineData("mp3", true)]
    [InlineData("【WAV】", true)]
    [InlineData("SEあり", true)]
    [InlineData("SEなし_mp3", true)]
    [InlineData("本編", true)]
    [InlineData("架空の本編", false)]
    [InlineData("耳かき屋さん", false)]
    public void PartNames_AreNotTitles(string name, bool part) => Assert.Equal(part, DlsiteLookup.IsPartName(name));

    [Fact]
    public void KeyOf_IsTheSameForTheSameTitle_AndNullForShortNames()
    {
        Assert.Equal(DlsiteLookup.KeyOf("[架空サークル] 架空の耳かき屋さん！"), DlsiteLookup.KeyOf("架空の 耳かき屋さん"));
        Assert.Equal("RJ01234567", DlsiteLookup.KeyOf("RJ01234567"));
        Assert.Null(DlsiteLookup.KeyOf("音声"));
        Assert.Null(DlsiteLookup.KeyOf("Track 01"));
        Assert.Null(DlsiteLookup.KeyOf("新しいフォルダー"));
    }

    [Fact]
    public void Query_LeavesOutOrnamentsAndMarks() =>
        Assert.Equal("架空の耳かき屋さん 夜のお店", DlsiteLookup.Query("[架空サークル] 【バイノーラル】架空の耳かき屋さん～夜のお店～【耳かき】"));

    [Fact]
    public void Choose_TakesOnlyTheSameTitle()
    {
        DlsiteCandidate a = new("RJ01000001", "【バイノーラル】架空の耳かき屋さん【耳かき】", "架空サークル"), b = new("RJ01000002", "架空の耳かき屋さん 2", "架空サークル"), c = new("RJ01000003", "遠い海の話", "別のサークル");
        Assert.Equal(a, DlsiteLookup.Choose("架空の耳かき屋さん", null, [c, b, a]).Sure);

        var (sure, others) = DlsiteLookup.Choose("架空の耳かき屋", null, [c, b, a]);
        Assert.Null(sure);
        Assert.Equal(["RJ01000001", "RJ01000002"], others.Select(o => o.Id).Order());
        Assert.DoesNotContain(c, others);
    }

    [Fact]
    public void Choose_SameTitleTwice_AsksUnlessTheCircleTells()
    {
        DlsiteCandidate a = new("RJ01000001", "架空の耳かき屋さん", "架空サークル"), b = new("RJ01000002", "架空の耳かき屋さん", "別のサークル");
        Assert.Equal((null, 2), (DlsiteLookup.Choose("架空の耳かき屋さん", null, [a, b]) is var (none, two) ? (none, two.Count) : default));
        Assert.Equal(b, DlsiteLookup.Choose("架空の耳かき屋さん", "別の サークル", [a, b]).Sure);

        // 店の題名の伏せ字は、手元の題名のどの字とも合う。ほかの所が違えば合わない
        Assert.Equal(1, DlsiteLookup.Match("架空の約束と鐘～冬の章～", "架空の約○と鐘～冬の章～"));
        Assert.Equal(0.99, DlsiteLookup.Match("【音声版】架空の約束と鐘の音色", "架空の●●と鐘の音色【耳かき】"));
        Assert.True(DlsiteLookup.Match("架空の約束と鐘～夏の章～", "架空の約○と鐘～冬の章～") < 0.99);
        Assert.True(DlsiteLookup.Match("架空の約束と鐘", "○○○○○○○") < 0.99);
        Assert.Equal(["ふたりで数える星の数", "灯台守と約束の鐘"], DlsiteLookup.Fallbacks("灯台守と約束の鐘 ふたりで数える星の数 冬の章"));
        Assert.Equal(["灯台守と約束", "の鐘と冬の章"], DlsiteLookup.Fallbacks("灯台守と約束の鐘と冬の章"));
        Assert.Empty(DlsiteLookup.Fallbacks("短い題名"));
    }

    private const string Product = """
        [{"workno":"RJ01000001","work_name":"架空の耳かき屋さん","site_id":"home","maker_id":"RG00001","maker_name":"架空サークル","work_type":"SOU",
          "age_category":3,"regist_date":"2026-10-11 00:00:00","series_name":"架空の屋台","genres":[{"id":56,"name":"癒し"},{"id":442,"name":"耳かき"},{"id":56,"name":"癒し"}],
          "creaters":{"voice_by":[{"name":"架空 花子"}]},"image_main":{"url":"//img.dlsite.jp/modpub/images2/work/doujin/RJ01001000/RJ01000001_img_main.jpg"}}]
        """;

    [Fact]
    public void ParseProduct_ReadsGenresSeriesDateAgeAndCover()
    {
        var work = Dlsite.ParseProduct(Product, "RJ01000001")!;
        Assert.Equal(["癒し", "耳かき"], work.Genres!);
        Assert.Equal(("架空の屋台", new DateOnly(2026, 10, 11), 3), (work.Series, work.Released!.Value, work.AgeCategory));
        Assert.Equal("https://img.dlsite.jp/modpub/images2/work/doujin/RJ01001000/RJ01000001_img_main.jpg", work.CoverUrl);
        Assert.Equal(["声優:架空 花子", "ジャンル:癒し", "ジャンル:耳かき", "シリーズ:架空の屋台"], DlsiteLookup.TagsOf(work));

        var bare = Dlsite.ParseProduct("""[{"work_name":"架空","image_main":{"url":"//example.com/a.jpg"},"age_category":"x"}]""", "RJ01000002")!;
        Assert.Equal((null, null, 0, null), (bare.Series, bare.Released, bare.AgeCategory, bare.CoverUrl)); // 絵は DLsite の置き場所だけ
        Assert.Empty(DlsiteLookup.TagsOf(bare));
    }

    [Fact]
    public void Store_KeepsWhatWasFound()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "dlsite-info.json");
        var now = DateTimeOffset.Now;
        var work = Dlsite.ParseProduct(Product, "RJ01000001")!;
        new DlsiteInfoStore(path).Put(new("架空の耳かき屋さん", "架空の耳かき屋さん", now, DlsiteInfoState.Sure, work, Cover: "RJ01000001.jpg"));
        var read = new DlsiteInfoStore(path).Get("架空の耳かき屋さん")!;
        Assert.True(read.IsUsed);
        Assert.Equal((work.Title, work.Released, "RJ01000001.jpg"), (read.Work!.Title, read.Work.Released, read.Cover));
        Assert.Equal(work.Genres!, read.Work.Genres!);

        Assert.False(DlsiteLookup.IsDue(read, true, now.AddYears(1)));
        Assert.True(DlsiteLookup.IsDue(read with { Work = read.Work with { Illustrators = null } }, true, now)); // イラストの人を読む前に覚えた情報
        DlsiteInfo none = new("a", "a", now, DlsiteInfoState.NotFound);
        Assert.Equal((false, true, true), (DlsiteLookup.IsDue(none, false, now), DlsiteLookup.IsDue(none, true, now), DlsiteLookup.IsDue(none, false, now.AddDays(31))));
    }
}
