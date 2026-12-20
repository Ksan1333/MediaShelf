using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

public sealed class TextFormsTests
{
    /// <summary>絵文字の片割れだけが残った名前でも投げない。切りつめるときは、絵文字の真ん中で切らない。</summary>
    [Fact]
    public void BrokenLetters_DoNotStopTheRest()
    {
        var broken = "架空\uD83D";
        Assert.Equal(broken, broken.Nfkc());
        Assert.Equal(broken, broken.Nfd());
        Assert.Equal("ABC", "ＡＢＣ".Nfkc());
        Assert.Equal("架空", "架空😀".Cut(3));
        Assert.Equal("架空😀", "架空😀".Cut(4));
    }
}
