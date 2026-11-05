using System.IO;
using MediaShelf.App.Diagnostics;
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
/// 移動先プリセットと移動の計画（§5.10 / §5.11。P3-2）。プリセットはフォルダーの右クリックで作り、受信箱の 1〜9 で計画に積む。
/// 計画は移動先の最終パスを作って検査するだけで、ファイルは動かさない。
/// </summary>
public sealed class MovePlanTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _rootPath;

    public MovePlanTests()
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

    private ShellViewModel Shell(Dialogs? dialogs = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs ?? new Dialogs()));
        shell.Reload();
        return shell;
    }

    private static void ShowInbox(ShellViewModel shell) => shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);

    private static void ShowPlan(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.IsPlan);
        shell.LoadPlan();
    }

    private void MakeInbox(string path) => _library.SetFolderSetting(new FolderSetting(_rootId, path, FolderHandling.Inbox, null));

    private MovePreset Preset(string path, SubfolderRule rule = SubfolderRule.None) =>
        _library.AddMovePreset(_rootId, path, Path.GetFileName(path), rule)!;

    private List<string> AllFiles() => Directory.GetFiles(_rootPath, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();

    private WorkSummary Work(string sourcePath) => _library.ListWorks().Single(w => w.SourcePath == sourcePath);

    private MovePreview PreviewOf(WorkSummary work, MovePreset preset) =>
        _library.PreviewPlan([work with { PlannedPresetId = preset.Id }], _library.GetMovePresets(), _library.GetRoots()).Single();

    [Fact]
    public async Task FolderMenu_MakesPresets_WithTheChosenSubfolder_AndTheNextFreeKey()
    {
        var dialogs = new Dialogs { Choice = "作者・サークルごとのフォルダーに入れる" };
        var shell = Shell(dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single());

        await shell.AddMovePresetCommand.ExecuteAsync(shell.Items.OfType<FolderItem>().Single(f => f.Title == "30_manga"));
        dialogs.Choice = "小分けしない（移動先の直下に入れる）";
        await shell.AddMovePresetCommand.ExecuteAsync(shell.Items.OfType<FolderItem>().Single(f => f.Title == "20_anime"));
        await shell.AddMovePresetCommand.ExecuteAsync(shell.Items.OfType<FolderItem>().Single(f => f.Title == "20_anime"));

        Assert.Equal(["1 30_manga", "2 20_anime"], shell.Presets.Select(p => p.Label));
        Assert.Equal(SubfolderRule.Author, shell.Presets[0].Preset.Subfolder);
        Assert.Equal("作者・サークルごと", shell.Presets[0].SubfolderText);
        Assert.Equal(SubfolderRule.None, shell.Presets[1].Preset.Subfolder);
        Assert.EndsWith("\\30_manga", shell.Presets[0].FolderText);
        Assert.Contains("すでに移動先プリセット 2", shell.StatusText); // 同じフォルダーは 2 つ作らない
        Assert.Equal(2, dialogs.Chosen);
    }

    [Fact]
    public void Presets_AreLimitedToNine_AndKeysCanBeSwapped()
    {
        for (var i = 0; i < 9; i++)
            Assert.NotNull(_library.AddMovePreset(_rootId, $"f{i}", $"f{i}", SubfolderRule.None));
        Assert.Null(_library.AddMovePreset(_rootId, "f9", "f9", SubfolderRule.None));

        var presets = _library.GetMovePresets();
        _library.SetMovePresetKey(presets[0], 3);
        Assert.Equal(["f2", "f1", "f0"], _library.GetMovePresets().Take(3).Select(p => p.Name));

        // 外すと番号が空き、次に作るプリセットがその番号を使う
        _library.DeleteMovePreset(_library.GetMovePresets()[1]);
        Assert.Equal(2, _library.AddMovePreset(_rootId, "new", "new", SubfolderRule.None)!.Key);
    }

    [Fact]
    public async Task NumberKey_InTheInbox_PlansTheMove_LeavesTheInbox_SelectsTheNext_WithoutTouchingFiles()
    {
        MakeInbox("10_video");
        Preset("20_anime");
        var files = AllFiles();
        var shell = Shell();
        ShowInbox(shell);
        var first = shell.Works[0];
        var second = shell.Works[1];
        shell.SelectCommand.Execute(first);

        await shell.PlanMoveCommand.ExecuteAsync(1);

        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);
        Assert.Equal(second.Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id);
        Assert.Contains("1 20_anime", shell.StatusText);
        Assert.Equal(files, AllFiles());
        Assert.Equal("計画 1 件", shell.Presets.Single().PlannedText);

        ShowPlan(shell);
        var row = Assert.Single(shell.PlanRows);
        Assert.Equal(first.Title, row.Title);
        Assert.True(row.IsValid, row.StateText);
        Assert.Equal(Path.Combine(first.RootName, "20_anime", Path.GetFileName(first.Work.SourcePath)), row.ToText); // ルート名＼相対パス
        Assert.Contains("移動できる 1 件", shell.PlanSummary);

        // 計画から外すと受信箱に戻る
        await shell.RemoveFromPlanCommand.ExecuteAsync(row);
        Assert.Empty(shell.PlanRows);
        ShowInbox(shell);
        Assert.Contains(shell.Works, w => w.Work.Id == first.Work.Id);
        Assert.Equal(files, AllFiles());
    }

    [Fact]
    public async Task PlanMove_WithMultipleSelected_PlansThemAll()
    {
        MakeInbox("10_video");
        Preset("20_anime");
        var shell = Shell();
        ShowInbox(shell);
        var count = shell.Works.Count;
        shell.SelectAllCommand.Execute(null);

        await shell.PlanMoveCommand.ExecuteAsync(shell.Presets.Single());

        Assert.Empty(shell.Works);
        Assert.Contains($"{count} 件", shell.StatusText);
    }

    [Fact]
    public async Task PlanMove_RefusesGames_AndUnknownNumbers()
    {
        MakeInbox("50_game");
        Preset("20_anime");
        var shell = Shell();
        ShowInbox(shell);
        var count = shell.Works.Count;
        shell.SelectCommand.Execute(shell.Works[0]);

        await shell.PlanMoveCommand.ExecuteAsync(1);
        Assert.Contains("ゲームは整理の移動の対象外", shell.StatusText);
        Assert.Equal(count, shell.Works.Count);

        await shell.PlanMoveCommand.ExecuteAsync(5);
        Assert.Contains("移動先プリセット 5 はありません", shell.StatusText);
    }

    [Fact]
    public void Preview_MovesAccompanyingFiles_AndRefusesToOverwrite()
    {
        var video = Work(@"10_video\星見サークル; 夜明けの記録.mp4");
        var preset = Preset("20_anime");

        var preview = PreviewOf(video, preset);
        Assert.True(preview.IsValid, preview.Error);
        Assert.Equal(2, preview.Moves.Count); // 字幕も一緒に
        Assert.EndsWith(@"20_anime\星見サークル; 夜明けの記録.ja.srt", preview.Moves[1].To);
        Assert.False(preview.CrossVolume);

        File.WriteAllText(Path.Combine(_rootPath, "20_anime", "星見サークル; 夜明けの記録.ja.srt"), "x");
        var blocked = PreviewOf(video, preset);
        Assert.False(blocked.IsValid);
        Assert.Contains("同じ名前", blocked.Error);
    }

    [Fact]
    public void Preview_StopsWhenAlreadyThere_OrWhenTheAuthorIsMissing()
    {
        var video = Work(@"10_video\ABC-123 架空の品番作品 (1).mp4");
        Assert.Equal("すでに移動先にあります", PreviewOf(video, Preset("10_video")).Error);

        var author = Preset("30_manga", SubfolderRule.Author);
        Assert.Contains("作者・サークルが未入力", PreviewOf(video, author).Error);

        var manga = Work(@"30_manga\架空作者 (架空サークル)\202401 架空のまんが 第1巻.zip");
        var series = PreviewOf(manga, Preset("20_anime", SubfolderRule.Series));
        Assert.True(series.IsValid, series.Error);
        Assert.Equal(Path.Combine(_rootPath, "20_anime", "架空のまんが", "202401 架空のまんが 第1巻.zip"), series.To);
    }

    [Theory]
    [InlineData("架空作者", "架空サークル", "架空作者 (架空サークル)")]
    [InlineData("架空作者", null, "架空作者")]
    [InlineData(null, "架空サークル", "架空サークル")]
    [InlineData("同じ名前", "同じ名前", "同じ名前")]
    [InlineData(null, null, null)]
    public void AuthorSubfolder_FollowsFolderRuleFA(string? author, string? circle, string? expected)
    {
        var facts = new List<NameFact>();
        if (author is not null) facts.Add(new NameFact(NameFields.Author, author, "test"));
        if (circle is not null) facts.Add(new NameFact(NameFields.Circle, circle, "test"));
        var work = new WorkSummary("w", "r", "a.zip", WorkUnit.File, MediaKind.Manga, "a", AgeRating.Unrated, false, null,
            Availability.Online, 0, DateTime.UtcNow) { Facts = facts };

        Assert.Equal(expected, LibraryService.SubfolderName(work, SubfolderRule.Author));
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

    [Fact]
    public async Task DeletingAPreset_ReturnsItsPlannedWorksToTheInbox()
    {
        MakeInbox("10_video");
        Preset("20_anime");
        var shell = Shell(new Dialogs { ConfirmResult = true });
        ShowInbox(shell);
        var count = shell.Works.Count;
        shell.SelectCommand.Execute(shell.Works[0]);
        await shell.PlanMoveCommand.ExecuteAsync(1);
        Assert.Equal(count - 1, shell.Works.Count);

        ShowPlan(shell);
        await shell.DeleteMovePresetCommand.ExecuteAsync(shell.Presets.Single());

        Assert.Empty(shell.Presets);
        ShowInbox(shell);
        Assert.Equal(count, shell.Works.Count);
        Assert.Null(_library.ListWorks().FirstOrDefault(w => w.PlannedPresetId is not null));
    }

    [Fact]
    public async Task ContextMenu_RemovesFromThePlan()
    {
        MakeInbox("10_video");
        Preset("20_anime");
        var shell = Shell();
        ShowInbox(shell);
        var first = shell.Works[0];
        shell.SelectCommand.Execute(first);
        await shell.PlanMoveCommand.ExecuteAsync(1);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "すべて");
        var planned = shell.Works.Single(w => w.Work.Id == first.Work.Id);
        Assert.True(planned.IsPlanned);
        await shell.RemoveFromPlanCommand.ExecuteAsync(planned);

        Assert.False(shell.Works.Single(w => w.Work.Id == first.Work.Id).IsPlanned);
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public bool ConfirmResult { get; init; }

        public string? Choice { get; set; }

        public int Chosen { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmResult;

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Chosen++;
            Assert.Contains(Choice, options);
            return Choice;
        }
    }
}
