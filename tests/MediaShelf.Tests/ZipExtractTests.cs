using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.38.0: ZIP のゲームの展開（§5.8・2026-10-30 ユーザー決定: ZIP の隣に展開し、展開後はフォルダーのゲームとして扱う）。
/// 一時フォルダーの架空の ZIP だけを使う。中の EXE はダミーのバイト列で、実行しない。
/// </summary>
public sealed class ZipExtractTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string MakeZip(string relativePath, params (string Name, string Content)[] entries)
    {
        var path = _temp.Combine(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(content);
        }
        return path;
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    // ---- 計画 ----

    [Fact]
    public void Plan_PutsTheSingleTopFolderContentsIntoTheDestination()
    {
        var zip = MakeZip(@"g\ゲーム v1.0.zip", ("ゲーム/Game.exe", "EXE"), ("ゲーム/data/a.bin", "aa"), ("ゲーム/data/", ""));

        var plan = ZipExtractor.Plan(zip);

        Assert.Null(plan.Error);
        Assert.Equal(_temp.Combine("g", "ゲーム v1.0"), plan.Destination);
        Assert.Equal("ゲーム", plan.StrippedFolder);
        Assert.Equal(["Game.exe", @"data\a.bin"], plan.Files.Select(f => f.RelativePath));
        Assert.Equal(5, plan.TotalBytes);
    }

    [Fact]
    public void Plan_KeepsTheLayout_WhenFilesAreAtTheTop()
    {
        var zip = MakeZip(@"g\a.zip", ("Game.exe", "EXE"), ("data/a.bin", "aa"));

        var plan = ZipExtractor.Plan(zip);

        Assert.Null(plan.StrippedFolder);
        Assert.Equal(["Game.exe", @"data\a.bin"], plan.Files.Select(f => f.RelativePath));
    }

    [Theory]
    [InlineData("../evil.txt", "「..」")]
    [InlineData("C:/evil.txt", "ドライブ")]
    [InlineData("a/CON.txt", "Windows で使えない")]
    [InlineData("a/b. ", "最後が空白")]
    public void Plan_RejectsUnsafeNames(string entry, string reason)
    {
        var zip = MakeZip(@"g\bad.zip", ("Game.exe", "EXE"), (entry, "x"));

        var plan = ZipExtractor.Plan(zip);

        Assert.Contains(reason, plan.Error);
        Assert.False(Directory.Exists(plan.Destination));
    }

    [Fact]
    public void Plan_RejectsDuplicates_ExistingDestination_PartialLeftover_AndShortSpace()
    {
        var duplicate = MakeZip(@"d\dup.zip", ("Game.exe", "1"), ("game.EXE", "2"));
        Assert.Contains("同じ名前のファイルが 2 つ", ZipExtractor.Plan(duplicate).Error);

        var zip = MakeZip(@"e\ゲーム.zip", ("Game.exe", "EXE"));
        Assert.Contains("空き容量が足りません", ZipExtractor.Plan(zip, availableBytes: 2).Error);

        Directory.CreateDirectory(_temp.Combine("e", "ゲーム") + MoveExecutor.PartialSuffix);
        Assert.Contains("途中の展開", ZipExtractor.Plan(zip).Error);
        Directory.Delete(_temp.Combine("e", "ゲーム") + MoveExecutor.PartialSuffix);

        var existing = _temp.WriteFile(@"e\ゲーム\自分のメモ.txt", "消さない");
        Assert.Contains("上書きはしません", ZipExtractor.Plan(zip).Error);
        Assert.Equal("消さない", File.ReadAllText(existing));

        Assert.Contains("見つかりません", ZipExtractor.Plan(_temp.Combine("ない.zip")).Error);
        File.WriteAllText(_temp.Combine("broken.zip"), "not a zip");
        Assert.Contains("読めません", ZipExtractor.Plan(_temp.Combine("broken.zip")).Error);
    }

    // ---- 実行 ----

    [Fact]
    public void Execute_WritesFilesThroughAPartialFolder_AndJournals()
    {
        var zip = MakeZip(@"g\ゲーム.zip", ("top/Game.exe", "EXE"), ("top/data/a.bin", "aa"));
        var before = Hash(zip);
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        var plan = ZipExtractor.Plan(zip);
        var reported = new List<long>();

        Assert.Null(ZipExtractor.Execute(plan, journal, new SyncProgress(reported.Add)));

        Assert.Equal("EXE", File.ReadAllText(_temp.Combine("g", "ゲーム", "Game.exe")));
        Assert.Equal("aa", File.ReadAllText(_temp.Combine("g", "ゲーム", "data", "a.bin")));
        Assert.False(Directory.Exists(plan.Destination + MoveExecutor.PartialSuffix));
        Assert.Equal(before, Hash(zip)); // 元の ZIP は変えない
        Assert.Equal(5, reported.Last());
        Assert.Equal(["planned", "done"], journal.ReadAll().Select(e => e.State));
        Assert.Equal("extract", journal.ReadAll()[0].Operation);
        Assert.Empty(JournalRecovery.Find(journal));

        // もう一度は上書きしない
        Assert.Contains("上書きはしません", ZipExtractor.Execute(plan, journal));
    }

    [Fact]
    public void Execute_Cancelled_RemovesThePartialFolder()
    {
        var zip = MakeZip(@"g\ゲーム.zip", ("Game.exe", "EXE"));
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        var plan = ZipExtractor.Plan(zip);

        var error = ZipExtractor.Execute(plan, journal, cancellationToken: new CancellationToken(canceled: true));

        Assert.Contains("取り消しました", error);
        Assert.False(Directory.Exists(plan.Destination));
        Assert.False(Directory.Exists(plan.Destination + MoveExecutor.PartialSuffix));
        Assert.Equal(["planned", "failed"], journal.ReadAll().Select(e => e.State));
    }

    [Fact]
    public void Execute_RefusesWhenTheDestinationAppearedAfterPlanning()
    {
        var zip = MakeZip(@"g\ゲーム.zip", ("Game.exe", "EXE"));
        var plan = ZipExtractor.Plan(zip);
        var mine = _temp.WriteFile(@"g\ゲーム\Game.exe", "自分の");

        Assert.Contains("上書きはしません", ZipExtractor.Execute(plan, null));
        Assert.Equal("自分の", File.ReadAllText(mine));
    }

    // ---- 一覧から ----

    private readonly FakeRecycleBin _recycleBin = new();

    private (LibraryService Library, ShellViewModel Shell, ConfirmingDialogs Dialogs, OperationJournal Journal) DemoShell()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), _recycleBin, journal);
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        var dialogs = new ConfirmingDialogs();
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), dialogs,
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), games: new NeverLauncher()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return (library, shell, dialogs, journal);
    }

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal));

    [Fact]
    public async Task OpeningAZipGame_AsksAndExtracts_ThenTheFolderIsTheGame()
    {
        var (library, shell, dialogs, journal) = DemoShell();
        var row = Row(shell, "架空の体験版");
        Assert.Equal(("未展開", "展開する…"), (row.StateLabel, row.OpenMenuText));
        library.SetFavorite([row.Work], true);
        Assert.Null(library.SetWorkTags(row.Work, ["お試し"]));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        row = Row(shell, "架空の体験版");
        var zip = LibraryService.ResolveWorkPath(row.Work, library.GetRoots())!;
        dialogs.Answer = true;

        await shell.OpenCommand.ExecuteAsync(row);

        // 確認の画面に展開先・数・中のフォルダーを出す
        Assert.Contains(dialogs.LastDetails!, d => d.EndsWith("50_game › 架空の体験版", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails!, d => d.StartsWith("ファイル 2 個", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails!, d => d.Contains("「demo」"));
        var folder = Path.Combine(Path.GetDirectoryName(zip)!, "架空の体験版");
        Assert.True(File.Exists(Path.Combine(folder, "game.exe")));
        // 元の ZIP はごみ箱へ（v0.39.0。展開している間は変えていない）
        Assert.Equal([zip], _recycleBin.Recycled);
        Assert.False(File.Exists(zip));
        Assert.Equal(["extract", "extract", "recycle", "recycle"], journal.ReadAll().Select(e => e.Operation));
        Assert.All(journal.ReadAll(), e => Assert.NotEqual("failed", e.State));

        // ZIP の作品は一覧から外れ（ファイルは残る）、フォルダーのゲームがお気に入り・タグを引き継いで選ばれている
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath.EndsWith(".zip", StringComparison.Ordinal) && w.Title.Contains("架空の体験版"));
        var game = Assert.IsType<WorkRow>(shell.SelectedItem);
        Assert.True(game.IsGameFolder);
        Assert.Equal(("", "起動"), (game.StateLabel, game.OpenMenuText));
        Assert.True(game.Work.IsFavorite);
        Assert.Contains("お試し", game.Work.Tags);
        Assert.Contains("展開しました", shell.StatusText);
        Assert.Contains("ごみ箱へ移しました", shell.StatusText);
        Assert.Empty(library.GetExcludedWorks());
        Assert.Equal(["game.exe"], library.GameCandidatesOf(game.Work));
    }

    [Fact]
    public async Task ZipInAKeepFolder_IsKept_AndOnlyRemovedFromTheLibrary()
    {
        var (library, shell, dialogs, _) = DemoShell();
        var rootId = library.GetRoots().Single().Root.Id;
        library.SetFolderSetting(new MediaShelf.Core.Catalog.FolderSetting(rootId, "50_game", MediaShelf.Core.Catalog.FolderHandling.Keep, null));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var row = Row(shell, "架空の体験版");
        var zip = LibraryService.ResolveWorkPath(row.Work, library.GetRoots())!;
        var before = Hash(zip);
        dialogs.Answer = true;

        await shell.ExtractZipGameCommand.ExecuteAsync(row);

        Assert.Empty(_recycleBin.Recycled);
        Assert.Equal(before, Hash(zip)); // 保管フォルダーの ZIP は消さない
        Assert.Contains("残してライブラリから解除しました", shell.StatusText);
        Assert.Contains(library.GetExcludedWorks(), e => e.SourcePath.EndsWith("架空の体験版.zip", StringComparison.Ordinal));
        Assert.True(Assert.IsType<WorkRow>(shell.SelectedItem).IsGameFolder);
    }

    [Fact]
    public async Task Cancelling_LeavesEverythingAsItWas()
    {
        var (library, shell, dialogs, journal) = DemoShell();
        var row = Row(shell, "架空の体験版");
        var zip = LibraryService.ResolveWorkPath(row.Work, library.GetRoots())!;
        dialogs.Answer = false;

        await shell.ExtractZipGameCommand.ExecuteAsync(row);

        Assert.Equal(1, dialogs.Asked);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(zip)!, "架空の体験版")));
        Assert.Empty(journal.ReadAll());
        Assert.Contains("ZIP のままです", shell.StatusText);
        Assert.Equal("未展開", Row(shell, "架空の体験版").StateLabel);
    }

    [Fact]
    public async Task ExistingFolder_IsNotOverwritten_AndNotAsked()
    {
        var (library, shell, dialogs, _) = DemoShell();
        var row = Row(shell, "架空の体験版");
        var zip = LibraryService.ResolveWorkPath(row.Work, library.GetRoots())!;
        var mine = Path.Combine(Path.GetDirectoryName(zip)!, "架空の体験版", "メモ.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(mine)!);
        File.WriteAllText(mine, "自分の");

        await shell.ExtractZipGameCommand.ExecuteAsync(row);

        Assert.Equal(0, dialogs.Asked);
        Assert.Contains("上書きはしません", shell.StatusText);
        Assert.Equal("自分の", File.ReadAllText(mine));
    }

    // ---- 偽物 ----

    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private sealed class ConfirmingDialogs : IDialogService
    {
        public bool Answer { get; set; }
        public int Asked { get; private set; }
        public IReadOnlyList<string>? LastDetails { get; private set; }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked++;
            LastDetails = details;
            return Answer;
        }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;
    }

    private sealed class NeverLauncher : IGameLauncher
    {
        public LaunchResult Launch(GameLaunch launch, Action<TimeSpan>? exited = null) =>
            throw new InvalidOperationException("展開では起動しない");
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }
}
