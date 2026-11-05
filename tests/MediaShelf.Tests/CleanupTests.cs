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
/// P3-3: 受信箱の R（年齢区分）・大きく見るプレビュー、完全削除（設定で許可したときだけ）、
/// 「ライブラリから解除」（ファイルは残し、再走査でも取り込まない）、計画の行から作者・サークルを入れる。
/// </summary>
public sealed class CleanupTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeRecycleBin _recycleBin;
    private readonly LibraryService _library;
    private readonly OperationJournal _journal;
    private readonly string _rootId;
    private readonly string _rootPath;

    public CleanupTests() : this(null)
    {
    }

    private CleanupTests(string? recycleUnavailable)
    {
        _recycleBin = new FakeRecycleBin { Unavailable = recycleUnavailable };
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), _recycleBin, _journal);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        Rescan();
    }

    public void Dispose() => _temp.Dispose();

    private void Rescan() => _library.ScanRoot(_library.GetRoots().Single());

    private ShellViewModel Shell(Dialogs? dialogs = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs ?? new Dialogs()));
        shell.Reload();
        return shell;
    }

    private static WorkRow Select(ShellViewModel shell, string title)
    {
        var row = shell.Works.Single(w => w.Title == title);
        shell.SelectedItem = row;
        return row;
    }

    private const string VideoPath = @"10_video\星見サークル; 夜明けの記録.mp4";
    private const string SubtitlePath = @"10_video\星見サークル; 夜明けの記録.ja.srt";

    [Fact]
    public async Task ExcludeFromLibrary_KeepsTheFile_StaysOutAfterRescan_AndCanBeRestored()
    {
        var shell = Shell(new Dialogs { ConfirmResult = true });
        var title = _library.ListWorks().Single(w => w.SourcePath == VideoPath).Title;
        Select(shell, title);

        await shell.ExcludeFromLibraryCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(_rootPath, VideoPath)));
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath == VideoPath);
        Rescan();
        Assert.DoesNotContain(_library.ListWorks(), w => w.SourcePath == VideoPath);
        // 字幕だけが別の作品として出てこない（本体と一緒に外れている）
        Assert.DoesNotContain(_library.ListWorks(), w => w.SourcePath == SubtitlePath);

        shell.LoadExcluded();
        var excluded = Assert.Single(shell.ExcludedWorks);
        Assert.Equal(title, excluded.Title);
        Assert.Contains(VideoPath, excluded.PathText);

        await shell.RestoreExcludedCommand.ExecuteAsync(excluded);
        Assert.Empty(shell.ExcludedWorks);
        Rescan();
        Assert.Contains(_library.ListWorks(), w => w.SourcePath == VideoPath);
    }

    [Fact]
    public async Task ExcludeFromLibrary_AsksFirst()
    {
        var shell = Shell(new Dialogs { ConfirmResult = false });
        Select(shell, _library.ListWorks().Single(w => w.SourcePath == VideoPath).Title);

        await shell.ExcludeFromLibraryCommand.ExecuteAsync(null);

        Assert.Contains(_library.ListWorks(), w => w.SourcePath == VideoPath);
        Assert.Empty(_library.GetExcludedWorks());
    }

    [Fact]
    public async Task PermanentDelete_IsOffByDefault_AndOnlyWorksWhenAllowed()
    {
        var shell = Shell(new Dialogs { ConfirmResult = true });
        var row = Select(shell, _library.ListWorks().Single(w => w.SourcePath == VideoPath).Title);

        Assert.False(shell.AllowPermanentDelete);
        Assert.False(shell.PermanentDeleteCommand.CanExecute(null));
        await shell.PermanentDeleteCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(_rootPath, VideoPath)));

        shell.AllowPermanentDelete = true;
        Assert.True(shell.PermanentDeleteCommand.CanExecute(row));
        await shell.PermanentDeleteCommand.ExecuteAsync(null);

        Assert.False(File.Exists(Path.Combine(_rootPath, VideoPath)));
        Assert.False(File.Exists(Path.Combine(_rootPath, SubtitlePath))); // 付属の字幕も
        Assert.Empty(_recycleBin.Recycled); // ごみ箱は通さない
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath == VideoPath);
        var entries = _journal.ReadAll();
        Assert.Equal(["planned", "done"], entries.Where(e => e.Operation == "delete").Select(e => e.State));
    }

    [Fact]
    public async Task PermanentDelete_Cancelled_KeepsTheFiles_AndKeptFoldersAreNeverDeleted()
    {
        var shell = Shell(new Dialogs { ConfirmResult = false });
        shell.AllowPermanentDelete = true;
        Select(shell, _library.ListWorks().Single(w => w.SourcePath == VideoPath).Title);
        await shell.PermanentDeleteCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(_rootPath, VideoPath)));

        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Keep, null));
        var kept = _library.ListWorks().Single(w => w.SourcePath == VideoPath);
        Assert.False(_library.PlanPermanentDelete(kept, _library.GetRoots()).IsValid);
        Assert.Contains("保管", _library.PermanentDelete(kept, _library.PlanPermanentDelete(kept, _library.GetRoots())));
        Assert.True(File.Exists(Path.Combine(_rootPath, VideoPath)));
    }

    [Fact]
    public async Task Delete_IsRefused_OnADriveWithoutARecycleBin()
    {
        using var test = new RecycleUnavailable();
        var shell = test.Inner.Shell(new Dialogs { ConfirmResult = true });
        Select(shell, test.Inner._library.ListWorks().Single(w => w.SourcePath == VideoPath).Title);

        await shell.DeleteCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(test.Inner._rootPath, VideoPath)));
        Assert.Contains("ごみ箱がない", shell.StatusText);
        Assert.Empty(test.Inner._recycleBin.Recycled);
    }

    private sealed class RecycleUnavailable : IDisposable
    {
        public CleanupTests Inner { get; } = new("ネットワーク上のフォルダーにはごみ箱がないため、削除しません");

        public void Dispose() => Inner.Dispose();
    }

    [Fact]
    public async Task InboxR_ChoosesTheAgeRating_ForTheSelectedWorks()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "40_voice", FolderHandling.Inbox, null));
        var dialogs = new Dialogs { Choice = "R18" };
        var shell = Shell(dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        var row = Select(shell, "架空の朗読");

        await shell.ChooseAgeRatingCommand.ExecuteAsync(null);

        var work = _library.ListWorks().Single(w => w.Id == row.Work.Id);
        Assert.Equal(AgeRating.R18, work.AgeRating);
        Assert.True(work.AgeRatingIsManual);

        dialogs.Choice = "フォルダーに従う";
        await shell.ChooseAgeRatingCommand.ExecuteAsync(null);
        Assert.False(_library.ListWorks().Single(w => w.Id == row.Work.Id).AgeRatingIsManual);
    }

    [Fact]
    public void InboxPreview_ShowsOnlyOnTheInboxPage()
    {
        var shell = Shell();
        shell.ToggleInboxPreviewCommand.Execute(null);
        Assert.True(shell.IsInboxPreview);
        Assert.False(shell.ShowInboxPreview);
        Assert.Equal("大きく表示をやめる", shell.InboxPreviewText);

        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        Assert.True(shell.ShowInboxPreview);
    }

    [Fact]
    public async Task PlanRow_EditAuthor_FixesTheMissingAuthor_AndSurvivesARescan()
    {
        var preset = _library.AddMovePreset(_rootId, "30_manga", "マンガ", SubfolderRule.Author)!;
        var work = _library.ListWorks().Single(w => w.SourcePath == @"10_video\ABC-123 架空の品番作品 (1).mp4");
        _library.SetPlannedMove([work], preset);
        var dialogs = new Dialogs { Text = "新しい作者 (新しいサークル)" };
        var shell = Shell(dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsPlan);
        shell.LoadPlan();
        var row = Assert.Single(shell.PlanRows);
        Assert.False(row.IsValid);
        Assert.True(row.CanEditAuthor);

        await shell.EditAuthorCommand.ExecuteAsync(row);

        Assert.Contains("架空作者 (架空サークル)", dialogs.Suggestions); // ほかの作品の作者を候補に出す
        Assert.Equal("フォルダー名に使えません: 次の文字は使えません: \\ / : * ? \" < > |", dialogs.Validate!("作者/名"));
        Assert.Null(dialogs.Validate("作者だけ"));
        var fixedRow = Assert.Single(shell.PlanRows);
        Assert.True(fixedRow.IsValid, fixedRow.StateText);
        Assert.EndsWith(@"30_manga\新しい作者 (新しいサークル)\ABC-123 架空の品番作品 (1).mp4", fixedRow.ToText);

        Rescan();
        var rescanned = _library.ListWorks().Single(w => w.Id == work.Id);
        Assert.Equal("新しい作者 (新しいサークル)", LibraryService.SubfolderName(rescanned, SubfolderRule.Author));
    }

    [Theory]
    [InlineData("作者 (サークル)", "作者", "サークル")]
    [InlineData("作者だけ", "作者だけ", null)]
    [InlineData("  前後の空白  ", "前後の空白", null)]
    [InlineData("名前 (別名) (サークル)", "名前 (別名)", "サークル")]
    [InlineData("括弧(なし)", "括弧(なし)", null)]
    public void ParseAuthorText_SplitsAuthorAndCircle(string text, string author, string? circle)
    {
        Assert.Equal((author, circle), LibraryService.ParseAuthorText(text));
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

        public string? Text { get; init; }

        public IReadOnlyList<string> Suggestions { get; private set; } = [];

        public Func<string, string?>? Validate { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmResult;

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Assert.Contains(Choice, options);
            return Choice;
        }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate)
        {
            Suggestions = suggestions;
            Validate = validate;
            return Text is not null && validate(Text) is null ? Text : null;
        }
    }
}
