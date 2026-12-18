using MediaShelf.Core.Catalog;

namespace MediaShelf.Tests;

/// <summary>ADR 0021: 名前の形で、足したフォルダーを入れるメディアを選ぶ。</summary>
public sealed class NameSignatureTests
{
    [Theory]
    [InlineData("(C105) [架空サークル (架空作者)] 題.zip", 0)]
    [InlineData("[架空の会 (架空)] 題", 0)]
    [InlineData("RJ01234567 架空の音声", 0)]
    [InlineData("ABC-123 架空.mp4", 1)]
    [InlineData("架空のアニメ 第3話.mkv", 2)]
    [InlineData("架空の物語 第12巻.zip", 3)]
    [InlineData("架空の物語 12.zip", 5)]
    [InlineData("架空の物語.zip", 6)]
    public void Of_FindsTheShapeOfAName(string name, int shape) => Assert.Equal(1, NameSignature.Of(name)[shape]);

    [Fact]
    public void Closest_PicksOnlyWhenClearlyCloser()
    {
        var doujin = NameSignature.Profile(["(C105) [架空 (空)] 海", "[雲の会 (雲)] 山"])!;
        var comic = NameSignature.Profile(["海の物語", "山の物語"])!;
        var candidates = new List<(string, double[])> { ("同人誌", doujin), ("漫画", comic) };
        Assert.Equal("同人誌", NameSignature.Closest(NameSignature.Profile(["[星の会 (星)] 月"])!, candidates));
        Assert.Equal("漫画", NameSignature.Closest(NameSignature.Profile(["月の物語"])!, candidates));
        Assert.Null(NameSignature.Closest(NameSignature.Profile(["[星の会 (星)] 月", "月の物語"])!, candidates)); // 半分ずつは決めきれない
        Assert.Equal("漫画", NameSignature.Closest(NameSignature.Profile(["[星の会 (星)] 月"])!, [("漫画", comic)])); // 1 つならそれ
        Assert.Null(NameSignature.Profile([]));
    }
}
