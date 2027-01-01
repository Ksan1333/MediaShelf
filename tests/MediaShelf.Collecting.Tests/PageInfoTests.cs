using System.Text.Json;
using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>作品のページの作者とタグ（2026-12-30 ユーザー希望「rule34videoから動画をDLするときにタグや作者も一緒に入れて…」）。名前はすべて架空。</summary>
public class PageInfoTests
{
    static string Links(params (string Kind, string? Text)[] links) => JsonSerializer.Serialize(links.Select(l => new { kind = l.Kind, text = l.Text }));

    [Fact]
    public void 作者とタグを分けて読み_画質だけのタグやボタンの字は除く()
    {
        var info = PageInfo.Parse(Links(("author", "Sample Artist"), ("tag", "sample character"), ("tag", "Sample Character"), ("tag", "1080p"), ("tag", "60 FPS"),
            ("tag", "4k"), ("tag", "HD"), ("tag", "tagme"), ("tag", "+ | Suggest"), ("tag", ""), ("tag", null), ("tag", "series: sample"),
            ("author", "Second Artist"), ("tag", new string('a', PageInfo.MaxLength + 1)), ("other", "x")));

        Assert.NotNull(info);
        Assert.Equal(["Sample Artist", "Second Artist"], info.Authors);
        Assert.Equal(["sample character", "series  sample"], info.Tags); // 「:」はライブラリでは種類の区切りなので、使わない
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""[{"kind":"tag","text":"1080p"}]""")]
    public void 読めるものがなければ_何も覚えない(string json) => Assert.Null(PageInfo.Parse(json));

    [Fact]
    public void 数が多すぎるときは_はじめのものだけにする()
    {
        var info = PageInfo.Parse(Links([.. Enumerable.Range(0, 200).Select(i => (i < 20 ? "author" : "tag", (string?)$"name {i}"))]))!;
        Assert.Equal((PageInfo.MaxAuthors, PageInfo.MaxTags), (info.Authors.Count, info.Tags.Count));
    }

    [Fact]
    public void 読むのは_Rule34Videoだけ()
    {
        Assert.Equal([Sources.Rule34Video], Sources.Downloadable.Where(PageInfo.Applies));
        var script = PageInfo.Script(Sources.Rule34Video);
        Assert.DoesNotContain("__", script);
        Assert.Contains(JsonSerializer.Serialize(CreatorFolders.AuthorLinkExclusions), script);
    }

    [Theory]
    [InlineData("""["海", "夏 休み", "R-18", "作:品", "海", 5]""")]
    [InlineData("""
        "{海,\"夏 休み\",R-18,作:品,海}"
        """)]
    public void Pawchiveの投稿のタグと日付を覚える(string tags)
    {
        var info = PageInfo.Of(Pawchive.ParsePost($$"""{"title":"架空の投稿","published":"2026-12-30T01:02:03","tags":{{tags}},"attachments":[]}""", "patreon/1/2"));
        Assert.Equal(["海", "夏 休み", "作：品"], info.Tags);
        Assert.Equal(new DateOnly(2026, 12, 30), info.Posted);
        Assert.Empty(info.Authors); // 作者は、保存したフォルダーの名前から分かる
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"{}\"")]
    [InlineData("\"海\"")]
    [InlineData("{}")]
    public void Pawchiveのタグがないか_知らない形なら_付けない(string tags) =>
        Assert.Empty(PageInfo.Of(Pawchive.ParsePost($$"""{"title":"架空の投稿","tags":{{tags}},"attachments":[]}""", "patreon/1/2")).Tags);

    [Fact]
    public void YouTubeのチャンネルと投稿した日を覚える()
    {
        var info = PageInfo.OfVideo(" 架空のチャンネル ", "20261230")!;
        Assert.Equal(["架空のチャンネル"], info.Authors);
        Assert.Equal(new DateOnly(2026, 12, 30), info.Posted);
        Assert.Null(PageInfo.OfVideo("架空のチャンネル", "NA")!.Posted);
        Assert.Null(PageInfo.OfVideo("", ""));
        Assert.Contains($"before_dl:{YtDlpDownload.InfoPrefix} %(upload_date|)s|%(channel,uploader|)s", YtDlpDownload.BuildArguments("aaaaaaaaaaa", @"C:\s", "%(id)s.%(ext)s", null, null));
    }

    [Fact]
    public void 番号の名前で保存したものだけを探し_題名が分かったら記録を直す()
    {
        using var db = new TestDb();
        void Saved(string id, string? title, string file)
        {
            db.Store.RecordSaved(Sources.Hitomi, id, null, title, Path.Combine(db.Folder, file));
            db.Store.AddDownloadLog(Sources.Hitomi, id, title, null, Path.Combine(db.Folder, file));
        }
        Saved("3000001", "| Hitomi.la", "3000001.zip");
        Saved("3000002", "ID 3000002", "3000002 (2).zip");
        Saved("3000003", "架空の本", "架空の本.zip");
        Saved("3000004", "架空の本", "架空の本 3000004.zip");
        Assert.Equal([("3000001", null), ("3000002", null)], db.Store.GetSavedByNumber(Sources.Hitomi).OrderBy(s => s.Id).Select(s => (s.Id, s.Title)));

        db.Store.NameSaved(Sources.Hitomi, "3000001", "架空の題名");
        Assert.Equal("架空の題名", db.Store.GetSavedByNumber(Sources.Hitomi).Single(s => s.Id == "3000001").Title);
        Assert.Equal("架空の題名", db.Store.GetDownloadLog().Single(l => l.ExternalId == "3000001").Title);
        Assert.Equal("架空の本", db.Store.GetDownloadLog().Single(l => l.ExternalId == "3000003").Title);
    }

    [Fact]
    public void 投稿した日だけでも覚える()
    {
        Assert.Equal(new DateOnly(2026, 12, 30), PageInfo.Parse(Links(("posted", "2026-12-30"), ("tag", "1080p")))!.Posted);
        Assert.Null(PageInfo.Parse(Links(("posted", "きのう"))));

        using var db = new TestDb();
        var path = Path.Combine(db.Folder, "a.zip");
        db.Store.RecordPageInfo(Sources.Hitomi, "1", new([], []) { Posted = new(2026, 12, 30) });
        db.Store.RecordSaved(Sources.Hitomi, "1", null, "架空の漫画", path);
        var (_, info) = Assert.Single(db.Store.GetSavedPageInfo(_ => true));
        Assert.Equal(new DateOnly(2026, 12, 30), info.Posted);
        Assert.Empty(info.Authors.Concat(info.Tags));
    }

    [Fact]
    public void まだ調べていない作品を_新しいものから返す()
    {
        using var db = new TestDb();
        foreach (var id in new[] { "1", "2", "3", "4" })
            db.Store.RecordSaved(Sources.Hitomi, id, null, "架空の漫画 " + id, id == "4" ? null : Path.Combine(db.Folder, id + ".zip"));
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "架空の絵", Path.Combine(db.Folder, "5.png"));
        db.Store.RecordPageInfo(Sources.Hitomi, "1", new([], ["ジャンル:メガネ"]));
        db.Store.RecordPageInfo(Sources.Hitomi, "2", new([], [])); // 調べたが、何もなかった

        Assert.Equal(["3"], db.Store.GetSavedWithoutPageInfo(Sources.Hitomi).Select(s => s.Id));
        Assert.True(db.Store.GetSavedPageInfo(p => p.EndsWith("2.zip", StringComparison.Ordinal)).Single().Info.IsEmpty);
    }

    /// <summary>英字のタグは、hitomi.la と nhentai で同じ日本語になる。表にないタグは付けない。</summary>
    [Fact]
    public void 漫画のサイトのタグを_原作とキャラクターとジャンルに分ける()
    {
        string[] expected = ["原作:東方Project", "原作:sample show", "キャラクター:sample hero", "ジャンル:メガネ"];
        var day = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Local);

        var hitomi = PageInfo.Of(new HitomiGallery(["1.webp"], null, null, day)
        {
            Parodies = ["touhou project", "original", "sample show"], Characters = ["sample hero"], Tags = ["glasses", "no such tag"],
        });
        Assert.Equal(expected, hitomi.Tags);
        Assert.Equal(new DateOnly(2026, 12, 30), hitomi.Posted);

        var nhentai = PageInfo.Of(Nhentai.ParseGallery($$"""
            { "id": 1, "title": { "japanese": "架空の漫画" }, "num_pages": 1, "upload_date": {{new DateTimeOffset(day).ToUnixTimeSeconds()}}, "pages": [ { "number": 1, "path": "galleries/1/1.webp" } ],
              "tags": [ { "type": "parody", "name": "touhou project", "url": "/parody/a/" }, { "type": "parody", "name": "original", "url": "/parody/b/" }, { "type": "parody", "name": "sample show", "url": "/parody/c/" },
                        { "type": "character", "name": "sample hero", "url": "/character/d/" }, { "type": "tag", "name": "glasses", "url": "/tag/e/" }, { "type": "tag", "name": "no such tag", "url": "/tag/f/" },
                        { "type": "language", "name": "japanese", "url": "/language/japanese/" }, { "type": "artist", "name": "sample artist", "url": "/artist/sample-artist/" } ] }
            """, "1"));
        Assert.Equal(expected, nhentai.Tags);
        Assert.Equal(new DateOnly(2026, 12, 30), nhentai.Posted);
        Assert.Null(PageInfo.Of(Nhentai.ParseGallery("""{ "id": 1, "title": {}, "num_pages": 1, "pages": [ { "number": 1, "path": "galleries/1/1.webp" } ] }""", "1")).Posted);
    }

    [Fact]
    public void Pixivのタグから_年齢の区分と人気の印を除く()
    {
        var illust = Pixiv.ParseIllust("""
            {"error":false,"body":{"illustTitle":"架空の絵","userId":"9","createDate":"2026-12-30T03:00:00+00:00","illustType":0,"pageCount":1,
             "tags":{"tags":[{"tag":"R-18"},{"tag":"架空の作品"},{"tag":"架空の作品1000users入り"},{"tag":"種類:笑顔"},{"tag":"架空の作品"},{"tag":""},{}]}}}
            """, "1");
        var info = PageInfo.Of(illust);
        Assert.Equal(["架空の作品", "種類：笑顔"], info.Tags);
        Assert.Equal(new DateOnly(2026, 12, 30), info.Posted);
        Assert.Empty(PageInfo.Of(illust with { Tags = [] }).Tags);
    }

    [Fact]
    public void 保存した作品の作者とタグを_並びのまま返す()
    {
        using var db = new TestDb();
        var kept = Path.Combine(db.Folder, "a.mp4");
        db.Store.RecordPageInfo(Sources.Rule34Video, "1", new(["古い作者"], ["古いタグ"]));
        db.Store.RecordPageInfo(Sources.Rule34Video, "1", new(["B", "A"], ["b tag", "a tag"])); // もう一度保存したら、入れ替える
        db.Store.RecordPageInfo(Sources.Rule34Video, "2", new(["C"], []));
        db.Store.RecordPageInfo(Sources.Rule34Video, "3", new(["D"], [])); // まだ保存していない
        db.Store.RecordSaved(Sources.Rule34Video, "1", null, "架空の動画", kept);
        db.Store.RecordSaved(Sources.Rule34Video, "2", null, "架空の動画 2", Path.Combine(db.Folder, "b.mp4"));
        db.Store.RecordSaved(Sources.Rule34Video, "4", null, "ページの情報のない動画", Path.Combine(db.Folder, "c.mp4"));

        var saved = db.Store.GetSavedPageInfo(_ => true);
        Assert.Equal(2, saved.Count);
        var (path, info) = Assert.Single(db.Store.GetSavedPageInfo(p => p == kept));
        Assert.Equal(kept, path);
        Assert.Equal(["B", "A"], info.Authors);
        Assert.Equal(["b tag", "a tag"], info.Tags);
    }
}
