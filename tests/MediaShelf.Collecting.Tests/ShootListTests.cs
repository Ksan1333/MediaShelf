using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>撮影会・コスプレイベントの日程の読み取り。主催者・人・場所はすべて架空。</summary>
public class ShootListTests
{
    private static readonly DateOnly Today = new(2026, 12, 23);
    private static readonly Uri Page = new("https://example.com/schedule/");

    private static (string, string, string)[] Read(string html) =>
        [.. ShootListReader.Read(html, Page, Today).Select(e => (e.Date.ToString("yyyy-MM-dd"), e.Title, e.Url))];

    [Fact]
    public void Cards_TakeTheHeadingThePlaceAndTheLink()
    {
        const string html = """
            <a href="/e/1"><span>受付中</span><span>関東</span><span>1/9(土)</span><span>11:00</span><h3>架空の村で撮影！</h3>
            <span>栃木県 架空市 架空の村</span><span>1名: ¥2,800(税込)</span><span>架空の主催</span><span>詳細を見る</span></a>
            """;
        var e = Assert.Single(ShootListReader.Read(html, Page, Today));
        Assert.Equal((new DateOnly(2027, 1, 9), "架空の村で撮影!", "https://example.com/e/1", "栃木県 架空市 架空の村", "栃木県"), (e.Date, e.Title, e.Url, e.Place, e.Area));
    }

    [Fact]
    public void DatesUnderAName_TakeTheNameAbove() =>
        Assert.Equal([("2026-12-24", "架空 花子", "https://example.com/e/a"), ("2026-12-25", "架空 花子", "https://example.com/e/b"), ("2026-12-27", "架空 月子", "https://example.com/e/c")], Read("""
            <p>架空 花子</p><a href="/e/a"><span>12/24(木)</span></a><a href="/e/b">12/25(金)</a><span>ほか3日</span>
            <p>架空 月子</p><a href="/e/c">12/27(日)</a>
            """));

    [Fact]
    public void TablesAndPlainLines_TakeTheTextAfterTheDate() =>
        Assert.Equal([("2027-01-10", "架空 花子", "https://example.com/e/9"), ("2027-01-11", "架空 月子 個人撮影会", "https://example.com/schedule/")], Read("""
            <table><tr><td>2027年1月10日(日)</td><td>13:00〜</td><td><a href="/e/9">架空 花子</a></td></tr></table>
            <p>1月11日（月・祝）　架空 月子 個人撮影会</p>
            """));

    [Fact]
    public void PastDates_Fractions_AndDatesWithoutANameAreSkipped() => Assert.Empty(Read("<p>12/20(日) 終わった会</p><p>1/2 サイズの写真</p><p>12/30(水) 受付中</p>"));

    [Theory]
    [InlineData("<h2>応募資格</h2><li>18歳以上の成人女性の方</li>", false, true)]
    [InlineData("<li>18歳以上の方（高校生不可）</li>", true, true)]
    [InlineData("<p>出演モデルは全員18歳以上です。</p>", false, true)]
    [InlineData("<p>モデル・参加者ともに18歳以上です。</p>", false, true)]
    [InlineData("<p>18歳未満のモデルは在籍しておりません。</p>", false, true)]
    [InlineData("<p>18歳以上の方のみご参加いただけます。</p>", false, false)]
    [InlineData("<h2>モデルの撮影</h2><p>参加者は18歳以上に限ります。</p>", false, false)]
    [InlineData("<p>楽しい撮影会です。</p>", true, false)]
    public void Ages_AreAboutThePerformers(string html, bool isRecruiting, bool found) => Assert.Equal(found, ShootAges.Statement(html, isRecruiting) is not null);

    [Fact]
    public void Minors_AreFound_UnlessTheyAreRefused()
    {
        Assert.True(ShootAges.HasMinors("<p>ジュニアアイドル撮影会も開催</p>"));
        Assert.False(ShootAges.HasMinors("<p>高校生モデルは応募できません。</p>"));
    }

    [Fact]
    public void RulePages_PutTheRecruitingPageFirst() =>
        Assert.Equal([("https://recruit.example.net/", true), ("https://example.com/guide/", false)],
            ShootAges.RulePages("""<a href="/guide/">ご利用ガイド</a><a href="https://recruit.example.net/">出演モデル募集</a><a href="https://other.example.net/rule">規約</a><a href="/x">写真</a>""", Page));
}
