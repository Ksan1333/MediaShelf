using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.Tests;

public sealed class NameParserTests
{
    private static ParsedName File(string path, NameParser? parser = null) => (parser ?? new NameParser()).Parse(path, WorkUnit.File);

    private static ParsedName Folder(string path, NameParser? parser = null) => (parser ?? new NameParser()).Parse(path, WorkUnit.Folder);

    private static string[] Values(ParsedName parsed, string field) =>
        parsed.Facts.Where(f => f.Field == field).Select(f => f.Value).ToArray();

    private static void HasFact(ParsedName parsed, string field, string value, string pattern) =>
        Assert.Contains(new NameFact(field, value, pattern), parsed.Facts);

    [Fact]
    public void AllTwentyTwoPatternsAreListed() =>
        Assert.Equal(Enumerable.Range(1, 22).Select(i => "P" + i), NameParser.Builtins.Select(b => b.Id));

    [Fact]
    public void P1_OrderedFolder()
    {
        Assert.Equal((30, "manga"), NameParser.ParseOrderedFolder("30_manga"));
        Assert.Null(NameParser.ParseOrderedFolder("manga"));
    }

    [Fact]
    public void P2_SpecialFolder_BecomesTagCandidate() =>
        HasFact(File(@"@@favorite\a.mp4"), NameFields.Tag, "フォルダー:favorite", "P2");

    [Fact]
    public void P3_SourcePrefix() =>
        HasFact(File(@"v\Touhou^ 架空の題.mp4"), NameFields.Tag, "原作:Touhou", "P3");

    [Fact]
    public void P4_AxisFolder() =>
        HasFact(File(@"@ジャンル^ほのぼの\a.mp4"), NameFields.Tag, "ジャンル:ほのぼの", "P4");

    [Fact]
    public void P5_AuthorSemicolon()
    {
        var parsed = File(@"v\作者名; 作品名.mp4");
        HasFact(parsed, NameFields.Author, "作者名", "P5");
        Assert.Equal("作品名", parsed.Title);
    }

    // 作者・日付・ID は別の欄に出すので、表示用タイトルから除く（ユーザー指定 2026-10-29）。話数・版数・重複の印は残す
    [Theory]
    [InlineData("201809 作品名", "作品名")]
    [InlineData("20230819-動画タイトル", "動画タイトル")]
    [InlineData("20230819 - 動画タイトル [abcDEF12345]", "動画タイトル")]
    [InlineData("架空サークル - 20240301 - 架空の朗読 [V0001]", "架空の朗読")]
    [InlineData("サークル__[A1234]__題名(010224)", "題名")]
    [InlineData("[RJ01234567] 作品", "作品")]
    [InlineData("RJ01234567_作品", "作品")]
    [InlineData("作品 [RJ01234567] v1.2", "作品 v1.2")]
    [InlineData("題 (sm12345678)_1080p", "題")]
    [InlineData("題 [abcDEF123456] [YouTube]", "題")]
    [InlineData("ABC-123 題 (1)", "ABC-123 題 (1)")] // v1.14.1: 品番はタイトルに残す（2026-11-11 ユーザー指摘）
    [InlineData("架空アニメ - 01", "架空アニメ - 01")]
    [InlineData("RJ01234567", "RJ01234567")] // 全部除くと空になるなら元の名前
    [InlineData("20240101_120005_2", "20240101_120005_2")]
    public void DisplayTitle_DropsAuthorDateAndIds(string name, string title) =>
        Assert.Equal(title, File($@"v\{name}.mp4").Title);

    [Fact]
    public void P6_AuthorCircleParentFolder()
    {
        var parsed = File(@"30_manga\作者名 (サークル名)\201809 作品.zip");
        HasFact(parsed, NameFields.Author, "作者名", "P6");
        HasFact(parsed, NameFields.Circle, "サークル名", "P6");
        // 親でないフォルダー・数字だけの括弧は使わない
        Assert.Empty(Values(File(@"作者 (サークル)\x\a.zip"), NameFields.Author));
        Assert.Empty(Values(File(@"作品 (2019)\a.zip"), NameFields.Author));
    }

