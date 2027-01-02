using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-23 ユーザー希望「ギャラリーやビュワーでファイル名を勝手にいじるのやめてほしい。接頭辞を削除してたりとか。後拡張子は常につけてほしい」:
/// カード・リスト・ビュワーに出す名前は、名前の読み取りで整えた題名ではなく、ファイル・フォルダーの名前そのもの。
/// </summary>
public sealed class DisplayNameTests
{
    private static WorkRow Row(string relative, string title, WorkUnit unit = WorkUnit.File) => new(new WorkSummary("w1", "r1", relative, unit, MediaKind.Video,
        title, AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow), "ルート", RootState.Online);

    [Fact]
    public void File_ShowsItsWholeName_WithThePrefixAndTheExtension()
    {
        var row = Row(@"10_動画\[架空サークル] 20240101 架空の動画.mp4", "架空の動画");

        Assert.Equal("架空の動画", row.Title); // 題名（検索・並べ替え）はそのまま
        Assert.Equal("[架空サークル] 20240101 架空の動画.mp4", row.DisplayName);
    }

    [Fact]
    public void Folder_ShowsTheFolderName()
    {
        var row = Row(@"20_漫画\2024-01-01 架空の束\", "架空の束", WorkUnit.Group);

        Assert.Equal("2024-01-01 架空の束", row.DisplayName);
    }

    /// <summary>2027-01-02 ユーザー希望「商業誌がローマ字になってると思うんだけど日本語名にしてくんない？」: ローマ字の名前だけ、日本語の題名を出す。</summary>
    [Theory]
    [InlineData(@"商業\Kakuu_no_Tabi", "架空の旅", WorkUnit.Folder, "架空の旅")]
    [InlineData(@"商業\Kakuu_no_Tabi_v02s.rar", "架空の旅 v02s", WorkUnit.File, "架空の旅 v02s.rar")]
    [InlineData(@"商業\KAKUU", "KAKUU", WorkUnit.Folder, "KAKUU")] // 題名も英字
    [InlineData(@"商業\Kakuu の旅", "架空の旅", WorkUnit.Folder, "Kakuu の旅")] // 日本語のある名前は、そのまま
    public void RomajiName_ShowsTheJapaneseTitle(string path, string title, WorkUnit unit, string shown) =>
        Assert.Equal(shown, Row(path, title, unit).DisplayName);

    [Fact]
    public void RomajiName_StaysInTheTip_AndFollowsTheTitle()
    {
        var row = Row(@"商業\Kakuu_no_Tabi", "Kakuu no Tabi", WorkUnit.Folder);
        Assert.Equal(("Kakuu_no_Tabi", "Kakuu_no_Tabi"), (row.DisplayName, row.NameToolTip));

        row.Replace(row.Work with { Title = "架空の旅" }); // 調べた題名が入った

        Assert.Equal(("架空の旅", "架空の旅\nKakuu_no_Tabi"), (row.DisplayName, row.NameToolTip));
    }
}
