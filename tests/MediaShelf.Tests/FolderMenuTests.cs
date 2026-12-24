using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// フォルダーの右クリックの切り取り・コピー・パスをコピー・貼り付け（2026-12-25 ユーザー希望「フォルダ右クリックでもコピーとかそういう操作できるようにして」）。
/// メディア別などのフォルダーの階層のカード・サイドバーのフォルダー・音声の画面の一覧でも使える。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class FolderMenuTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;
    private readonly FileBoard _files = new();
    private readonly TextBoard _texts = new();

    public FolderMenuTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        foreach (var name in new[] { "棚 甲", "棚 乙" })
        {
            Directory.CreateDirectory(Full(@"10_video\" + name));
            File.WriteAllBytes(Full(@"10_video\" + name + @"\架空の動画.mp4"), [1, 2, 3]);
        }
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    private ShellViewModel Shell()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), clipboard: _texts, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))) { FileClipboard = _files };
        shell.Reload();
        return shell;
    }

    [Fact]
    public async Task FolderCardOfAMedia_CopiesTheFolderItself()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(c => c.Label == "動画"));
        await shell.TreeFoldersLoading;
        GroupCard Card(string name) => shell.Items.OfType<GroupCard>().Single(c => c.Title == name);
        if (!shell.Items.OfType<GroupCard>().Any(c => c.Title == "棚 甲"))
            shell.OpenItemCommand.Execute(Card("10_video"));
        await shell.TreeFoldersLoading;
        var card = Card("棚 甲");

        shell.PrepareCardMenu(card);
        Assert.True(shell.CardCanCopyFolder);
        await shell.CardActionCommand.ExecuteAsync("copy");
        Assert.Equal("コピー: " + Full(@"10_video\棚 甲"), _files.Said);
        await shell.CardActionCommand.ExecuteAsync("cut");
        Assert.Equal("切り取り: " + Full(@"10_video\棚 甲"), _files.Said);
        await shell.CardActionCommand.ExecuteAsync("copy-path");
        Assert.Equal(Full(@"10_video\棚 甲"), _texts.Text);
        shell.EndCardMenu(card);

        // 一緒に選んだフォルダーも。Ctrl+C でも同じ
        Card("棚 甲").IsSelected = Card("棚 乙").IsSelected = true;
        shell.PrepareCardMenu(card);
        await shell.CardActionCommand.ExecuteAsync("copy");
        shell.EndCardMenu(card);
        Assert.Equal([Full(@"10_video\棚 乙"), Full(@"10_video\棚 甲")], _files.Content!.Paths.Order(StringComparer.Ordinal));
        _files.Clear();
        shell.CopyToClipboardCommand.Execute("copy");
        Assert.Equal([Full(@"10_video\棚 乙"), Full(@"10_video\棚 甲")], _files.Content!.Paths.Order(StringComparer.Ordinal));
        shell.CopySelectedPathsCommand.Execute(null); // Ctrl+Shift+C
        Assert.Equal([Full(@"10_video\棚 乙"), Full(@"10_video\棚 甲")], _texts.Text!.Split(Environment.NewLine).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task FolderScreen_CopiesEverythingSelectedTogether()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(Full("10_video")));
        await shell.FolderLoading;
        var cards = shell.Items.OfType<FolderItem>().Where(f => f.Title.StartsWith('棚')).ToList();
        Assert.Equal(2, cards.Count);
        shell.SelectedItem = cards[0];
        cards.ForEach(c => c.IsSelected = true);

        shell.PrepareCardMenu(cards[0]);
        await shell.CardActionCommand.ExecuteAsync("copy"); // 前は、右クリックした 1 つだけだった

        Assert.Equal([Full(@"10_video\棚 乙"), Full(@"10_video\棚 甲")], _files.Content!.Paths.Order(StringComparer.Ordinal));
    }

    /// <summary>サイドバーの「PC」のフォルダーは、フォルダー画面にいなくても右クリックできる。</summary>
    [Fact]
    public void SidebarFolder_CanBeCopiedAndPastedInto_FromAnyScreen() => UiThread.Run(async () =>
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        var node = new SideTreeNode(SideNodeKind.Folder, "棚 甲", Full(@"10_video\棚 甲"));
        Assert.Null(shell.CardForTreeNode(node));
        var row = new ShellView(); // メニューの見た目を借りるだけ
        var menu = ShellTemplates.PlaceMenu(shell, node, row);
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["開く", "新しいタブで開く", "切り取り", "コピー", "パスをコピー", "このフォルダーに貼り付け", "エクスプローラーで開く", "サイドバーにピン留め"], items.Select(i => (string)i.Header));
        void Press(string text) => items.Single(i => (string)i.Header == text).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        Press("コピー");
        Assert.Equal("コピー: " + node.FolderPath, _files.Said);
        Press("パスをコピー");
        Assert.Equal(node.FolderPath, _texts.Text);

        _files.SetFiles([Full(@"10_video\棚 乙")], cut: false);
        Press("このフォルダーに貼り付け");
        for (var i = 0; i < 400 && !File.Exists(Full(@"10_video\棚 甲\棚 乙\架空の動画.mp4")); i++)
            await Task.Delay(20);
        Assert.True(File.Exists(Full(@"10_video\棚 甲\棚 乙\架空の動画.mp4")), shell.StatusText);
        Assert.True(Directory.Exists(Full(@"10_video\棚 乙")));

        // ドライブは、切り取り・コピーできない
        var drive = ShellTemplates.PlaceMenu(shell, new SideTreeNode(SideNodeKind.Drive, "架空のドライブ", @"X:\"), row);
        Assert.DoesNotContain(drive.Items.OfType<MenuItem>(), i => (string)i.Header is "切り取り" or "コピー");
    });

    [Fact]
    public async Task AudioScreen_CopiesTheTrackOrTheFolder()
    {
        var shell = TestShell.Flat(Shell());
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        await shell.ShowContentsCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains("架空の音声作品", StringComparison.Ordinal)));
        var contents = Assert.IsType<WorkContentsViewModel>(shell.Contents);
        contents.Tab = ContentTab.Folders;
        var folder = contents.AllNodes.First(n => n.IsFolder && n.Descendants().Any(d => d.IsPlayable));
        var track = folder.Descendants().First(d => d.IsPlayable);

        foreach (var node in new[] { track, folder })
        {
            contents.Pick(node);
            Assert.True(contents.CanCopySelected);
            contents.FileActionCommand.Execute("copy");
            Assert.Equal("コピー: " + WorkContentsViewModel.PathOf(node), _files.Said);
        }
        Assert.True(Directory.Exists(_files.Content!.Paths[0]));
    }

    private sealed class FileBoard : IFileClipboard
    {
        public FileClipboardContent? Content { get; private set; }

        public string Said => $"{(Content!.Cut ? "切り取り" : "コピー")}: {string.Join(" | ", Content.Paths)}";

        public bool SetFiles(IReadOnlyList<string> paths, bool cut)
        {
            Content = new([.. paths], cut);
            return true;
        }

        public FileClipboardContent? GetFiles() => Content;

        public void Clear() => Content = null;
    }

    private sealed class TextBoard : IClipboardService
    {
        public string? Text { get; private set; }

        public bool SetText(string text)
        {
            Text = text;
            return true;
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string path) => OpenResult.Opened;

        public OpenResult Reveal(string path) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}
