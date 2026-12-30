using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>
/// 新着の整理でよく消す作者（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害するとかの仕組みが欲しい」）。名前はすべて架空。
/// </summary>
public class AuthorVerdictTests
{
    const string Tmp = @"E:\Library\@tmp\";

    /// <summary>Pawchive の架空の作者（ID は patreon.番号）の作品を保存したことにする。</summary>
    static string Save(TestDb db, int author, int work, string? name = null)
    {
        var path = $@"{Tmp}{name ?? "架空の作者" + author}\20261230-作品{work}_1.jpg";
        db.Store.RecordSaved(Sources.Pawchive, $"patreon.{author}.{work}", null, $"作品{work}", path);
        return path;
    }

    static AuthorVerdict? StopOf(TestDb db, int author) => db.Store.StopOf(Sources.Pawchive, $"patreon.{author}.999", null, pageRead: false);

    [Fact]
    public void 三件消したら_その作者の次の作品を止める()
    {
        using var db = new TestDb();
        Assert.Empty(db.Store.RecordVerdicts([Save(db, 1, 1)], kept: false));
        Assert.Empty(db.Store.RecordVerdicts([Save(db, 1, 2)], kept: false));
        Assert.Null(StopOf(db, 1));

        var stopped = Assert.Single(db.Store.RecordVerdicts([Save(db, 1, 3)], kept: false));

        Assert.Equal(("架空の作者1", 3, 0), (stopped.Name, stopped.Deleted, stopped.Kept));
        Assert.Equal("「架空の作者1」は、新着の整理で 3 件をすべて消した作者です", StopOf(db, 1)!.Reason);
        Assert.Null(StopOf(db, 2)); // ほかの作者は止めない
        Assert.Empty(db.Store.RecordVerdicts([Save(db, 1, 4)], kept: false)); // 知らせるのは、止めることになったときだけ
    }

    [Theory]
    [InlineData(7, 3, true)]
    [InlineData(6, 3, false)]
    [InlineData(2, 0, false)]
    [InlineData(0, 5, false)]
    public void 消した割合が低い作者は_止めない(int deleted, int kept, bool stops)
    {
        using var db = new TestDb();
        db.Store.RecordVerdicts([.. Enumerable.Range(0, deleted).Select(i => Save(db, 1, i))], kept: false);
        db.Store.RecordVerdicts([.. Enumerable.Range(100, kept).Select(i => Save(db, 1, i))], kept: true);

        Assert.Equal(stops, StopOf(db, 1) is not null);
        var verdict = db.Store.VerdictOf(Sources.Pawchive, "patreon.1");
        Assert.Equal((deleted, kept), (verdict.Deleted, verdict.Kept));
    }

    [Fact]
    public void 元に戻したら_数えない()
    {
        using var db = new TestDb();
        var paths = Enumerable.Range(1, 3).Select(i => Save(db, 1, i)).ToList();
        db.Store.RecordVerdicts(paths, kept: false);
        Assert.NotNull(StopOf(db, 1));

        db.Store.RecordVerdicts([paths[0].ToUpperInvariant()], kept: null);

        Assert.Null(StopOf(db, 1));
        Assert.Equal(2, db.Store.VerdictOf(Sources.Pawchive, "patreon.1").Total);
        db.Store.RecordVerdicts([paths[1]], kept: true); // 同じ作品は、あとから決めたほう
        Assert.Equal((1, 1), (db.Store.VerdictOf(Sources.Pawchive, "patreon.1").Deleted, db.Store.VerdictOf(Sources.Pawchive, "patreon.1").Kept));
    }

    [Fact]
    public void フォルダーを消したら_中に保存した作品を全部数える()
    {
        using var db = new TestDb();
        foreach (var i in Enumerable.Range(1, 4)) Save(db, 1, i);
        Save(db, 2, 1, "架空の作者10"); // 名前の頭が同じ、隣のフォルダー

        db.Store.RecordVerdicts([Tmp + "架空の作者1\\"], kept: false);

        Assert.Equal(4, db.Store.VerdictOf(Sources.Pawchive, "patreon.1").Deleted);
        Assert.Equal(0, db.Store.VerdictOf(Sources.Pawchive, "patreon.2").Deleted);
    }

