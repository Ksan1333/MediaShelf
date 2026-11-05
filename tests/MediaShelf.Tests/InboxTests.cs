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

/// <summary>受信箱（§5.10。P3-1）: フォルダー設定で受信箱にしたフォルダーの未確認の作品を、残す・ごみ箱へ・次へで仕分ける。</summary>
public sealed class InboxTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly LibraryService _library;
    private readonly string _rootId;

    public InboxTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootId = _library.AddRoot(DemoLibrary.Create(_temp.Combine("E"))).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(Dialogs? dialogs = null, Opener? opener = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, opener ?? new Opener(), dialogs ?? new Dialogs()));
        shell.Reload();
        return shell;
    }

    private static void ShowInbox(ShellViewModel shell) => shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);

    private void MakeInbox(string path) => _library.SetFolderSetting(new FolderSetting(_rootId, path, FolderHandling.Inbox, null));

    private static string[] Titles(ShellViewModel shell) => [.. shell.Works.Select(w => w.Title)];

    [Fact]
    public void WithoutInboxFolders_TheInboxIsEmpty_AndExplainsHowToSetOne()
    {
        var shell = Shell();
        ShowInbox(shell);

        Assert.True(shell.IsInboxPage);
        Assert.True(shell.ShowEmpty);
        Assert.Contains("扱い › 受信箱", shell.EmptyMessage);
    }

    [Fact]
    public void InboxFolder_ListsItsWorks_AndTheyStayEditable()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);

        Assert.Equal(["架空のささやき", "架空の動画作品", "架空の朗読", "架空の音声作品"], Titles(shell).Order(StringComparer.Ordinal));
        var row = shell.Works[0];
        Assert.True(row.IsInInbox);
        Assert.True(row.CanEditFiles); // 受信箱は整理対象と同じく変更できる
        Assert.Equal("受信箱", row.HandlingLabel);
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath.StartsWith("10_video", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Keep_MarksReviewed_WithoutTouchingFiles_SelectsTheNext_AndCanBeUndone()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);
        var files = Directory.GetFiles(_temp.Combine("E"), "*", SearchOption.AllDirectories).Order().ToList();
        var first = shell.Works[0];
        var second = shell.Works[1];
        shell.SelectCommand.Execute(first);

        await shell.KeepCommand.ExecuteAsync(null);

        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);
        Assert.Equal(second.Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id); // 同じ位置の次の作品を選ぶ
        Assert.Contains("確認済み", shell.StatusText);
        Assert.Equal(files, Directory.GetFiles(_temp.Combine("E"), "*", SearchOption.AllDirectories).Order()); // ファイルは動かさない
        var reviewed = _library.ListWorks().Single(w => w.Id == first.Work.Id);
        Assert.NotNull(reviewed.ReviewedAt);

        // 再走査しても確認済みのまま
        _library.ScanRoot(_library.GetRoots().Single());
        await shell.ReloadAsync();
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);

        // 「すべて」で右クリック → 受信箱に戻す
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "すべて");
        var back = shell.Works.Single(w => w.Work.Id == first.Work.Id);
        Assert.True(back.CanReturnToInbox);
        await shell.ReturnToInboxCommand.ExecuteAsync(back);
        ShowInbox(shell);
        Assert.Contains(shell.Works, w => w.Work.Id == first.Work.Id);
    }

    [Fact]
    public async Task Keep_WithMultipleSelected_KeepsThemAll_AndEmptiesTheInbox()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);
        shell.SelectAllCommand.Execute(null);

        await shell.KeepCommand.ExecuteAsync(shell.Works[0]);

        Assert.Empty(shell.Works);
        Assert.Contains("4 件", shell.StatusText);
        Assert.Equal("受信箱は空です。新しく増えた作品はすべて確認しました。", shell.EmptyMessage);
    }

    [Fact]
    public async Task Delete_InTheInbox_MovesToTheRecycleBin_AndSelectsTheNext()
    {
        MakeInbox("40_voice");
        var shell = Shell(new Dialogs { ConfirmResult = true });
        ShowInbox(shell);
        var first = shell.Works[0];
        var second = shell.Works[1];
        shell.SelectCommand.Execute(first);

        await shell.DeleteCommand.ExecuteAsync(null);

        Assert.NotEmpty(_recycleBin.Recycled);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);
        Assert.Equal(second.Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id);
    }

    [Fact]
    public void SkipToNext_SelectsTheNextWork_AndStopsAtTheEnd()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);
        shell.SelectCommand.Execute(shell.Works[^2]);

        shell.SkipToNextCommand.Execute(null);
        Assert.Same(shell.Works[^1], shell.SelectedItem);
        shell.SkipToNextCommand.Execute(null);
        Assert.Same(shell.Works[^1], shell.SelectedItem);
        Assert.Equal("受信箱の最後の作品です", shell.StatusText);
    }

    [Fact]
    public void FolderMenu_OffersInbox_AndShowsItOnTheFolder()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single());

        var folder = shell.Items.OfType<FolderItem>().Single(f => f.Title == "40_voice");
        Assert.True(folder.IsHandlingInbox);
        Assert.Contains("受信箱", folder.Subtitle);
        shell.OpenItemCommand.Execute(folder);
        Assert.Equal("親フォルダーに従う（受信箱）", shell.Items.OfType<FolderItem>().Single(f => f.Title == "単体").InheritedHandlingText);
    }

    [Fact]
    public void OpenRecycleBin_AsksTheShell()
    {
        var opener = new Opener();
        var shell = Shell(opener: opener);

        shell.OpenRecycleBinCommand.Execute(null);

        Assert.Equal(1, opener.RecycleBinOpened);
    }

    private sealed class Opener : IFileOpener
    {
        public int RecycleBinOpened { get; private set; }

        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;

        public OpenResult OpenRecycleBin()
        {
            RecycleBinOpened++;
            return OpenResult.Opened;
        }
    }

    private sealed class Dialogs : IDialogService
    {
        public bool ConfirmResult { get; init; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmResult;
    }
}
