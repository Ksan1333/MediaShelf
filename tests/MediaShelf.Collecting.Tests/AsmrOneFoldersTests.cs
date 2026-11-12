namespace MediaShelf.Collecting.Tests;

/// <summary>ASMR Online の保存を終えたときのフォルダの片づけ（2026-11-12）。名前はすべて架空。</summary>
public sealed class AsmrOneFoldersTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "MediaShelfAsmrOneFolders", Guid.NewGuid().ToString("N"));

    static readonly string[] Files = [@"本編\01_架空のトラック.mp3", @"本編\02_架空のトラック.mp3", "架空の説明.txt"];

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    void Write(string relative)
    {
        var path = Path.Combine(dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    [Fact]
    public void Duplicates_AreTheOtherFoldersOfTheSameWork_WithOrWithoutNumbers()
    {
        Write(@"架空の作品\本編\01_架空のトラック.mp3");                 // 中断した最初の保存
        Write(@"架空の作品 (1)\本編\02_架空のトラック.mp3.part");          // 取りかけ
        Write(@"架空の作品(3)\thumbnail.jpg");                             // サムネイルだけ置いたもの
        Write(@"架空の作品 (2)\本編\01_架空のトラック.mp3");               // 今回の保存（残す）
        Write(@"架空の作品 (4)\本編\01_架空のトラック.mp3");
        Write(@"架空の作品 (4)\自分で足したメモ.txt");                      // ほかのファイルがある: 消さない
        Write(@"架空の作品 その2\本編\01_架空のトラック.mp3");             // 別の名前: 消さない

        var found = AsmrOneFolders.Duplicates(dir, "架空の作品", Path.Combine(dir, "架空の作品 (2)"), Files)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(["架空の作品", "架空の作品 (1)", "架空の作品(3)"], found);
    }

    [Fact]
    public void HasNoImage_LooksInsideSubfolders()
    {
        Write(@"a\本編\01.mp3");
        Write(@"b\本編\01.mp3");
        Write(@"b\おまけ\イラスト.PNG");

        Assert.True(AsmrOneFolders.HasNoImage(Path.Combine(dir, "a")));
        Assert.False(AsmrOneFolders.HasNoImage(Path.Combine(dir, "b")));
    }

    [Theory]
    [InlineData("https://api.example.invalid/api/cover/1000001.jpg?type=main", "thumbnail.jpg")]
    [InlineData("https://api.example.invalid/cover/1000001.WEBP", "thumbnail.webp")]
    [InlineData("https://api.example.invalid/api/cover/1000001?type=main", "thumbnail.jpg")]
    public void ThumbnailPath_TakesTheExtensionFromTheUrl(string url, string expected) =>
        Assert.Equal(Path.Combine(dir, expected), AsmrOneFolders.ThumbnailPath(dir, url));
}
