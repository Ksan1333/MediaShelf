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

        await shell.GroupPixivPostsOnceAsync();

        Assert.Equal(WorkUnit.Group, _library.ListWorks().Single(w => w.SourcePath.StartsWith("4_picture", StringComparison.Ordinal)).Unit);
        Assert.StartsWith("pixiv の何枚かの作品を、1 つの作品にまとめました。", shell.StatusText);
        Assert.Equal(last, _library.GetRoots().Single().Root.LastScanAt); // ルート全体は走査しない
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
