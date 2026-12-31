namespace MediaShelf.Collecting.Tests;

/// <summary>まとめて集めた投稿を、保存するまで覚えておく。</summary>
public class SitePostTests
{
    static SitePost Post(string source, string id, string text = "絵") => new(source, id, "https://x.com/sample/status/" + id, "sample", "架空の絵描き", text,
        new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero), [new("https://pbs.twimg.com/media/A?format=jpg&name=orig", ".jpg"), new("https://video.twimg.com/b.mp4", ".mp4", IsVideo: true, IsReduced: true)], "https://pbs.twimg.com/a");

    [Fact]
    public void 覚えた投稿を_そのまま読み戻し_保存したら忘れる()
    {
        using var db = new TestDb();
        db.Store.RecordPosts([Post(Sources.X, "1"), Post(Sources.X, "2"), Post(Sources.Misskey, "note00000001@misskey.io")]);
        db.Store.RecordPosts([Post(Sources.X, "2", "書き直した文")]);

        var post = db.Store.FindPost(Sources.X, "1")!;
        Assert.Equal((post with { Files = [] }).ToString(), (Post(Sources.X, "1") with { Files = [] }).ToString());
        Assert.Equal(Post(Sources.X, "1").Files, post.Files);
        Assert.Equal("書き直した文", db.Store.FindPost(Sources.X, "2")!.Text);
        Assert.NotNull(db.Store.FindPost(Sources.Misskey, "note00000001@misskey.io"));
        db.Store.ForgetPost(Sources.X, "1");
        Assert.Null(db.Store.FindPost(Sources.X, "1"));
        Assert.Null(db.Store.FindPost(Sources.X, "3"));
    }

    [Fact]
    public void 保存しなかったものは_90日で忘れる()
    {
        using var db = new TestDb();
        db.Store.RecordPosts([Post(Sources.X, "1")]);
        db.Clock.Now += TimeSpan.FromDays(91);
        db.Store.RecordPosts([Post(Sources.X, "2")]);
        Assert.Null(db.Store.FindPost(Sources.X, "1"));
        Assert.NotNull(db.Store.FindPost(Sources.X, "2"));
    }

    [Fact]
    public void 読めない記録は_ないものとして扱う()
    {
        Assert.Null(SitePost.FromJson("{}"));
        Assert.Null(SitePost.FromJson("壊れた"));
    }

    [Fact]
    public void 長い文は_題名では切る()
    {
        var title = Post(Sources.X, "1", "改行の\n\nある  文" + new string('あ', 300)).Title;
        Assert.StartsWith("@sample 改行の ある 文あ", title);
        Assert.True(title.Length < 170, title);
    }

    [Theory]
    [InlineData(Sources.X, "1900000000000000001", "1900000000000000001")]
    [InlineData(Sources.Misskey, "note00000001@misskey.io", "note00000001")]
    public void 作者のフォルダーに保存し_何枚もある投稿は_ひとまとまりで移せる(string source, string id, string inName)
    {
        using var db = new TestDb();
        db.Store.SetSetting(SettingKeys.SaveFolder, Path.Combine(db.Folder, "save"));
        var folder = CreatorFolders.FolderOf(db.Store, source, id, "架空の絵描き")!;
        Assert.Equal(Path.Combine(db.Folder, "save", "@tmp", "架空の絵描き"), folder);
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { $"20261230-{inName}_1.jpg", $"20261230-{inName}_2.mp4", $"20261230-{inName}0_1.jpg", $"20261230-{inName}_1.jpg.part" })
            File.WriteAllText(Path.Combine(folder, name), "x");
        Assert.Equal([$"20261230-{inName}_1.jpg", $"20261230-{inName}_2.mp4"],
            CreatorFolders.WorkFiles(source, id, Path.Combine(folder, $"20261230-{inName}_1.jpg")).Select(p => Path.GetFileName(p)!).Order());
    }
}
