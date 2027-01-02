using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.52.0（2026-10-30 ユーザー指摘「ファンのやつはファイル名をもとにグルーピングしてほしい」）:
/// 形式を付けたあとの走査が途中で終わっても、次の起動でそのルートだけ走査し直して束ねる。
/// 枝番の英字・Windows の複製の印のある名前も同じ投稿にする。ファイル名はすべて架空。
/// </summary>
public sealed class RescanTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public RescanTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin(), new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = _temp.Combine("E", "Library");
        foreach (var name in new[]
                 {
                     "2024-08-11_架空の投稿_0.jpg", "2024-08-11_架空の投稿_1.jpg", "2024-08-11_架空の投稿_0 (1).jpg",
                     "架空の札F310a_3a.png", "架空の札F310a_4a.png", "架空の札F312_2a.png",
                 })
        {
            var path = Path.Combine(_rootPath, "5_fan", "架空作者", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, (byte)name.Length]);
        }
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private string RootId => _library.GetRoots().Single().Root.Id;

    private ViewSettingsStore Settings => new(_temp.Combine("data", "settings.json"));

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs(), settings: Settings));
        shell.Reload();
        return shell;
    }

    /// <summary>形式を付けたが、走査は終わらなかった（アプリを閉じた）状態。</summary>
    private void SetFormatWithoutScanning()
    {
        Thread.Sleep(20); // 走査の時刻より後にする
        _library.SetFolderSetting(new FolderSetting(RootId, "5_fan", null, null, FormatId: FolderFormats.FanPostsId));
    }

    [Fact]
    public async Task FormatSetButNotScanned_IsScannedOnTheNextStart_AndGroupsByName()
    {
        Assert.Equal(6, _library.ListWorks().Count); // 形式なし: 1 枚ずつ
        SetFormatWithoutScanning();
        var shell = Shell();
        Assert.Equal([RootId], shell.RootsNeedingRescan());

        await shell.ResumePendingRescansAsync();

        var works = _library.ListWorks().ToDictionary(w => w.SourcePath);
        Assert.Equal([@"5_fan\架空作者\2024-08-11_架空の投稿", @"5_fan\架空作者\架空の札F310a", @"5_fan\架空作者\架空の札F312"],
            works.Keys.Order(StringComparer.Ordinal));
        int Count(string path) => _library.ListContents(works[path], _library.GetRoots()).Entries!.Count;
        Assert.Equal(WorkUnit.Group, works[@"5_fan\架空作者\2024-08-11_架空の投稿"].Unit);
        Assert.Equal(3, Count(@"5_fan\架空作者\2024-08-11_架空の投稿")); // _0・_1・_0 (1)
        Assert.Equal(2, Count(@"5_fan\架空作者\架空の札F310a")); // _3a・_4a
        Assert.StartsWith("フォルダーの形式の変更を反映するため、「Library」を走査しました。走査完了", shell.StatusText);
        Assert.Empty(shell.RootsNeedingRescan());
        Assert.Null(Settings.Load().PendingRescans);

        // 次の起動では走査しない
        var scans = _library.GetRoots().Single().Root.LastScanAt;
        await Shell().ResumePendingRescansAsync();
        Assert.Equal(scans, _library.GetRoots().Single().Root.LastScanAt);
    }

    /// <summary>前の版で 1 枚ずつの作品になっている pixiv の作品は、起動のときに一度だけ、そのフォルダーだけを走査してまとめる。</summary>
    [Fact]
    public async Task PixivPages_ScannedOneByOneBefore_AreGroupedOnce()
    {
        var folder = Path.Combine(_rootPath, "4_picture", "作者^架空の絵師");
        Directory.CreateDirectory(folder);
        foreach (var page in new[] { 0, 1, 2 })
            File.WriteAllBytes(Path.Combine(folder, $"20260102-架空の絵_p{page}.jpg"), [1, 2, 3]);
        var store = new CatalogStore(new CatalogDatabase(_temp.Combine("data", "library.db")));
        store.ApplyScan(RootId, [.. new[] { 0, 1, 2 }.Select(i =>
        {
            var path = $@"4_picture\作者^架空の絵師\20260102-架空の絵_p{i}.jpg";
            return new WorkCandidate(path, WorkUnit.File, MediaKind.Image, "絵", "画像ファイル（1枚単位）", false, [new CandidateAsset(path, 3, DateTime.UtcNow, AssetRole.Image, 0)]);
        })], [], DateTime.UtcNow, scope: ["4_picture"]);
        var shell = Shell();
        var last = _library.GetRoots().Single().Root.LastScanAt;

        await shell.GroupSplitWorksOnceAsync();

        Assert.Equal(WorkUnit.Group, _library.ListWorks().Single(w => w.SourcePath.StartsWith("4_picture", StringComparison.Ordinal)).Unit);
        Assert.StartsWith("分かれていた作品を、1 つの作品にまとめました。", shell.StatusText);
        Assert.Equal(last, _library.GetRoots().Single().Root.LastScanAt); // ルート全体は走査しない
        Assert.Equal(ShellViewModel.CurrentPostRulesVersion, Settings.Load().PostRulesVersion);
    }

    /// <summary>版のフォルダーごとに 1 曲ずつの作品になっていた音声作品は、起動のときに一度だけまとめる。付けていたタグは残す（2026-12-25）。</summary>
    [Fact]
    public async Task AudioVersions_SplitIntoTracksBefore_AreGroupedOnce_AndKeepTheirTags()
    {
        Settings.Save(new ViewSettings(PostRulesVersion: 1));
        string[] files = [@"01_SEあり\０　はじまり.wav", @"01_SEあり\１　おわり SEあり.wav", @"02_SEなし\０　はじまり.wav", @"02_SEなし\１　おわり.wav", @"05_イラスト\１.png"];
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_rootPath, "6_voice", "架空の作品", file))!);
            File.WriteAllBytes(Path.Combine(_rootPath, "6_voice", "架空の作品", file), [1, 2, 3]);
        }
        var store = new CatalogStore(new CatalogDatabase(_temp.Combine("data", "library.db")));
        store.ApplyScan(RootId, [.. files.Select(f =>
        {
            var path = @"6_voice\架空の作品\" + f;
            var isImage = f.EndsWith(".png", StringComparison.Ordinal);
            return new WorkCandidate(path, WorkUnit.File, isImage ? MediaKind.Image : MediaKind.Audio, Path.GetFileNameWithoutExtension(f), "前の判定", false,
                [new CandidateAsset(path, 3, DateTime.UtcNow, isImage ? AssetRole.Image : AssetRole.AudioTrack, 0)]);
        })], [], DateTime.UtcNow, scope: ["6_voice"]);
        var track = _library.ListWorks().First(w => w.SourcePath.EndsWith("はじまり.wav", StringComparison.Ordinal));
        _library.SetFavorite([track], true);
        var shell = Shell();

        await shell.GroupSplitWorksOnceAsync();

        var work = Assert.Single(_library.ListWorks(), w => w.SourcePath.StartsWith("6_voice", StringComparison.Ordinal) && w.Availability == Availability.Online);
        Assert.Equal((WorkUnit.Folder, MediaKind.Audio, "架空の作品", true), (work.Unit, work.Kind, work.Title, work.IsFavorite));
        Assert.Equal(ShellViewModel.CurrentPostRulesVersion, Settings.Load().PostRulesVersion);
    }

    /// <summary>「本編」だけが作品になっていたフォルダーと、台本だけが分かれていた作品も、外側のフォルダーで一度だけまとめる（2027-01-02）。</summary>
    [Theory]
    [InlineData(@"本編", @"本編\00 はじまり.wav", @"本編\01 おわり.wav", @"画像\01.png")]
    [InlineData(null, "【全編】架空の曲.wav", @"台本類\台本.pdf")]
    [InlineData(@"1_wav\1_完全版", @"1_wav\1_完全版\1.あ.wav", @"1_wav\1_完全版\2.い.wav", @"1_wav\2_SEなし\1.あ.wav", @"表紙.png")]
    public async Task DividedAudioWorks_AreGroupedOnce_AndKeepTheirTags(string? work, params string[] files)
    {
        Settings.Save(new ViewSettings(PostRulesVersion: 3));
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_rootPath, "6_voice", "架空の作品", file))!);
            File.WriteAllBytes(Path.Combine(_rootPath, "6_voice", "架空の作品", file), [1, 2, 3]);
        }
        static CandidateAsset Asset(string path, int i) => new(path, 3, DateTime.UtcNow, path.EndsWith(".wav", StringComparison.Ordinal) ? AssetRole.AudioTrack : AssetRole.Image, i);
        var paths = files.Select(f => @"6_voice\架空の作品\" + f).ToList();
        var inWork = paths.Where(p => work is not null && p.StartsWith(@"6_voice\架空の作品\" + work, StringComparison.Ordinal)).ToList();
        List<WorkCandidate> before = [.. paths.Except(inWork).Select(p => new WorkCandidate(p, WorkUnit.File, p.EndsWith(".wav", StringComparison.Ordinal) ? MediaKind.Audio : MediaKind.Image, Path.GetFileNameWithoutExtension(p), "前の判定", false, [Asset(p, 0)]))];
        if (work is not null)
            before.Add(new(@"6_voice\架空の作品\" + work, WorkUnit.Folder, MediaKind.Audio, work, "トラック番号付きの音声フォルダー", false, [.. inWork.Select(Asset)]));
        new CatalogStore(new CatalogDatabase(_temp.Combine("data", "library.db"))).ApplyScan(RootId, before, [], DateTime.UtcNow, scope: ["6_voice"]);
        _library.SetFavorite([_library.ListWorks().First(w => w.Kind == MediaKind.Audio && w.SourcePath.StartsWith("6_voice", StringComparison.Ordinal))], true);

        await Shell().GroupSplitWorksOnceAsync();

        var now = Assert.Single(_library.ListWorks(), w => w.SourcePath.StartsWith("6_voice", StringComparison.Ordinal) && w.Availability == Availability.Online);
        Assert.Equal((WorkUnit.Folder, MediaKind.Audio, @"6_voice\架空の作品", true), (now.Unit, now.Kind, now.SourcePath, now.IsFavorite));
        Assert.Equal(ShellViewModel.CurrentPostRulesVersion, Settings.Load().PostRulesVersion);
    }

    /// <summary>番号のそろった曲が 1 曲ずつの作品になっていたフォルダーも、起動のときに一度だけまとめる（2027-01-02）。</summary>
    [Fact]
    public async Task NumberedTracks_SplitBefore_AreGroupedOnce()
    {
        Settings.Save(new ViewSettings(PostRulesVersion: 2));
        string[] files = ["1はじまり.wav", "2まんなか.wav", "3おわり.wav"];
        Directory.CreateDirectory(Path.Combine(_rootPath, "6_voice", "架空の作品"));
        foreach (var file in files)
            File.WriteAllBytes(Path.Combine(_rootPath, "6_voice", "架空の作品", file), [1, 2, 3]);
        var store = new CatalogStore(new CatalogDatabase(_temp.Combine("data", "library.db")));
        store.ApplyScan(RootId, [.. files.Select(f => new WorkCandidate(@"6_voice\架空の作品\" + f, WorkUnit.File, MediaKind.Audio, Path.GetFileNameWithoutExtension(f), "音声ファイル（単体）", false,
            [new CandidateAsset(@"6_voice\架空の作品\" + f, 3, DateTime.UtcNow, AssetRole.AudioTrack, 0)]))], [], DateTime.UtcNow, scope: ["6_voice"]);
        _library.SetFavorite([_library.ListWorks().First(w => w.SourcePath.EndsWith("2まんなか.wav", StringComparison.Ordinal))], true);

        await Shell().GroupSplitWorksOnceAsync();

        var work = Assert.Single(_library.ListWorks(), w => w.SourcePath.StartsWith("6_voice", StringComparison.Ordinal) && w.Availability == Availability.Online);
        Assert.Equal((WorkUnit.Folder, MediaKind.Audio, "架空の作品", true), (work.Unit, work.Kind, work.Title, work.IsFavorite));
        Assert.Equal(ShellViewModel.CurrentPostRulesVersion, Settings.Load().PostRulesVersion);
    }

    [Fact]
    public async Task PendingMark_InTheSettings_IsKeptUntilTheRootIsScanned()
    {
        // 形式を「親に従う」に戻した（DB に印が残らない）あと、走査の前に閉じた
        Settings.Save(new ViewSettings(PendingRescans: [RootId]));
        var shell = Shell();
        Assert.Equal([RootId], shell.RootsNeedingRescan());

        await shell.ResumePendingRescansAsync();

        Assert.Empty(shell.RootsNeedingRescan());
        Assert.Null(Settings.Load().PendingRescans);
    }

    [Fact]
    public async Task NothingPending_DoesNotScan()
    {
        var shell = Shell();
        var before = _library.GetRoots().Single().Root.LastScanAt;

        await shell.ResumePendingRescansAsync();

        Assert.Equal(before, _library.GetRoots().Single().Root.LastScanAt);
        Assert.Empty(shell.RootsNeedingRescan());
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
