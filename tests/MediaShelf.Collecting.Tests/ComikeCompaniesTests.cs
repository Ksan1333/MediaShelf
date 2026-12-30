using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>企業ブースの一覧（お役立ち情報のページ）を、サークルと同じ形で読む。会社はどれも架空。</summary>
public sealed class ComikeCompaniesTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("comike-companies").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    static GuideBlock Block(string kind, string text, string? url = null) => new(kind) { Runs = [new(text, url)] };

    internal static GuideBlock Card(string id, string name, string booth, string? x = null, string? works = null) => new(GuideKinds.Card)
    {
        Ids = [id],
        Blocks =
        [
            Block(GuideKinds.Heading, name),
            Block(GuideKinds.Text, booth),
            Block(GuideKinds.Text, "物販・ノベルティ"),
            .. works is null ? Array.Empty<GuideBlock>() : [Block(GuideKinds.Text, works)],
            new(GuideKinds.Fold)
            {
                Blocks = [Block(GuideKinds.Item, "特設サイト（公式）", "https://example.com/event"), .. x is null ? Array.Empty<GuideBlock>() : [Block(GuideKinds.Item, "公式X（告知）", x)]],
            },
        ],
    };

    static GuidePage Page(params GuideBlock[] blocks) => new("c109-corporate-booth-list", "https://example.com/booths", "企業ブース一覧", null, blocks);

    [Fact]
    public void Read_MakesOneEntryPerDay()
    {
        var page = Page(Block(GuideKinds.Heading, "一覧"), new GuideBlock(GuideKinds.Fold)
        {
            Blocks = [Card("c109-booth-fic-a", "架空出版", "西3・4ホール・1223番", "https://x.com/fic_books/status/1", "関連作品 架空の物語／架空の冒険"), Card("c109-booth-fic-b", "架空ゲームス", "南1・2ホール・2101番")],
        });
        var list = ComikeCompanies.Read(page, 3);
        Assert.Equal(6, list.Count);
        Assert.Equal(6, list.Select(c => c.Id).Distinct().Count());
        Assert.All(list, c => { Assert.True(ComikeCompanies.IsCompany(c)); Assert.InRange(c.Id, 9_000_000_000, 9_007_199_254_740_991); });
        var first = list[0];
        Assert.Equal((1, "企業1223", "架空出版", "企業（西3・4ホール）", "fic_books"), (first.Day, first.Place, first.Name, first.Genre, first.X));
        Assert.Equal(["架空の物語", "架空の冒険"], first.Originals);
        Assert.Equal("https://example.com/booths#c109-booth-fic-a", first.Url);
        Assert.Null(list[1].X);
        Assert.Empty(list[1].Originals);
        Assert.Equal(list.Select(c => c.Id), ComikeCompanies.Read(page, 3).Select(c => c.Id)); // 読み直しても、印が外れない
    }

    [Fact]
    public void Read_SkipsWhatIsNotABooth()
    {
        var page = Page(Card("c109-booth-fic-a", "架空出版", "ホールは未定"), Card("howto", "回り方", "西3ホール・1111番"), new GuideBlock(GuideKinds.Card));
        Assert.Empty(ComikeCompanies.Read(page, 3));
    }

    [Fact]
    public void LoadCircles_AddsTheBoothsAfterTheCircles_AndNoticesANewPage()
    {
        var files = new ComikeFiles(Path.Combine(root, "comike"), "C109");
        var guide = new EventGuideFiles(Path.Combine(root, "event-guide"));
        guide.SavePage(Page(Card("c109-booth-fic-a", "架空出版", "西3ホール・1223番")));
        Assert.Empty(files.LoadCircles()); // サークルの一覧がそろうまでは、何も出さない
        Assert.Null(files.ChangedAt);

        var data = Directory.CreateDirectory(Path.Combine(files.Folder, "data")).FullName;
        foreach (var ((file, _), i) in Comike.DataFiles(files.Info).Select((f, i) => (f, i)))
            File.WriteAllText(Path.Combine(data, file), $$"""{"genres":["架空のジャンル"],"origins":[],"rows":[[{{i + 1}},"架空の店","","東ア01a",0,0,0,[],0,0]]}""");
        var list = files.LoadCircles();
        Assert.Equal(3, list.Count(ComikeCompanies.IsCompany));
        Assert.Equal(Comike.Company.Key, list.Last(c => c.Day == 1).Hall); // ホールの並びの最後
        Assert.Contains(files.Info.Halls, h => h == Comike.Company);

        var later = DateTime.Now.AddHours(1);
        File.SetLastWriteTime(guide.PagePath("c109-corporate-booth-list")!, later);
        Assert.Equal(later, files.ChangedAt!.Value, TimeSpan.FromSeconds(2));
        Assert.True(files.FetchedAt < files.ChangedAt);
    }

    [Fact]
    public void Halls_OnlyComikeHasTheBooths()
    {
        Assert.Contains(Comike.Company, Comike.Event("C109").Halls);
        Assert.DoesNotContain(Comike.Company, Comike.Halls); // 配置図を取りに行くホールには入れない
        Assert.DoesNotContain(Comike.Company, new ComikeEvent("架空オンリー", [new(2027, 2, 14)]).Halls);
    }
}
