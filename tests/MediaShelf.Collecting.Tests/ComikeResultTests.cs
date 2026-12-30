namespace MediaShelf.Collecting.Tests;

/// <summary>「買えた・買えなかった」と、出した金額・委託の有無（Go の comike-data.js の resultOf・withResult と同じ決まり）。</summary>
public class ComikeResultTests
{
    public static TheoryData<ComikeResult, string, string> Lines => new()
    {
        { new(ComikeOutcome.Bought, 1500), "✓ 買えた 1500円", "買えた　1,500 円" },
        { new(ComikeOutcome.Bought, 0), "✓ 買えた 0円", "買えた　0 円" },
        { new(ComikeOutcome.Bought), "✓ 買えた", "買えた　金額はまだ" },
        { new(ComikeOutcome.Missed), "✕ 買えなかった", "買えなかった" },
        { new(ComikeOutcome.Missed, null, true), "〒 委託あり", "買えなかった　委託あり" },
        { new(ComikeOutcome.Missed, null, false), "✕ 委託なし", "買えなかった　委託なし" },
        { new(ComikeOutcome.Missed, null, null, true), "✓✕ 買えなかった", "買えなかった　入手できた" },
        { new(ComikeOutcome.Missed, null, true, true), "✓✕〒 委託あり", "買えなかった　入手できた" },
        { new(ComikeOutcome.Missed, null, false, true), "✓✕ 委託なし", "買えなかった　入手できた" },
        { new(ComikeOutcome.Missed, Skip: true), "✕ 買わない", "買えなかった　買わない" },
    };

    [Theory, MemberData(nameof(Lines))]
    public void AResult_IsOneLine_AndIsReadBack(ComikeResult result, string line, string text)
    {
        Assert.Equal((line, text), (result.In(null), result.Text));
        Assert.Equal(result, ComikeResult.Of(line));
        Assert.Equal(line, result.In("✓ 買えた 99円")); // 前の結果は入れ替える
        Assert.Equal("", ComikeResult.None.In(line));
        Assert.Equal(result is { Outcome: ComikeOutcome.Missed, Got: false, Skip: false }, result.IsMissing);
    }

    [Theory]
    [InlineData(null, ComikeOutcome.None, null, null, false)]
    [InlineData("新刊 500\n既刊 300", ComikeOutcome.None, null, null, false)]
    [InlineData("✓ 新刊 500\n✕ 既刊 300", ComikeOutcome.Bought, 500, null, false)]
    [InlineData("✕ 新刊 500", ComikeOutcome.Missed, null, null, false)]
    [InlineData("〒 新刊 500", ComikeOutcome.Missed, null, true, false)]
    [InlineData("✓✕ 新刊 500", ComikeOutcome.Missed, null, null, true)]
    public void OldThingsToBuy_AreReadByTheirMarks(string? buys, ComikeOutcome outcome, int? paid, bool? consigned, bool got) =>
        Assert.Equal(new ComikeResult(outcome, paid, consigned, got), ComikeResult.Of(buys));

    [Fact]
    public void OldThingsToBuy_StayInTheText()
    {
        const string old = "✓ 新刊 500\n既刊 300";
        var bought = new ComikeResult(ComikeOutcome.Bought, 800).In(old);
        Assert.Equal(old + "\n✓ 買えた 800円", bought);
        Assert.Equal(["新刊", "既刊"], ComikeResult.ItemsOf(bought).Select(b => b.Name));
        Assert.Equal("新刊 500\n既刊 300", ComikeResult.None.In(bought)); // 外したら、品物の印からも読まない
        Assert.Equal(ComikeOutcome.None, ComikeResult.Of(ComikeResult.None.In(bought)).Outcome);
        Assert.Equal(ComikeOutcome.None, ComikeResult.Of("買えた 500円").Outcome); // 印のない行は、ただの品物
    }

    /// <summary>PC とスマホの両方で付けたら、あとから書いたほうの 1 つにする。</summary>
    [Fact]
    public void TwoResults_FromThePcAndThePhone_BecomeOne()
    {
        using var db = new TestDb();
        db.Store.SaveComikeFavorites("C109", [(new ComikeCircle(1, 1, "west12", "西あ10a", "架空サークル", "架空の作者", "創作"), ComikePriority.Want)]);
        db.Store.SetComikeBuys("C109", 1, "✕ 買えなかった"); // スマホ
        Assert.Equal("✓ 買えた 500円", db.Store.EditComikeBuys("C109", 1, null, "✓ 買えた 500円")); // 知らずに PC で
        Assert.Equal("✓ 買えた 500円", db.Store.GetComikeFavorite("C109", 1)!.Buys);
    }
}
