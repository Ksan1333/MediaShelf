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
/// カードのまとめ方（2026-11-27 ユーザー希望「フォルダでメディア別かアーティスト別かフォルダ別かタグ別か選べるようにして。これは新着の整理でも同様で」。
/// 回答「一覧のカード」「付いたタグすべてに出す」）。
/// </summary>
public sealed class CardGroupingTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _rootPath;

    public CardGroupingTests()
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

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs()));
        shell.Reload();
        return shell;
    }

    /// <summary>2 つの作品にタグを付ける（1 つ目は 2 つのタグ）。</summary>
    private (string First, string Second) Tag()
    {
        var works = _library.ListWorks().OrderBy(w => w.SourcePath, StringComparer.Ordinal).ToList();
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([works[0].Id]), ["架空タグA", "架空タグB"], []));
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([works[1].Id]), ["架空タグB"], []));
        return (works[0].Id, works[1].Id);
    }

    [Fact]
    public async Task FolderScreen_IsExplorerByDefault_AndCanBeGroupedIntoCards()
    {
        var (first, second) = Tag();
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(_rootPath));
        await shell.FolderLoading;
        Assert.True(shell.IsCardByNone);
        Assert.Contains(shell.Items, i => i is FolderItem); // エクスプローラーのまま
        Assert.Equal("", shell.CardGroupingName);

        // タグ別: タグが 2 つの作品は、両方のカードに入る
        shell.SetCardGroupingCommand.Execute("tag");
        Assert.True(shell.IsCardByTag);
        Assert.Equal("タグ別", shell.CardGroupingName);
        Assert.All(shell.Items, i => Assert.IsType<GroupCard>(i));
        var labels = shell.Items.OfType<GroupCard>().Select(c => c.Label).ToList();
        Assert.Equal(["架空タグA", "架空タグB", ShellViewModel.NoTagLabel], labels);
        var b = shell.Items.OfType<GroupCard>().Single(c => c.Label == "架空タグB");
        Assert.Equal(2, b.Count);
        shell.OpenItemCommand.Execute(b);
        Assert.Equal(new[] { first, second }.Order(StringComparer.Ordinal), shell.Items.OfType<WorkRow>().Select(r => r.Work.Id).Order(StringComparer.Ordinal));
        Assert.Equal(2, shell.Items.Count);
        Assert.True(shell.IsInGroup);
        shell.GoUpCommand.Execute(null); // 戻るとカードの一覧
        Assert.All(shell.Items, i => Assert.IsType<GroupCard>(i));

        // メディア別・作者別・フォルダー別もカード
        foreach (var value in new[] { "media", "author", "folder" })
        {
            shell.SetCardGroupingCommand.Execute(value);
            Assert.NotEmpty(shell.Items);
            Assert.All(shell.Items, i => Assert.IsType<GroupCard>(i));
            Assert.Equal(_library.ListWorks().Count, shell.Works.Count);
        }

        // まとめないに戻すとエクスプローラー
        shell.SetCardGroupingCommand.Execute("none");
        Assert.Contains(shell.Items, i => i is FolderItem);
    }

    [Fact]
    public void Inbox_CanBeGroupedByTag()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "30_manga", FolderHandling.Inbox, null));
        _library.SetFolderSetting(new FolderSetting(_rootId, "20_anime", FolderHandling.Inbox, null));
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        var inbox = shell.Works.Take(2).Select(r => r.Work.Id).ToList();
        Assert.Null(_library.SetTagsForWorks(_library.ListWorks([inbox[0]]), ["架空タグA", "架空タグB"], []));
        shell.Reload();

        shell.SetCardGroupingCommand.Execute("tag");
        Assert.True(shell.IsInboxByTag());
        Assert.Equal("タグ別", shell.CardGroupingName);
        var labels = shell.Items.OfType<GroupCard>().Select(c => c.Label).ToList();
        Assert.Equal(["架空タグA", "架空タグB", ShellViewModel.NoTagLabel], labels);
        Assert.All(shell.Items.OfType<GroupCard>(), c => Assert.Null(c.MediaId));
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(c => c.Label == "架空タグA"));
        Assert.Equal([inbox[0]], shell.Items.OfType<WorkRow>().Select(r => r.Work.Id));

        shell.SetCardGroupingCommand.Execute("media");
        Assert.All(shell.Items.OfType<GroupCard>(), c => Assert.NotNull(c.MediaId));
    }

    private sealed class NullOpener : IFileOpener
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

internal static class CardGroupingTestExtensions
{
    public static bool IsInboxByTag(this ShellViewModel shell) => shell.IsCardByTag && shell.IsInboxPage;
}
