using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

public class CosplayTests
{
    [Theory]
    [InlineData("架空の人＠C109 1日目 (@example) / X", false)]
    [InlineData("架空の人🌸コスプレイヤー", true)]
    [InlineData("Fictional Person | Cosplayer", true)]
    [InlineData("ｺｽﾌﾟﾚ写真集を出しています", true)]
    [InlineData("Photoshop のレイヤーの使い方", false)]
    [InlineData(null, false)]
    public void IsIn_ReadsTheNameOrProfile(string? text, bool expected) => Assert.Equal(expected, Cosplay.IsIn(text));

    [Fact]
    public void Tag_IsTheOneTheComiketListGives() =>
        Assert.Contains(Cosplay.Tag, Comike.GenreTags(new ComikeCircle(1, 1, "west12", "西あ01a", "架空", "架空の人", "コスプレ")));
}
