using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>お品書きの絵から読んだ語を、名前と値段の組にする。品物はどれも架空。</summary>
public class ComikeMenuTextTests
{
    /// <summary>1 字 20 点の行（日本語は 1 字ずつの語になる）。</summary>
    static List<TextWord> Line(double x, double y, string text, double size = 20) =>
        [.. text.Select((c, i) => (c, i)).Where(t => t.c != ' ').Select(t => new TextWord(t.c.ToString(), new(x + t.i * size, y, size, size)))];

    static (string, int)[] Read(params List<TextWord>[] lines) => [.. ComikeMenuText.Read(lines).Select(i => (i.Name, i.Price))];

    [Fact]
    public void Read_NameAndPriceOnTheSameLine() =>
        Assert.Equal([("架空の新刊", 500), ("既刊セット", 1500)], Read(Line(0, 0, "架空の新刊…500円"), Line(0, 60, "・既刊セット ¥1,500")));

    [Fact]
    public void Read_PriceFarToTheRight_TakesTheNearestNameOnTheLeft() =>
        Assert.Equal([("架空の新刊", 500), ("アクリルスタンド", 1800)],
            Read(Line(0, 0, "架空の新刊"), Line(600, 4, "500円"), Line(0, 80, "アクリルスタンド"), Line(600, 82, "\\1800")));

    [Fact]
    public void Read_PriceUnderTheName_TwoColumns() =>
        Assert.Equal([("新刊セット", 2000), ("既刊総集編", 1000)],
            Read(Line(0, 0, "新刊セット"), Line(400, 0, "既刊総集編"), Line(20, 40, "2000円"), Line(420, 40, "1000円")));

    [Fact]
    public void Read_OneLineWithTwoItems_IsSplitAtTheWideGap() =>
        Assert.Equal([("新刊", 500), ("既刊", 700)], Read([.. Line(0, 0, "新刊500円"), .. Line(300, 0, "既刊700円")]));

    [Theory]
    [InlineData("新刊 1.000円", 1000)]
    [InlineData("新刊 Y800", 800)]
    [InlineData("新刊500", 500)]
    [InlineData("新刊 ５００円", 500)]
    [InlineData("新刊（1,200円）", 1200)]
    [InlineData("1′500円", 1500)]
    [InlineData("I,OOO円", 1000)]
    [InlineData("新刊 5OO円", 500)]
    [InlineData("%2,000", 2000)]
    [InlineData("A5/36P\\800", 800)]
    public void PriceIn_ReadsWhatTheReaderMistakes(string text, int price) => Assert.Equal(price, ComikeMenuText.PriceIn(text)?.Price);

    [Theory]
    [InlineData("C109")]
    [InlineData("2026")]
    [InlineData("B5 / 28")]
    [InlineData("12月29日")]
    [InlineData("東ア01a")]
    [InlineData("架空の新刊")]
    [InlineData("1°500円")]
    [InlineData("50%")]
    public void PriceIn_LeavesOtherNumbers(string text) => Assert.Null(ComikeMenuText.PriceIn(text));

    [Fact]
    public void Read_SizeAndPages_AreNotTheName() =>
        Assert.Equal([("架空の物語1巻", 600), ("缶バッジ", 300)],
            Read(Line(0, 0, "架空の物語1巻"), Line(0, 30, "B5/28P¥600"), Line(0, 300, "缶バッジ"), Line(0, 330, "各300円")));

    [Fact]
    public void Read_WithoutAName_IsLeftOut() => Assert.Empty(Read(Line(0, 0, "500円"), Line(0, 300, "架空の新刊")));

    [Fact]
    public void Line_IsReadBackAsThePrice()
    {
        var buy = Assert.Single(ComikeBuys.Parse(ComikeMenuText.Line(" 架空の新刊 ", 1500)));
        Assert.Equal(("架空の新刊", 1500), (buy.Name, buy.Price));
        Assert.Equal("ポスター", ComikeMenuText.Line("ポスター", null));
    }
}
