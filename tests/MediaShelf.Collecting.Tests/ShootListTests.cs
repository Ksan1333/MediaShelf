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

    /// <summary>名前のないカレンダーのマス・まとめて見るリンク・残りの枠の数を、人の名前と取り違えない。</summary>
    [Fact]
    public void DayLinksWithoutANameAreSkipped_AndSeatCountsAreNotNames() =>
        Assert.Equal([("2026-12-25", "架空 花子", "https://example.com/e/a")], Read("""
            <p>架空 花子</p><a href="/e/a"><span>12/25(金)</span><span>あと1枠</span></a><p>架空 月子</p>
            <a href="/w"><span>12/23(水)〜12/28(月)</span><span>の撮影会を見る ›</span></a>
            <a href="/d/31"><span>12/31(木)</span><span>31</span></a><span>1月</span><a href="/d/1"><span>1/1(金)</span><span>1</span></a>
            """));

    [Fact]
    public void OneLetterNames_AreNotTakenForThePersonAbove() =>
        Assert.Equal([("2026-12-24", "架空 花子", "https://example.com/e/a"), ("2026-12-25", "架", "https://example.com/e/b")],
            Read("<p>架空 花子</p><a href='/e/a'>12/24(木)</a><p>架</p><a href='/e/b'><span>12/25(金)</span><span>満</span></a>"));

    /// <summary>絵: 同じリンクの中・名前のすぐ前・同じ行き先のリンク。あとから読み込む形・小さい印・飾りも見分け、カレンダーだけの日は同じ人の絵を使う。</summary>
    [Fact]
    public void Pictures_AreTakenFromTheSameCard()
    {
        static string[] Images(string html) => [.. ShootListReader.Read(html, Page, Today).Select(e => $"{e.Date:MM-dd} {e.Image.Replace("https://example.com", "", StringComparison.Ordinal)}")];
        Assert.Equal(["01-09 /a.webp"], Images("<a href='/e/1'><img src='data:image/gif;base64,AA' data-src='/a.webp' alt='x'><img src='/new.png' width='30' height='30'><span>1/9(土)</span><h3>架空の会</h3></a>"));
        Assert.Equal(["12-24 /h.jpg", "12-25 /h.jpg", "12-27 /t.jpg"], Images("""
            <a href="/m/1"><img src="/h.jpg" alt="架空花子"></a><p>架空 花子</p><a href="/e/a">12/24(木)</a><a href="/e/b">12/25(金)</a>
            <a href="/m/2"><img src="/t.jpg" alt="架空月子"></a><p>架空 月子</p><a href="/e/c">12/27(日)</a>
            """));
        Assert.Equal(["12-25 /face.png"], Images("""
            <h2><a href="/m/1">架空 花子</a></h2><a href="/m/1"><img src="/banner.png" width="700" height="150"></a><a href="/m/1"><img src="/face.png" width="98" height="140"></a>
            <a href="/m/1">2026年12月25日(金)</a><a href="/m/1"><img src="/button.png"></a>
            """));
        Assert.Equal(["12-24 "], Images("<p>架空 花子</p><img src='/img/spacer.gif'><img src='/logo.svg'><a href='/e/a'>12/24(木)</a>"));
    }

    /// <summary>名前と日付のリンクの間に会場がある形（前は、会場を名前と取り違えた）。</summary>
    [Fact]
    public void TheHallBetweenTheNameAndTheDate_IsThePlace()
    {
        var e = Assert.Single(ShootListReader.Read("""
            <h2><a href="/m/1">架空 花子 (カクウ ハナコ)</a></h2><a href="/c/1">会場：5F</a><a href="/m/1"><img src="a.png"></a><a href="/m/1">2026年12月25日(金)</a><div>参加費：22000円(税込)</div>
            """, Page, Today));
        Assert.Equal((new DateOnly(2026, 12, 25), "架空 花子 (カクウ ハナコ)", "5F", "https://example.com/m/1"), (e.Date, e.Title, e.Place, e.Url));
    }

    private static string Weeks(Func<int, string> cell) => string.Concat(Enumerable.Range(0, 5).Select(w => "<tr>" + string.Concat(Enumerable.Range(0, 7).Select(d => cell(w * 7 + d - 1))) + "</tr>"));

    /// <summary>日付と名前が同じマスにある、月のカレンダー（2026年12月は火曜から始まる）。前と次の月の日・休み・終わったあとの表は見ない。</summary>
    [Fact]
    public void MonthCalendar_WithNamesInTheDayCells() =>
        Assert.Equal([("2026-12-24", "架空 花子", "https://example.com/m/1"), ("2026-12-26", "架空 月子", "https://example.com/schedule/"), ("2026-12-31", "架空 星子", "https://example.com/m/2")], Read(
            "<h3>2026年12月</h3><table>" + Weeks(n => $"<td>{(n < 1 ? n + 30 : n > 31 ? n - 31 : n)}<br>" + n switch
            {
                10 => "終わった人", 24 => "<a href='/m/1'>架空 花子</a> 13:00〜", 25 => "定休日", 26 => "架空 月子", 31 => "<a href='/m/2'>架空 星子</a>", 33 => "次の月の人", _ => "",
            } + "</td>") + "</table><table><tr><td>表の外</td><td>表の外の人</td></tr></table>"));

    /// <summary>日付の段の下に、列をそろえて名前の段がある形（WordPress のカレンダーの部品）。下の案内と同じ人は 1 つにする。</summary>
    [Fact]
    public void MonthCalendar_WithNamesInTheRowBelow()
    {
        static string Week(string days, string events) => $"<tr><td colspan='7'><table><tr>{days}</tr></table><table><tr>{events}</tr></table></td></tr>";
        static string Days(int from) => string.Concat(Enumerable.Range(from, 7).Select(d => $"<td><div>{d}</div></td>"));
        var html = "<table><caption><span>2027年 2月</span></caption><thead><tr><th>日</th><th>月</th></tr></thead><tbody>"
            + Week("<td>31</td>" + string.Concat(Enumerable.Range(1, 6).Select(d => $"<td>{d}</td>")), "<td></td><td><a href='/m/1'><span>架空花子</span></a></td><td colspan='2'></td><td><a href='/m/2'>架空月子</a></td>")
            + Week(Days(7), "<td colspan='7'></td>") + Week(Days(14), "<td></td>") + Week(Days(21), "<td></td>")
            + Week("<td>28</td><td>1</td>", "<td><a href='/m/3'>架空星子</a></td><td><a href='/m/4'>次の月の人</a></td>") + "</tbody></table>"
            + "<h2><a href='/n/1'>架空 花子 (カクウ ハナコ)</a></h2><a href='/n/1'>2027年2月1日(月)</a>";
        Assert.Equal([("2027-02-01", "架空 花子 (カクウ ハナコ)", "https://example.com/n/1"), ("2027-02-04", "架空月子", "https://example.com/m/2"), ("2027-02-28", "架空星子", "https://example.com/m/3")], Read(html));
    }

    [Fact]
    public void ShootSearch_LooksForTheirOwnPostsAndTheOrganisers()
    {
        static string Query(string url) => Uri.UnescapeDataString(url["https://x.com/search?q=".Length..]);
        Assert.Equal("\"架空 花子\" (撮影会 OR 個撮 OR 個人撮影 OR 団体撮影)&f=live", Query(CreatorSearch.ShootUrl("架空 花子", null)));
        Assert.Equal("(from:fic_hanako OR \"架空 花子\") (撮影会 OR 個撮 OR 個人撮影 OR 団体撮影)&f=live", Query(CreatorSearch.ShootUrl("架空 花子(架空堂)", "@fic_hanako")));
    }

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
