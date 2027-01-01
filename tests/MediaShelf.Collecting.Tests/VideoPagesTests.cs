using System.Text.Json;
using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>品番のある動画の、作品のページから読む項目（docs/design/features/av-info.md）。品番・名前はすべて架空。</summary>
public class VideoPagesTests
{
    static string Page(string? title, params (string Name, string?[] Values)[] items) => JsonSerializer.Serialize(new { title, items = items.Select(i => new { name = i.Name, values = i.Values }) });

    [Fact]
    public void 項目を読み_値でないものと画質だけのジャンルは除く()
    {
        var page = VideoPages.Parse(Page("架空の海の記録 - アダルトビデオ通販 - FANZA動画",
            ("出演者", ["見本 花子", " 架空 さくら ", "見本 花子", "▼すべて表示する"]), ("メーカー", ["架空メーカー"]), ("シリーズ", ["----"]),
            ("ジャンル", ["旅", "海：山", "ハイビジョン", "4K", "独占配信", null, ""]), ("品番", ["118kaku00012"]), ("配信開始日", ["2026/10/01 10:00"]), ("発売日", ["2026年10月9日"])))!;

        Assert.Equal("架空の海の記録", page.Title);
        Assert.Equal(["見本 花子", "架空 さくら"], page.Performers);
        Assert.Equal(("架空メーカー", null, "2026-10-09"), (page.Maker, page.Series, page.Date));
        Assert.Equal(["旅", "海：山"], page.Genres);
        Assert.True(page.IsFor("KAKU-012"));
        Assert.False(page.IsFor("KAKU-013"));
        Assert.Equal(["出演:見本 花子", "出演:架空 さくら", "メーカー:架空メーカー", "ジャンル:旅", "ジャンル:海：山"], VideoInfo.From("KAKU-012", page, DateTimeOffset.Now).Tags);
    }

    [Fact]
    public void 品番も発売日もないページは_作品のページとみなさない()
    {
        Assert.Null(VideoPages.Parse(Page("検索の結果", ("メーカー", ["架空メーカー", "別の架空メーカー"]), ("ジャンル", ["旅"]))));
        Assert.Null(VideoPages.Parse(Page("検索の結果")));
        Assert.Null(VideoPages.Parse(null));
        Assert.Null(VideoPages.Parse("null"));
        Assert.Null(VideoPages.Parse("""{"items":[{"name":5}]}"""));
        Assert.Null(VideoPages.Parse("<html>"));
        Assert.Null(VideoPages.Parse(Page(null, ("発売日", ["2026/10/09"])))!.IsFor("KAKU-012")); // 品番が書いていない
    }

    [Theory]
    [InlineData("KAKU-012", "KAKU-012", true)]
    [InlineData("KAKU-012", "kaku012", true)]
    [InlineData("KAKU-012", "118kaku00012", true)]
    [InlineData("KAKU-012", "h_1234kaku00012", true)]
    [InlineData("KAKU-012", "kaku00012so", true)]
    [InlineData("KAKU-012", "KAKU-120", false)]
    [InlineData("KAKU-012", "AKU-012", false)]
    [InlineData("KAKU-012", "012", false)]
    public void 店の中の番号とも比べる(string code, string other, bool same) => Assert.Equal(same, VideoPages.IsSameCode(code, other));

    [Fact]
    public void 検索のページは品番だけを送る() => Assert.Equal("https://www.dmm.co.jp/search/=/searchstr=KAKU-012/", VideoPages.SearchUrl("KAKU-012"));
}
