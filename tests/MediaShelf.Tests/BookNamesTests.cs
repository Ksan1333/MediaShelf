using MediaShelf.Core.Bundles;

namespace MediaShelf.Tests;

/// <summary>同人誌・CG 集の名前の読み取り（docs/design/features/doujin-info.md の「名前の読み方」）。名前はすべて架空。</summary>
public sealed class BookNamesTests
{
    [Theory]
    // 設計書の表
    [InlineData("(C109) [架空サークル (架空作者)] 架空の海の物語 (架空原作) [DL版]", "架空の海の物語", "架空サークル・架空作者")]
    [InlineData("[架空サークル] 架空の海の物語(上)", "架空の海の物語(上)", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 (前編) [DL版]", "架空の海の物語 (前編)", "架空サークル")]
    [InlineData("架空の海の物語 (1)", "架空の海の物語", "")]
    [InlineData("架空の海の物語 (2)", "架空の海の物語 (2)", "")]
    [InlineData("[架空サークル]", null, "")]
    // 印の並びと、全角のかっこ
    [InlineData("（C109）［架空サークル（架空作者）］架空の海の物語！（架空原作）［DL版］", "架空の海の物語！", "架空サークル・架空作者")]
    [InlineData("[DL版] [架空サークル] 架空の海の物語", "架空の海の物語", "架空サークル")]
    [InlineData("(同人誌) [架空サークル] 架空の海の物語", "架空の海の物語", "架空サークル")]
    [InlineData("(C109) 架空の海の物語", "架空の海の物語", "")]
    [InlineData("[架空サークル] 架空の海の物語 [RJ01234567]", "架空の海の物語", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 (架空原作) [DL版] [無修正] (1)", "架空の海の物語", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 - コピー", "架空の海の物語", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 (フルカラー) (48P)", "架空の海の物語", "架空サークル")]
    // 別の本と取り違えるものは残す
    [InlineData("[架空サークル] 架空の海の物語 [下巻]", "架空の海の物語 [下巻]", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 (第3話)", "架空の海の物語 (第3話)", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 (総集編)", "架空の海の物語 (総集編)", "架空サークル")]
    [InlineData("[架空サークル] 架空の海の物語 (Vol.2)", "架空の海の物語 (Vol.2)", "架空サークル")]
    [InlineData("架空の海の物語 (夜の部)", "架空の海の物語 (夜の部)", "")] // 人の名前がなく、原作とは言い切れない
    [InlineData("(仮) 架空の海の物語", "(仮) 架空の海の物語", "")]
    [InlineData("架空の(海の)物語", "架空の(海の)物語", "")]
    [InlineData("【架空】海の物語【総集編】", "【架空】海の物語【総集編】", "")]
    // 題名ではないもの
    [InlineData("漫画", null, "")]
    [InlineData("新しいフォルダー (3)", null, "")]
    [InlineData("20260101", null, "")]
    [InlineData("12345678_p0", null, "")]
    [InlineData("RJ01234567", null, "")]
    [InlineData("第3巻", null, "")]
    [InlineData("海", null, "")]
    public void Read_TakesOffOnlyTheMarksAtBothEnds(string name, string? title, string people)
    {
        var book = BookNames.Read(name);
        Assert.Equal((title, people), (book.Title, string.Join('・', book.People)));
    }
}
