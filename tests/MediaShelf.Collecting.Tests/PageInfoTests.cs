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
