namespace MediaShelf.Collecting.Tests;

/// <summary>保存の途中で残ったファイルの片付け（2026-11-11）。名前はすべて架空。</summary>
public sealed class PartialFilesTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "MediaShelfPartialFiles", Guid.NewGuid().ToString("N"));

    public PartialFilesTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    string Write(string relative, DateTime written)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        File.SetLastWriteTime(path, written);
        return path;
    }

    [Fact]
    public void Cleanup_DeletesOldPartFiles_ButKeepsRecentKeptAndOtherFiles()
    {
        var started = DateTime.Now;
        var old = started.AddHours(-2);
        var stale = Write(@"作者^架空の作家\架空の作品.mp4.part", old);
        var hidden = Write(@"作者^架空の作家\.RJ000001-1.part", old);
        var recent = Write(@"ほかのアプリ.zip.part", started.AddMinutes(-3)); // まだ書いているかもしれない
        var kept = Write(@"youtube\架空の動画.f137.mp4.part", old);
        var finished = Write(@"作者^架空の作家\架空の作品.mp4", old);
        var archive = Write(@"架空の書庫.part1.rar", old); // 「.part」で終わらないものは触らない

        var count = PartialFiles.Cleanup([dir, dir + "\\"], started, file => file.Contains(@"\youtube\"));

        Assert.Equal(2, count);
        Assert.False(File.Exists(stale));
        Assert.False(File.Exists(hidden));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(kept));
        Assert.True(File.Exists(finished));
        Assert.True(File.Exists(archive));
    }

    [Fact]
    public void Cleanup_SkipsMissingFolders() =>
        Assert.Equal(0, PartialFiles.Cleanup([Path.Combine(dir, "ない"), ""], DateTime.Now));
}
