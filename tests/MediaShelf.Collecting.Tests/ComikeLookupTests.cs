namespace MediaShelf.Collecting.Tests;

/// <summary>まとめて登録：貼った行からサークルを探す（すべて架空）。</summary>
public class ComikeLookupTests
{
    static readonly ComikeCircle[] Circles =
    [
        new(1, 1, "east123", "東ア01a", "架空工房", "灯台 守", "創作") { X = "kakuu_koubou" },
        new(2, 1, "east123", "東ア02b", "星図研究会", "架空太郎", "創作") { X = "seizu" },
        new(3, 2, "east123", "東ア01a", "砂糖観測所", "架空花子", "創作"),
        new(4, 2, "west12", "西く12ab", "架空工房 分室", "灯台 守", "創作"),
        new(5, 2, "west12", "西け03a", "氷", "無名", "創作"),
    ];

    static string Ids(string line)
    {
        var found = Assert.Single(ComikeLookup.Find(line, Circles));
        return (found.Sure ? "決 " : "") + string.Join(',', found.Circles.Select(c => c.Id));
    }

    [Theory]
    [InlineData("https://x.com/kakuu_koubou", "決 1")]
    [InlineData("https://twitter.com/Seizu/status/123456?s=20", "決 2")]
    [InlineData("@SEIZU", "決 2")]
    [InlineData("seizu", "決 2")]
    [InlineData("氷 @unknown_one", "決 5")] // X が一覧になくても、名前で探す
    [InlineData("・星図研究会", "決 2")]
    [InlineData("架空工房", "決 1")] // ぴったり同じ名前だけ（分室は出さない）
    [InlineData("架空花子", "決 3")]
    [InlineData("灯台守", "1,4")] // 同じ作者が 2 つ
    [InlineData("東ア01a", "1,3")] // 同じ場所の、別の日
    [InlineData("2日目 東ア01a 砂糖観測所", "決 3")]
    [InlineData("西く12ab", "決 4")]
    [InlineData("研究会", "2")] // 名前の一部なら、選んでもらう
    [InlineData("サークル「砂糖観測所」さん", "3")]
    [InlineData("どこにもない名前", "")]
    [InlineData("守", "")] // 1 文字では探さない
    public void Find_ReadsHandlesPlacesAndNames(string line, string expected) => Assert.Equal(expected, Ids(line));

    [Fact]
    public void Find_SkipsBlankAndRepeatedLines() =>
        Assert.Equal(["架空工房", "@seizu"], ComikeLookup.Find(" 架空工房\r\n\r\n架空工房\n  @seizu ", Circles).Select(f => f.Line));
}
