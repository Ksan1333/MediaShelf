using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 入れる先へ移すときの検査（§5.11 ①②。v0.81.0 で移動先プリセット・移動の計画を消し、入れる先の検査だけにした）。
/// 移す先の最終パスを作って検査するだけで、ファイルは動かさない。
/// </summary>
public sealed class MovePreviewTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _rootPath;

    public MovePreviewTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin(), new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private WorkSummary Work(string sourcePath) => _library.ListWorks().Single(w => w.SourcePath == sourcePath);

    private MovePreview PreviewOf(WorkSummary work, string folder, string? newFolder = null) =>
        _library.PreviewMoveTo(work, _rootId, folder, _library.GetRoots(), newFolder);

    [Fact]
    public void Preview_MovesAccompanyingFiles_AndRefusesToOverwrite()
    {
        var video = Work(@"10_video\星見サークル; 夜明けの記録.mp4");

        var preview = PreviewOf(video, "20_anime");
        Assert.True(preview.IsValid, preview.Error);
        Assert.Equal(2, preview.Moves.Count); // 字幕も一緒に
        Assert.EndsWith(@"20_anime\星見サークル; 夜明けの記録.ja.srt", preview.Moves[1].To);
        Assert.False(preview.CrossVolume);

        File.WriteAllText(Path.Combine(_rootPath, "20_anime", "星見サークル; 夜明けの記録.ja.srt"), "x");
        var blocked = PreviewOf(video, "20_anime");
        Assert.False(blocked.IsValid);
        Assert.Contains("同じ名前", blocked.Error);
    }

    [Fact]
    public void Preview_StopsWhenAlreadyThere_AndPutsANewFolderInsideTheDestination()
    {
        var video = Work(@"10_video\ABC-123 架空の品番作品 (1).mp4");
        Assert.Equal("すでに移動先にあります", PreviewOf(video, "10_video").Error);

        // v0.81.0: 「新しいフォルダーを作って入れる」は入れる先の中に作る。名前に使えない文字は止める
        var manga = Work(@"30_manga\架空作者 (架空サークル)\202401 架空のまんが 第1巻.zip");
        var inNew = PreviewOf(manga, "20_anime", "架空のまんが");
        Assert.True(inNew.IsValid, inNew.Error);
        Assert.Equal(Path.Combine(_rootPath, "20_anime", "架空のまんが", "202401 架空のまんが 第1巻.zip"), inNew.To);
        Assert.Contains("使えません", PreviewOf(manga, "20_anime", "a:b").Error);
    }

    [Fact]
    public void Planner_RejectsOfflineDrives_BadNames_AndOverlappingTargets()
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("作品のドライブ", MovePlanner.Plan(null, "a.mp4", WorkUnit.File, [], _rootPath, null, claimed).Error);
        Assert.Contains("移動先のドライブ", MovePlanner.Plan(_rootPath, "a.mp4", WorkUnit.File, [], null, null, claimed).Error);
        Assert.Contains("使えません", MovePlanner.Plan(_rootPath, @"10_video\ABC-123 架空の品番作品 (1).mp4", WorkUnit.File, [],
            Path.Combine(_rootPath, "20_anime"), "a:b", claimed).Error);

        Directory.CreateDirectory(_temp.Combine("other"));
        File.WriteAllText(_temp.Combine("other", "same.mp4"), "1");
        Directory.CreateDirectory(_temp.Combine("other2"));
        File.WriteAllText(_temp.Combine("other2", "same.mp4"), "2");
        var dest = _temp.Combine("dest");
        Assert.True(MovePlanner.Plan(_temp.Combine("other"), "same.mp4", WorkUnit.File, [], dest, null, claimed).IsValid);
        Assert.Contains("重なります", MovePlanner.Plan(_temp.Combine("other2"), "same.mp4", WorkUnit.File, [], dest, null, claimed).Error);
    }
}
