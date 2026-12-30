namespace MediaShelf.Collecting.Tests;

/// <summary>即売会の数え方：買うつもりだったのは ◎ だけ、使った額は全部（Go の comike-data.js の tallyOf・groupOf と同じ決まり）。</summary>
public class ComikeReviewTests
{
    static readonly ComikeResult Bought = new(ComikeOutcome.Bought, 1500), Missed = new(ComikeOutcome.Missed);

    [Fact]
    public void OnlyMust_CountsAsWanted_ButEveryYenIsSpent()
    {
        var tally = ComikeTally.Of(
        [
            (ComikePriority.Must, Bought), (ComikePriority.Must, Bought with { Paid = null }), (ComikePriority.Must, Missed), (ComikePriority.Must, Missed with { Got = true }),
            (ComikePriority.Must, new(ComikeOutcome.Missed, Skip: true)), (ComikePriority.Must, ComikeResult.None),
            (ComikePriority.Want, Bought with { Paid = 700 }), (ComikePriority.Extra, Bought with { Paid = 300 }), (ComikePriority.Want, Missed), (ComikePriority.Maybe, ComikeResult.None),
        ]);
        Assert.Equal(new ComikeTally(6, 2, 1, 2, 2, 2500, 1), tally);
        Assert.Equal((1, "◎ 6 のうち 買えた 2・買えなかった 1・まだ 1"), (tally.Left, tally.MustText));
        Assert.Equal("", ComikeTally.Of([(ComikePriority.Want, Bought)]).MustText);
    }

    [Theory]
    [InlineData(null, "✓ 買えた 500円", null)]
    [InlineData(ComikePriority.Must, "", ComikeReviewGroup.Left)]
    [InlineData(ComikePriority.Must, "✓ 買えた 500円", ComikeReviewGroup.Bought)]
    [InlineData(ComikePriority.Must, "〒 委託あり", ComikeReviewGroup.Mail)]
    [InlineData(ComikePriority.Must, "✕ 買えなかった", ComikeReviewGroup.Unknown)]
    [InlineData(ComikePriority.Must, "✕ 委託なし", ComikeReviewGroup.NoMail)]
    [InlineData(ComikePriority.Must, "✓✕〒 委託あり", ComikeReviewGroup.Got)]
    [InlineData(ComikePriority.Must, "✕ 買わない", ComikeReviewGroup.Skip)]
    [InlineData(ComikePriority.Want, "", null)]
    [InlineData(ComikePriority.Want, "✓ 買えた 500円", ComikeReviewGroup.Extra)]
    [InlineData(ComikePriority.Extra, "✓ 買えた", ComikeReviewGroup.Extra)]
    [InlineData(ComikePriority.Maybe, "✕ 買えなかった", ComikeReviewGroup.Other)]
    public void EachResult_HasItsHeading(ComikePriority? mark, string buys, ComikeReviewGroup? group) =>
        Assert.Equal(group, ComikeReview.GroupOf(mark, ComikeResult.Of(buys)));

    /// <summary>「追加で買った」は、自分で選ぶ印ではない。前の版は △ として読む（番号が ◎○△ と重ならない）。</summary>
    [Fact]
    public void Extra_IsNotAMarkToChoose()
    {
        Assert.Equal(["◎", "○", "△"], Comike.Marks.Select(Comike.MarkOf));
        Assert.Equal(("＋", "追加で買った", 4), (Comike.MarkOf(ComikePriority.Extra), Comike.NameOf(ComikePriority.Extra), (int)ComikePriority.Extra));
    }
}