    [Theory]
    [InlineData("201809 作品名", "2018-09", "P7")]
    [InlineData("20230819-動画タイトル", "2023-08-19", "P8")]
    [InlineData("20230819 - 動画タイトル [abcDEF12345]", "2023-08-19", "P8")]
    public void P7_P8_Dates(string name, string date, string pattern) =>
        HasFact(File($@"v\{name}.mp4"), NameFields.Date, date, pattern);

    [Theory]
    [InlineData("201813 作品名")]   // 13 月
    [InlineData("20230231-題")]     // 2 月 31 日
    [InlineData("123456 作品名")]
    public void InvalidDates_AreIgnored(string name) =>
        Assert.Empty(Values(File($@"v\{name}.mp4"), NameFields.Date));

    [Fact]
    public void P8_AudioTemplate_AuthorAndDate()
    {
        var parsed = File(@"40_voice\架空サークル - 20240301 - 架空の朗読 [V0001].mp3");
        HasFact(parsed, NameFields.Author, "架空サークル", "P8");
        HasFact(parsed, NameFields.Date, "2024-03-01", "P8");
        HasFact(parsed, NameFields.ExternalId, "id:V0001", "P11");
        Assert.Empty(Values(parsed, NameFields.Version)); // V0001 は版数ではない
    }

    [Fact]
    public void P9_CircleIdTitleDate()
    {
        var parsed = File(@"a\サークル__[A1234]__題名(010224).mp3");
        HasFact(parsed, NameFields.Author, "サークル", "P9");
        HasFact(parsed, NameFields.ExternalId, "id:A1234", "P9");
        HasFact(parsed, NameFields.Date, "2024-01-02", "P9");
    }

    [Theory]
    [InlineData("作品_1080p", "作品", "1080p")]
    [InlineData("作品 [2160p]", "作品", "2160p")]
    [InlineData("作品 4k60fps", "作品", "4k60fps")]
    public void P10_Resolution_IsRemovedFromTitle(string name, string title, string resolution)
    {
        var parsed = File($@"v\{name}.mp4");
        Assert.Equal(title, parsed.Title);
        HasFact(parsed, NameFields.Resolution, resolution, "P10");
    }

    [Fact]
    public void P11_IdAndSource() =>
        HasFact(File(@"v\題 [abcDEF123456] [YouTube].mp4"), NameFields.ExternalId, "youtube:abcDEF123456", "P11");

    [Theory]
    [InlineData("ABC-123 題", "product:ABC-123")]
    [InlineData("4KABC-123", "product:ABC-123")]
    public void P12_ProductCode(string name, string id) =>
        HasFact(File($@"v\{name}.mp4"), NameFields.ExternalId, id, "P12");

    [Theory]
    [InlineData("part-1 題")]
    [InlineData("NA-名前")]
    public void P12_DoesNotMatchOrdinaryWords(string name) =>
        Assert.DoesNotContain(File($@"v\{name}.mp4").Facts, f => f.Pattern == "P12");

    [Fact]
    public void P13_Niconico() =>
        HasFact(File(@"v\題 (sm12345678).mp4"), NameFields.ExternalId, "niconico:sm12345678", "P13");

    [Fact]
    public void P14_Dlsite_NotDuplicatedAsBracketId()
    {
        var parsed = Folder(@"40_voice\[rj01234567] 作品");
        HasFact(parsed, NameFields.ExternalId, "dlsite:RJ01234567", "P14");
        Assert.DoesNotContain(parsed.Facts, f => f.Pattern == "P11");
    }

    [Theory]
    [InlineData("作品 [RJ01234567] v1.2", "1.2", null)]
    [InlineData("作品 ver1.4.1 体験版", "1.4.1", "trial")]
    [InlineData("作品_DEMO_", null, "trial")]
    [InlineData("作品 製品版", null, "full")]
    public void P15_VersionAndEdition(string name, string? version, string? edition)
    {
        var parsed = Folder($@"50_game\{name}");
        Assert.Equal(version is null ? [] : [version], Values(parsed, NameFields.Version));
        Assert.Equal(edition is null ? [] : [edition], Values(parsed, NameFields.Edition));
    }

