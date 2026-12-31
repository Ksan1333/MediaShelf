namespace MediaShelf.Collecting.Tests;

/// <summary>保存したファイルの出どころ（しまうときに作者を残し、ファイルのメモにページを書くのに使う。ADR 0026）。</summary>
public class StoreOriginsTests
{
    [Fact]
    public void 保存したファイルから_ページと投稿者と登録した作者の名前を引く()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new CreatorDraft("サンプル作者", null, false, [], [CreatorAccounts.Parse("https://www.pixiv.net/users/9")!]));
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null), ("6", "10", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "絵", @"E:\@tmp\架空の投稿者\20260101-絵_p0.png");
        db.Store.RecordSaved(Sources.Pixiv, "6", null, "ほかの絵", @"E:\@tmp\架空の別人\20260102-ほかの絵.png");

        var found = db.Store.OriginsOfFiles([
            @"e:\@tmp\架空の投稿者\20260101-絵_P0.png", // 大文字と小文字は区別しない
            @"E:\@tmp\架空の投稿者\20260101-絵_p1.png", // 覚えているのは 1 枚目だけでも、同じ作品のほかのページも分かる
            @"E:\@tmp\架空の投稿者\20260101-絵画_p0.png",
            @"E:\@tmp\架空の別人\20260102-ほかの絵.png",
            @"E:\しまった所\20260101-絵_p0.png"]); // 移したあとは分からないので、移す前に引く

        Assert.Equal(3, found.Count);
        var origin = found[@"E:\@tmp\架空の投稿者\20260101-絵_p0.png"];
        Assert.Equal("https://www.pixiv.net/artworks/5", origin.Page);
        Assert.Equal(["https://www.pixiv.net/users/9"], origin.AuthorPages);
        Assert.Equal(["サンプル作者"], origin.Authors);
        Assert.Same(origin, found[@"E:\@tmp\架空の投稿者\20260101-絵_p1.png"]);
        Assert.Empty(found[@"E:\@tmp\架空の別人\20260102-ほかの絵.png"].Authors); // 登録していない人
        Assert.Empty(db.Store.OriginsOfFiles([]));
    }
}
