namespace MediaShelf.Collecting.Tests;

public class HitomiBooksTests
{
    static FakeHitomiSite Site()
    {
        var site = new FakeHitomiSite();
        site.Add(101, "架空の海の物語", "japanese", ["umi no hito"], "fictional sea");
        site.Add(102, "架空の海の物語", "english", ["umi no hito"]);
        site.Add(103, "架空の海の物語", "chinese", []);
        site.Add(104, "架空の海の物語 総集編", "japanese", ["umi no hito"]);
        site.Add(201, "星空の観測日誌", "japanese", ["hoshi"]);
        site.Add(202, "星空の観測日誌", "japanese", ["betsujin"]);
        return site;
    }

    static Task<HitomiBookChoice> Find(FakeHitomiSite site, string title) => HitomiBooks.FindAsync(title, new HitomiIndex(site.ReadAsync), site.GalleryAsync);

    [Fact]
    public async Task SameTitleByOnePerson_IsOne_WhateverTheLanguages()
    {
        var site = Site();
        var found = await Find(site, "架空の海の物語");
        Assert.Equal(HitomiBookFind.One, found.Kind);
        Assert.Equal([101, 102, 103], found.Found.Select(f => f.Id).Order());
        var first = found.Found[0];
        Assert.Equal((101, "japanese", "umi no hito"), (first.Id, first.Gallery.Language, first.Gallery.Author)); // 日本語版を先に
        Assert.Equal(["fictional sea"], first.Gallery.Parodies);
        Assert.Equal(["glasses"], first.Gallery.Tags);
        // 題名は送らない：聞くのは、索引の場所と作品の番号だけ
        Assert.All(site.Asked, a => Assert.Matches(@"^https://ltn\.gold-usergeneratedcontent\.net/(galleriesindex/(version|galleries\.\d+\.(index|data))|galleries/\d+\.js)$", a.Url));
    }

    [Fact]
    public async Task SameTitleByDifferentPeople_IsLeftToTheOwner()
    {
        var found = await Find(Site(), "星空の観測日誌");
        Assert.Equal((HitomiBookFind.Several, 2), (found.Kind, found.Found.Count));
    }

    [Theory]
    [InlineData("架空の海の物語！", HitomiBookFind.One)] // 記号の違いだけ
    [InlineData("架空の海の物語 2", HitomiBookFind.Similar)]
    [InlineData("だれも描いていない本", HitomiBookFind.None)]
    [InlineData("本", HitomiBookFind.None)]
    public async Task OtherTitles(string title, HitomiBookFind expected) => Assert.Equal(expected, (await Find(Site(), title)).Kind);

    [Fact]
    public void Words_AreCutFromTheWholeTitle() =>
        Assert.Equal(["架空の海", "海の物語", "sea"], HitomiBooks.Words("架空の海の物語 (Sea)!"));

    [Fact]
    public async Task Index_ReadsEachNodeOnce_AndStopsWhenItsShapeChanges()
    {
        var site = Site();
        var index = new HitomiIndex(site.ReadAsync);
        Assert.Equal([201, 202], (await index.FindAsync("観測日誌"))!.Order());
        var asked = site.Asked.Count;
        Assert.Equal([201, 202], (await index.FindAsync("観測日誌"))!.Order());
        Assert.Equal(asked + 1, site.Asked.Count); // 番号の一覧だけ
        Assert.Empty((await index.FindAsync("ない言葉"))!);
        await Assert.ThrowsAsync<FormatException>(() => new HitomiIndex((_, _, _) => Task.FromResult(new byte[20])).FindAsync("海"));
    }
}