    [Fact]
    public void 登録した作者は_止めない()
    {
        using var db = new TestDb();
        db.Store.RecordVerdicts([.. Enumerable.Range(1, 5).Select(i => Save(db, 1, i))], kept: false);
        Assert.NotNull(StopOf(db, 1));

        db.Store.SaveCreator(null, new("架空の作者1", null, false, [], [CreatorAccounts.FromId(Sources.Pawchive, "patreon.1")!]));

        Assert.Null(StopOf(db, 1));
        Assert.Empty(db.Store.GetStoppedAuthors());
    }

    [Fact]
    public void 自分で選んだほうを使い_設定を切ると止めない()
    {
        using var db = new TestDb();
        db.Store.RecordVerdicts([.. Enumerable.Range(1, 5).Select(i => Save(db, 1, i))], kept: false);

        db.Store.SetAuthorRule(Sources.Pawchive, "patreon.1", stop: false);
        db.Store.SetAuthorRule(Sources.Pawchive, "patreon.2", stop: true);

        Assert.Null(StopOf(db, 1));
        Assert.Equal("この作者は、保存しないことにした作者です", StopOf(db, 2)!.Reason); // 名前が分からない
        db.Store.SetAuthorRule(Sources.Pawchive, "patreon.2", stop: true, "架空の作者2");
        Assert.Equal("「架空の作者2」は、保存しないことにした作者です", StopOf(db, 2)!.Reason);
        Assert.Equal([("patreon.2", true), ("patreon.1", false)], db.Store.GetStoppedAuthors().Select(v => (v.AccountId, v.Stops)));
        db.Store.SetAuthorRule(Sources.Pawchive, "patreon.1", stop: null);
        Assert.NotNull(StopOf(db, 1));

        db.Store.SetSetting(SettingKeys.StopOftenDeleted, "false");
        Assert.Null(StopOf(db, 1));
        Assert.Null(StopOf(db, 2));
        Assert.Empty(db.Store.RecordVerdicts([.. Enumerable.Range(1, 3).Select(i => Save(db, 3, i))], kept: false)); // 数えるだけで、知らせない
        Assert.Equal(3, db.Store.VerdictOf(Sources.Pawchive, "patreon.3").Deleted);
    }

    [Fact]
    public void 数で決まるのと同じほうを選んだら_選んだ印を残さない()
    {
        using var db = new TestDb();
        db.Store.RecordVerdicts([.. Enumerable.Range(1, 5).Select(i => Save(db, 1, i))], kept: false);
        AuthorVerdict Author() => db.Store.VerdictOf(Sources.Pawchive, "patreon.1");

        db.Store.ChooseAuthor(Author(), stop: false);
        Assert.Equal((false, false), (Author().Rule, Author().Stops));
        db.Store.ChooseAuthor(Author(), stop: true);
        Assert.Equal((null, true), (Author().Rule, Author().Stops));

        // このあと残すようになったら、止めなくなる
        db.Store.RecordVerdicts([.. Enumerable.Range(11, 5).Select(i => Save(db, 1, i))], kept: true);
        Assert.False(Author().Stops);
    }

    static string SaveVideo(TestDb db, int id, params string[] accounts)
    {
        var path = $@"{Tmp}架空の人\架空の動画 [rule34video-{id}].mp4";
        db.Store.RecordItemAccounts(Sources.Rule34Video, accounts.Select(a => ($"{id}", a, (string?)null, (string?)null, (string?)null)));
        db.Store.RecordSaved(Sources.Rule34Video, $"{id}", null, null, path);
        return path;
    }

    [Fact]
    public void 投稿者は_作者が分かっていれば数えず_ページを読むまで止めない()
    {
        using var db = new TestDb();
        foreach (var i in Enumerable.Range(1, 3)) db.Store.RecordVerdicts([SaveVideo(db, i, "artists/sample-artist", "members/100")], kept: false);
        Assert.Equal((3, 0), (db.Store.VerdictOf(Sources.Rule34Video, "artists/sample-artist").Deleted, db.Store.VerdictOf(Sources.Rule34Video, "members/100").Deleted));

        // 作者の分からない動画だけを投稿する人
        foreach (var i in Enumerable.Range(11, 3)) db.Store.RecordVerdicts([SaveVideo(db, i, "members/200")], kept: false);
        db.Store.RecordItemAccounts(Sources.Rule34Video, [("21", "members/200", null, null, null)]);
        Assert.Null(db.Store.StopOf(Sources.Rule34Video, "21", null, pageRead: false));
        Assert.NotNull(db.Store.StopOf(Sources.Rule34Video, "21", null, pageRead: true));
        // ページを読んだら、別の作者の動画だった
        db.Store.RecordItemAccounts(Sources.Rule34Video, [("21", "artists/another-artist", null, null, null)]);
        Assert.Null(db.Store.StopOf(Sources.Rule34Video, "21", null, pageRead: true));
    }

