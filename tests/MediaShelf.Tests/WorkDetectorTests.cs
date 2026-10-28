using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class WorkDetectorTests
{
    /// <summary>"a\b\c.mp4" 形式のパス一覧から走査ツリーを作る。</summary>
    private static ScannedDirectory Tree(params string[] paths) => Tree(paths.Select(p => (p, (ZipSummary?)null)).ToArray());

    private static ScannedDirectory Tree(params (string Path, ZipSummary? Zip)[] files)
    {
        var root = new ScannedDirectory("", "root");
        foreach (var (path, zip) in files)
        {
            var parts = path.Split('\\');
            var dir = root;
            for (var i = 0; i < parts.Length - 1; i++)
            {
                var next = dir.Directories.FirstOrDefault(d => d.Name == parts[i]);
                if (next is null)
                {
                    next = new ScannedDirectory(string.Join('\\', parts[..(i + 1)]), parts[i]);
                    dir.Directories.Add(next);
                }
                dir = next;
            }
            dir.Files.Add(new ScannedFile(path, parts[^1], 100, DateTime.UtcNow, FileClassifier.Classify(parts[^1]), zip));
        }
        return root;
    }

    private static WorkCandidate Single(IReadOnlyList<WorkCandidate> works, string sourcePath) =>
        Assert.Single(works, w => w.SourcePath == sourcePath);

    [Fact]
    public void VideoFile_WithSidecars()
    {
        var works = WorkDetector.Detect(Tree(
            @"v\clip [abc].mp4", @"v\clip [abc].info.json", @"v\clip [abc].webp", @"v\clip [abc].ja.srt", @"v\other.mp4"));

        Assert.Equal(2, works.Count);
        var clip = Single(works, @"v\clip [abc].mp4");
        Assert.Equal((MediaKind.Video, WorkUnit.File, "clip [abc]"), (clip.Kind, clip.Unit, clip.Title));
        Assert.Equal([AssetRole.Video, AssetRole.Cover, AssetRole.Subtitle, AssetRole.Metadata], clip.Assets.Select(a => a.Role).Order());
    }

    [Fact]
    public void AudioWorkFolder_ByTrackNumbers()
    {
        var works = WorkDetector.Detect(Tree(@"voice\作品\01 a.mp3", @"voice\作品\02 b.mp3", @"voice\作品\cover.jpg"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder, @"voice\作品"), (work.Kind, work.Unit, work.SourcePath));
        Assert.Contains(work.Assets, a => a.Role == AssetRole.Cover);
    }

    [Fact]
    public void AudioWorkFolder_ByRjNameAndFormatSubfolder()
    {
        var works = WorkDetector.Detect(Tree(@"[RJ01234567] 作品\mp3\はじまり.mp3", @"[RJ01234567] 作品\mp3\おわり.mp3", @"[RJ01234567] 作品\表紙.png"));

        var work = Assert.Single(works);
        Assert.Equal(MediaKind.Audio, work.Kind);
        Assert.Equal("[RJ01234567] 作品", work.SourcePath);
    }

    [Fact]
    public void DatePrefixedAudio_StaysSingleFiles()
    {
        // P8 の日付（8 桁）はトラック番号とみなさない
        var works = WorkDetector.Detect(Tree(@"11 音楽\20230819-曲A.mp3", @"11 音楽\20230820-曲B.mp3"));

        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal((MediaKind.Audio, WorkUnit.File), (w.Kind, w.Unit)));
    }

    [Fact]
    public void RjFolderContainingVideo_IsNotAudio()
    {
        // P14: RJ という名前だけで種類を決めない
        var works = WorkDetector.Detect(Tree(@"RJ01234567\本編.mp4", @"RJ01234567\おまけ.mp4"));

        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal(MediaKind.Video, w.Kind));
    }

    [Fact]
    public void GameFolder_WrapperBecomesWork()
    {
        var works = WorkDetector.Detect(Tree(@"50_game\作品 [RJ01234567] v1.2\作品\Game.exe", @"50_game\作品 [RJ01234567] v1.2\作品\data\a.png"));

        var work = Assert.Single(works);
        Assert.Equal((MediaKind.Game, WorkUnit.Folder, @"50_game\作品 [RJ01234567] v1.2"), (work.Kind, work.Unit, work.SourcePath));
        Assert.Contains(work.Assets, a => a.Role == AssetRole.Executable);
    }

    [Fact]
    public void UnrelatedParent_IsNotTreatedAsWrapper()
    {
        var works = WorkDetector.Detect(Tree(@"games\作品\Game.exe"));

        Assert.Equal(@"games\作品", Assert.Single(works).SourcePath);
    }

    [Fact]
    public void CategoryFolder_WithSingleGame_IsNotItselfAWork()
    {
        var works = WorkDetector.Detect(Tree(@"50_game\作品\Game.exe"));

        Assert.Equal(@"50_game\作品", Assert.Single(works).SourcePath);
    }

    [Fact]
    public void Zip_ClassifiedByContents()
    {
        var works = WorkDetector.Detect(Tree(
            (@"m\book.zip", new ZipSummary(3, 3, 0, 0, 0, 0)),
            (@"m\trial.zip", new ZipSummary(2, 0, 1, 0, 0, 0)),
            (@"m\docs.zip", new ZipSummary(5, 1, 0, 0, 0, 0)),
            (@"m\broken.zip", null)));

        Assert.Equal(MediaKind.Manga, Single(works, @"m\book.zip").Kind);
        Assert.Equal(MediaKind.Game, Single(works, @"m\trial.zip").Kind);
        Assert.True(Single(works, @"m\docs.zip").NeedsReview);
        Assert.True(Single(works, @"m\broken.zip").NeedsReview);
    }

    [Fact]
    public void Pdf_IsManga() =>
        Assert.Equal(MediaKind.Manga, Assert.Single(WorkDetector.Detect(Tree(@"m\本.pdf"))).Kind);

    [Fact]
    public void ImageFolder_IsImageSet_ButCameraAndAtFoldersArePhotos()
    {
        var works = WorkDetector.Detect(Tree(
            @"pic\CG集\001.png", @"pic\CG集\002.png", @"pic\CG集\差分\003.png",
            @"pic\旅行\20240101_120000_1.jpg", @"pic\旅行\20240101_120001_2.jpg",
            @"pic\@gif\a.gif", @"pic\@gif\b.gif"));

        var set = Single(works, @"pic\CG集");
        Assert.Equal((MediaKind.Image, WorkUnit.Folder, 3), (set.Kind, set.Unit, set.Assets.Count));
        Assert.Equal(4, works.Count(w => w.Kind == MediaKind.Photo));
    }

    [Fact]
    public void RootItselfIsNeverAWork()
    {
        var works = WorkDetector.Detect(Tree(@"01 a.mp3", @"02 b.mp3"));

        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal(WorkUnit.File, w.Unit));
    }

    [Fact]
    public void AssetsAreInNaturalOrder()
    {
        var work = Assert.Single(WorkDetector.Detect(Tree(@"作品\10.mp3", @"作品\2.mp3", @"作品\1.mp3")));
        Assert.Equal([@"作品\1.mp3", @"作品\2.mp3", @"作品\10.mp3"], work.Assets.Select(a => a.RelativePath));
    }
}
