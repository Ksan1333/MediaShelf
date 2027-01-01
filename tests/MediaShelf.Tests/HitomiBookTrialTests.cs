using System.IO;
using System.Net.Http;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;
using MediaShelf.Collecting.Tests;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Xunit;

namespace MediaShelf.Tests;

public sealed class HitomiBookTrialTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static HitomiReader Reader(FakeHitomiSite site) => new(site.Handler, gap: TimeSpan.Zero);

    private static DlsiteBookTry Tried(string title, string[] people, params DlsiteCandidate[] found)
    {
        var ranked = DlsiteBooks.Rank(title, people, found);
        return new($"{title}.zip", new DlsiteBookSubject(new WorkSummary(title, "r", $@"本棚\{title}.zip", WorkUnit.File, MediaKind.Manga, title, AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow), null, title, people, "maniax"), DlsiteBooks.Choose(title, people, ranked), ranked);
    }

    [Fact]
    public async Task Trial_LooksOnlyForTheBooksDlsiteDidNotSettle_AndSaysOnlyNumbers()
    {
        var site = new FakeHitomiSite();
        site.Add(101, "架空の海の物語", "japanese", ["umi no hito"], "fictional sea");
        site.Add(102, "架空の海の物語", "english", ["umi no hito"]);
        site.Add(201, "星空の観測日誌", "japanese", ["hoshi"]);
        site.Add(202, "星空の観測日誌", "japanese", ["betsujin"]);
        site.Add(301, "DLsite で決まった長い題名", "japanese", ["hoshi"]);
        var (table, output) = (_temp.Combine("dlsite.html"), _temp.Combine("hitomi.html"));
        File.WriteAllText(table, DlsiteBookTrial.ToHtml([
            Tried("架空の海の物語", []), Tried("星空の観測日誌", ["架空サークル"]), Tried("どこにもない <b> 本", []),
            Tried("DLsite で決まった長い題名", [], new DlsiteCandidate("RJ01000001", "DLsite で決まった長い題名", "架空サークル")),
        ], "架空のメモ"));

        var said = new List<string>();
        Assert.Equal(0, await HitomiBookTrial.Run([HitomiBookTrial.Arg, table, output], Reader(site), said.Add));
        var text = string.Join('\n', said);
        Assert.Contains("4 冊のうち、1 つに決まらなかった 3 冊", text, StringComparison.Ordinal);
        Assert.Contains("作者が 1 組：1 冊（うち題名が 8 文字に満たない 1 冊・手元の名前から作者もサークルも分からない 1 冊）", text, StringComparison.Ordinal);
        Assert.Contains("原作あり 1 冊・キャラクターあり 0 冊・タグあり 1 冊・日本語版あり 1 冊", text, StringComparison.Ordinal);
        Assert.Contains("別々の作者にある：1 冊", text, StringComparison.Ordinal);
        Assert.Contains("見つからない：1 冊", text, StringComparison.Ordinal);
        Assert.DoesNotContain("架空の海", text, StringComparison.Ordinal); // 題名は表にだけ書く
        var html = File.ReadAllText(output);
        Assert.Contains("umi no hito", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.DoesNotContain(site.Asked, a => a.Url.EndsWith("/301.js", StringComparison.Ordinal)); // DLsite で決まった本は探さない
    }

    [Fact]
    public async Task Trial_StopsWhenRefused_AndNeedsTheTable()
    {
        var said = new List<string>();
        var site = new FakeHitomiSite { Refusal = System.Net.HttpStatusCode.ServiceUnavailable };
        Assert.Equal(1, await HitomiBookTrial.Run([HitomiBookTrial.Arg, _temp.Combine("ない.html"), _temp.Combine("out.html")], Reader(site), said.Add));
        Assert.Empty(site.Asked);

        var table = _temp.Combine("dlsite.html");
        File.WriteAllText(table, DlsiteBookTrial.ToHtml([Tried("架空の海の物語", []), Tried("星空の観測日誌", [])], "架空のメモ"));
        Assert.Equal(1, await HitomiBookTrial.Run([HitomiBookTrial.Arg, table, _temp.Combine("out.html")], Reader(site), said.Add));
        Assert.Single(site.Asked);
        Assert.Contains(said, s => s.StartsWith("0 冊でやめました", StringComparison.Ordinal));
    }
}
