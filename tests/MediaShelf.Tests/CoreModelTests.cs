using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

public sealed class CoreModelTests
{
    [Theory]
    [InlineData("a.MP4", FileCategory.Video)]
    [InlineData("a.flac", FileCategory.Audio)]
    [InlineData("a.cbz", FileCategory.Archive)]
    [InlineData("a.exe", FileCategory.Executable)]
    [InlineData("a.lnk", FileCategory.Script)]
    [InlineData("a.ja.srt", FileCategory.Subtitle)]
    [InlineData("a.info.json", FileCategory.Metadata)]
    [InlineData("Desktop.ini", FileCategory.Ignored)]
    [InlineData("readme.txt", FileCategory.Other)]
    public void Classify(string name, FileCategory expected) => Assert.Equal(expected, FileClassifier.Classify(name));

    [Theory]
    [InlineData("game.exe", true)]
    [InlineData("setup.MSI", true)]
    [InlineData("run.bat", true)]
    [InlineData("site.url", true)]
    [InlineData("movie.mp4", false)]
    [InlineData("book.pdf", false)]
    public void LaunchBlocked(string name, bool blocked) => Assert.Equal(blocked, FileClassifier.IsLaunchBlocked(name));

    [Fact]
    public void NaturalOrder()
    {
        string[] names = ["10.mp3", "2.mp3", "1.mp3", "track 02", "Track 1", "a10b", "a2b", "01.mp3"];
        var sorted = names.Order(NaturalStringComparer.Instance).ToArray();
        // 同じ数値（01 と 1）は順序を固定するため文字列順で並べる
        Assert.Equal(["01.mp3", "1.mp3", "2.mp3", "10.mp3", "a2b", "a10b", "Track 1", "track 02"], sorted);
    }

    [Fact]
    public void EnumTextRoundTrip()
    {
        Assert.Equal("r18", EnumText.ToText(AgeRating.R18));
        Assert.Equal(MediaKind.Manga, EnumText.Parse<MediaKind>("manga"));
    }
}
