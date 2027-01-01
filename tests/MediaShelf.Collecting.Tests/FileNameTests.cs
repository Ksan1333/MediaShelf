namespace MediaShelf.Collecting.Tests;

public class FileNameTests
{
    [Theory]
    [InlineData("Some Title - Rule34Video", "Some Title")]
    [InlineData("作品名 | Hitomi.la", "作品名")]
    [InlineData("a<b>c:d\"e/f\\g|h?i*j", "a_b_c_d_e_f_g_h_i_j")]
    [InlineData("  複数   空白\tと末尾の点...  ", "複数 空白 と末尾の点")]
    [InlineData(null, "")]
    public void タイトルをファイル名に使える形にする(string? title, string expected) =>
        Assert.Equal(expected, FileNames.Sanitize(title));

    [Fact]
    public void ファイル名はタイトルで_なければ作品ID()
    {
        Assert.Equal("Title.mp4", FileNames.Titled("Title", "42", ".mp4"));
        Assert.Equal("a_b.zip", FileNames.Titled("a/b", "7", "zip"));
        Assert.Equal("7.zip", FileNames.Titled(" ", "7", ".zip"));
        Assert.True(FileNames.Sanitize(new string('x', 500)).Length <= 120);
    }

    [Fact]
    public void 何枚かに分かれる作品は_どれかのファイル名が使われていれば元に番号を付ける()
    {
        using var db = new TestDb();
        IEnumerable<string> Pages(string b) => [b + "_p0.jpg", b + "_p1.png"];
        Assert.Equal("絵", FileNames.UniqueBase(db.Folder, "絵", Pages));
        File.WriteAllText(Path.Combine(db.Folder, "絵_p1.png"), "");
        Assert.Equal("絵 (2)", FileNames.UniqueBase(db.Folder, "絵", Pages));
        File.WriteAllText(Path.Combine(db.Folder, "絵 (2)_p0.jpg"), "");
        Assert.Equal("絵 (3)", FileNames.UniqueBase(db.Folder, "絵", Pages));
        // 拡張子だけ違うファイル（別の作品の「投稿_1.png」と「投稿_1.gif」）も同じ名前とみなす
        File.WriteAllText(Path.Combine(db.Folder, "投稿_1.png"), "");
        Assert.Equal("投稿 (2)", FileNames.UniqueBase(db.Folder, "投稿", b => [b + "_1.gif"]));
        Assert.Equal("投稿2", FileNames.UniqueBase(db.Folder, "投稿2", b => [b + "_1.gif"]));
        Assert.Equal("x", FileNames.UniqueBase(Path.Combine(db.Folder, "まだない"), "x", b => [b + ".jpg"]));
    }

    [Fact]
    public void 同名ファイルがあれば番号を付ける()
    {
        using var db = new TestDb();
        var path = Path.Combine(db.Folder, "a.mp4");
        Assert.Equal(path, FileNames.Unique(path));
        File.WriteAllText(path, "");
        Assert.Equal(Path.Combine(db.Folder, "a (2).mp4"), FileNames.Unique(path));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("| Hitomi.la", true)]
    [InlineData("ID 3000001", true)]
    [InlineData("3000001", true)]
    [InlineData("架空の本 | Hitomi.la", false)]
    [InlineData("12345678", false)]
    public void 題名がまだ分からないものを見分ける(string? title, bool nameless) => Assert.Equal(nameless, FileNames.IsNameless(title, "3000001"));

    [Fact]
    public void 提供元ごとの保存先がなければ共通の保存先を使う()
    {
        using var db = new TestDb();
        Assert.Null(FileNames.ResolveFolder(db.Store, Sources.Hitomi));
        db.Store.SetSetting(SettingKeys.SaveFolder, P.Of("共通"));
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Rule34Video), P.Of("R34"));
        Assert.Equal(P.Of("R34"), FileNames.ResolveFolder(db.Store, Sources.Rule34Video));
        Assert.Equal(P.Of("共通"), FileNames.ResolveFolder(db.Store, Sources.Hitomi));
        // 実際の保存先は、その下のサイト名のフォルダ
        Assert.Equal(P.Of("R34", "rule34video"), FileNames.ResolveSaveFolder(db.Store, Sources.Rule34Video));
        Assert.Equal(P.Of("共通", "hitomi.la"), FileNames.ResolveSaveFolder(db.Store, Sources.Hitomi));
        Assert.Equal(P.Of("共通", "pawchive"), FileNames.ResolveSaveFolder(db.Store, Sources.Pawchive));
        Assert.Equal(P.Of("共通"), FileNames.ResolveSaveFolder(db.Store, Sources.YouTube));
    }

    [Fact]
    public void 保存先がすでにサイト名のフォルダなら二重にしない()
    {
        Assert.Equal(P.Of("hitomi.la"), FileNames.SiteFolder(P.Of("hitomi.la"), Sources.Hitomi));
        var withSeparator = P.Of("Hitomi.LA") + Path.DirectorySeparatorChar;
        Assert.Equal(withSeparator, FileNames.SiteFolder(withSeparator, Sources.Hitomi));
        Assert.Equal(P.Of("漫画", "hitomi.la"), FileNames.SiteFolder(P.Of("漫画"), Sources.Hitomi));
    }
}
