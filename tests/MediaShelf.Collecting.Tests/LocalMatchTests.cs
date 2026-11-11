namespace MediaShelf.Collecting.Tests;

public class LocalMatchTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "md-local-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    string Touch(params string[] parts)
    {
        var p = Path.Combine([root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, "");
        return p;
    }

    List<LocalMatch> Run(string template, params (string Id, string? Title, string[] Lists)[] videos) =>
        LocalLibrary.Match(videos.Select(v => (v.Id, v.Title, (IReadOnlyList<string>)v.Lists)), root, LocalLibrary.ScanFiles(root), template);

    [Fact]
    public void 動画IDがファイル名にあれば別のフォルダでも一致()
    {
        var f = Touch("別のリスト", "なにか [abcdefghijk].webm");
        var m = Assert.Single(Run("%(title)s.%(ext)s", ("abcdefghijk", "全然違う", ["BGM"])));
        Assert.Equal(f, m.Path);
        Assert.True(m.ById);
    }

    [Fact]
    public void タイトルだけのテンプレートは_ytdlpの全角置き換えを無視して比べる()
    {
        var f = Touch("作業用_ BGM_", "Q＆A： what？ ⧸ part 1.mp4");
        var m = Assert.Single(Run("%(title)s.%(ext)s", ("aaaaaaaaaaa", "Q&A: what? / part 1", ["作業用: BGM?"])));
        Assert.Equal(f, m.Path);
        Assert.False(m.ById);
    }

    [Fact]
    public void タイトル一致は再生リストのフォルダの中だけ()
    {
        Touch("別のリスト", "Intro.mp4");
        Assert.Empty(Run("%(title)s.%(ext)s", ("aaaaaaaaaaa", "Intro", ["BGM"])));
    }

    [Fact]
    public void 投稿日や投稿者は何でもよいものとして比べる()
    {
        Touch("BGM", "2024-01-02 someone - Song.mkv");
        Assert.Single(Run("%(upload_date>%Y-%m-%d)s %(uploader)s - %(title)s.%(ext)s", ("aaaaaaaaaaa", "Song", ["BGM"])));
        Assert.Empty(Run("%(upload_date>%Y-%m-%d)s %(uploader)s - %(title)s.%(ext)s", ("aaaaaaaaaaa", "Song 2", ["BGM"])));
    }

    [Fact]
    public void 途中のファイルや作業フォルダは数えない()
    {
        Touch("BGM", "Song.mp4.part");
        Touch("BGM", ".mediadesk-tmp", "aaaaaaaaaaa", "Song [aaaaaaaaaaa].mp4");
        Assert.Empty(Run("%(title)s.%(ext)s", ("aaaaaaaaaaa", "Song", ["BGM"])));
    }

    [Fact]
    public void 保存履歴に書き足す_重複と改行()
    {
        var path = Path.Combine(root, "youtube-archive.txt");
        Directory.CreateDirectory(root);
        File.WriteAllText(path, "youtube aaaaaaaaaaa");
        Assert.Equal(1, ArchiveFile.AppendYouTubeIds(path, ["aaaaaaaaaaa", "bbbbbbbbbbb", "bbbbbbbbbbb"]));
        Assert.Equal(["aaaaaaaaaaa", "bbbbbbbbbbb"], ArchiveFile.ReadYouTubeIds(path).Order());
        Assert.Equal(0, ArchiveFile.AppendYouTubeIds(path, ["bbbbbbbbbbb"]));
    }
}