    [Theory]
    [InlineData("作品 #1", NameFields.Episode, "1")]
    [InlineData("作品 ep03", NameFields.Episode, "3")]
    [InlineData("作品 part.2", NameFields.Episode, "2")]
    [InlineData("作品 第12話", NameFields.Episode, "12")]
    [InlineData("作品 後編", NameFields.Episode, "後編")]
    [InlineData("架空アニメ - 01", NameFields.Episode, "1")]
    [InlineData("202401 架空のまんが 第1巻", NameFields.Volume, "1")]
    [InlineData("作品 1~12巻", NameFields.Volume, "1-12")]
    [InlineData("作品 上巻", NameFields.Volume, "上巻")]
    public void P16_EpisodeAndVolume(string name, string field, string value) =>
        HasFact(File($@"v\{name}.mp4"), field, value, "P16");

    [Fact]
    public void P16_DateIsNotEpisode() =>
        Assert.Empty(Values(File(@"a\架空サークル - 20240301 - 題.mp3"), NameFields.Episode));

    [Fact]
    public void P17_CategoryFolder() =>
        HasFact(File(@"70_youtube\27 旅行\題.mp4"), NameFields.Tag, "カテゴリ:旅行", "P17");

    [Fact]
    public void P18_CameraName()
    {
        var parsed = File(@"@camera\20240101_120005_2.jpg");
        HasFact(parsed, NameFields.ShotAt, "2024-01-01T12:00:05", "P18");
        HasFact(parsed, NameFields.Burst, "20240101_120005", "P18");
    }

    [Theory]
    [InlineData("題 (1).mp4", "題")]
    [InlineData("clip.mp4-Twitter.mp4", "clip")]
    public void P19_DuplicateSuffix(string file, string original) =>
        HasFact(File($@"v\{file}"), NameFields.DuplicateOf, original, "P19");

    [Fact]
    public void P20_TagSpellingVariants_AreMerged()
    {
        var parsed = File(@"@原作^Touhou\@原作^ｔｏｕｈｏｕ\a.mp4");
        Assert.Single(Values(parsed, NameFields.Tag));
        Assert.Equal(NameParser.TagKey("Touhou"), NameParser.TagKey("ＴＯＵＨＯＵ "));
    }

    [Fact]
    public void DisabledPatterns_AreSkipped()
    {
        var parser = new NameParser(["P5", "P10", "P20"]);
        var parsed = File(@"@原作^Touhou\@原作^touhou\作者; 題_1080p.mp4", parser);
        Assert.Empty(Values(parsed, NameFields.Author));
        Assert.Equal("作者; 題_1080p", parsed.Title);
        Assert.Equal(2, Values(parsed, NameFields.Tag).Length);
    }

    [Fact]
    public void UserPattern_NamedGroups()
    {
        var parser = new NameParser(userPatterns: [new UserPattern("u1", "配信", @"^【(?<author>[^】]+)】(?<title>.+?)\s*#(?<episode>\d+)$")]);
        var parsed = File(@"v\【配信者】架空の雑談 #12.mp4", parser);
        Assert.Equal("架空の雑談", parsed.Title);
        HasFact(parsed, NameFields.Author, "配信者", "U:配信");
        HasFact(parsed, NameFields.Episode, "12", "U:配信");
    }

    [Fact]
    public void UserPattern_InvalidRegex_IsRejectedAndIgnored()
    {
        Assert.False(NameParser.TryCompile("([", out _, out var error));
        Assert.NotNull(error);
        var parser = new NameParser(userPatterns: [new UserPattern("u1", "壊れた", "([")]);
        Assert.Equal("題", File(@"v\題.mp4", parser).Title);
    }

    [Fact]
    public void PlainNames_HaveNoFacts() =>
        Assert.Empty(File(@"v\ただの題名.mp4").Facts);
}
