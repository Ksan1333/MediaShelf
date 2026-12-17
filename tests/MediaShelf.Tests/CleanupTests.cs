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

    // v0.80.0: 受信箱の年齢区分（R）を戻した（2026-11-06 ユーザー希望）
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

        dialogs.Choice = "AI・フォルダーに従う"; // 2026-11-21: AI が決めた区分（なければフォルダーの既定）に戻す
        await shell.ChooseAgeRatingCommand.ExecuteAsync(null);
        Assert.False(_library.ListWorks().Single(w => w.Id == row.Work.Id).AgeRatingIsManual);
    }


    [Fact]
    public void InboxPreview_ShowsOnlyOnTheInboxPage()
    {
        var shell = Shell();
        Assert.True(shell.IsInboxPreview); // はじめから出す
        Assert.False(shell.ShowInboxPreview);
        Assert.Equal("右の欄をしまう", shell.InboxPreviewText);

        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        Assert.True(shell.ShowInboxPreview);

        shell.ToggleInboxPreviewCommand.Execute(null);
        Assert.False(shell.ShowInboxPreview);
        Assert.True(shell.IsInboxPaneClosed); // しまっているあいだは「確認済みにする」を帯に出す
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