    [Fact]
    public void 作者が何人もいる作品は_全員が止める作者のときだけ止める()
    {
        using var db = new TestDb();
        foreach (var i in Enumerable.Range(1, 3)) db.Store.RecordVerdicts([SaveVideo(db, i, "artists/sample-artist")], kept: false);
        db.Store.RecordItemAccounts(Sources.Rule34Video, [("9", "artists/sample-artist", null, null, null), ("9", "artists/liked-artist", null, null, null)]);
        Assert.Null(db.Store.StopOf(Sources.Rule34Video, "9", null, pageRead: true));
        db.Store.SetAuthorRule(Sources.Rule34Video, "artists/liked-artist", stop: true);
        Assert.NotNull(db.Store.StopOf(Sources.Rule34Video, "9", null, pageRead: true));
    }

    [Fact]
    public void 作者のフォルダーに分けないサイトは_数えない()
    {
        using var db = new TestDb();
        db.Store.RecordItemAccounts(Sources.Dlsite, [("RJ01000001", "RG00001", null, null, null)]);
        db.Store.RecordSaved(Sources.Dlsite, "RJ01000001", null, null, Tmp + @"架空のサークル\RJ01000001");
        Assert.Empty(db.Store.RecordVerdicts([Tmp + @"架空のサークル\RJ01000001"], kept: false));
        Assert.Equal(0, db.Store.VerdictOf(Sources.Dlsite, "RG00001").Total);
        Assert.Null(db.Store.StopOf(Sources.Dlsite, "RJ01000001", null, pageRead: true));
    }

    [Fact]
    public void これまでの整理は_最後に決めたほうを数え_今もあるものと覚えてあるものは変えない()
    {
        using var db = new TestDb();
        var at = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var paths = Enumerable.Range(1, 4).Select(i => Save(db, 1, i)).ToList();
        var back = Path.Combine(db.Folder, "@tmp", "架空の作者1", "戻した_1.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(back)!);
        File.WriteAllText(back, "x");
        db.Store.RecordSaved(Sources.Pawchive, "patreon.1.5", null, null, back);
        db.Store.RecordVerdicts([paths[3]], kept: true);

        var count = db.Store.ImportVerdicts([(paths[0], false, at), (paths[1], true, at), (paths[1], false, at.AddDays(1)), (paths[2], false, at), (paths[2], true, at.AddDays(1)),
            (paths[3], false, at), (back, false, at), (@"E:\Library\@tmp\ほかの物.jpg", false, at)]);

        Assert.Equal(3, count);
        var verdict = db.Store.VerdictOf(Sources.Pawchive, "patreon.1");
        Assert.Equal((2, 2), (verdict.Deleted, verdict.Kept));
    }

    [Theory]
    [InlineData(@"E:\Library\@tmp\架空の作者\a.jpg", "架空の作者")]
    [InlineData(@"E:\Library\@tmp\架空の作者\投稿\a.jpg", "架空の作者")]
    [InlineData(@"E:\Library\@tmp\a.jpg", null)]
    [InlineData(@"E:\Library\作者^架空の作者\a.jpg", null)]
    [InlineData(null, null)]
    public void 一時のフォルダーの名前を_作者の表示名にする(string? path, string? name) => Assert.Equal(name, CreatorFolders.SiteNameIn(Sources.Pawchive, path));

    [Fact]
    public void 作者の分からないときのフォルダーは_名前にしない() =>
        Assert.Null(CreatorFolders.SiteNameIn(Sources.Pawchive, $@"E:\Library\@tmp\{FileNames.SiteFolderName(Sources.Pawchive)}\a.jpg"));
}
