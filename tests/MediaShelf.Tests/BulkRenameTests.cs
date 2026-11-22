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

/// <summary>名前をまとめて変更（2026-11-22 ユーザー希望「整理の 3: 複数選択での一括の名前の変更（連番・置換）」）。</summary>
public sealed class BulkRenameTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public BulkRenameTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    [Theory]
    [InlineData("旅行 ###", 1, 0, "旅行 001")]
    [InlineData("旅行 ###", 1, 9, "旅行 010")]
    [InlineData("#_写真", 5, 0, "5_写真")]
    [InlineData("旅行", 1, 1, "旅行 (2)")] // 「#」がなければ後ろに付ける
    [InlineData("", 1, 0, "元の名前 (1)")]
    public void Numbering(string template, int start, int index, string expected) =>
        Assert.Equal(expected, new BulkRenameRule(true, "", "", template, start).Apply("元の名前", index));

    [Fact]
    public void Replace_IgnoresCaseUnlessAsked()
    {
        Assert.Equal("img_架空", new BulkRenameRule(false, "DSC", "img", "").Apply("dsc_架空", 0));
        Assert.Equal("dsc_架空", new BulkRenameRule(false, "DSC", "img", "", IgnoreCase: false).Apply("dsc_架空", 0));
        Assert.Equal("dsc_架空", new BulkRenameRule(false, "", "img", "").Apply("dsc_架空", 0)); // 探す文字が空なら変えない
    }

    private async Task<(ShellViewModel Shell, Dialogs Dialogs)> FolderScreen(string path)
    {
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(path));
        await shell.FolderLoading;
        return (shell, dialogs);
    }

    /// <summary>ライブラリの作品は作品として変える（付属の字幕も。ID はそのまま）。プレビューは「元 → 新」。</summary>
    [Fact]
    public async Task LibraryWorks_AreRenamedAsWorks_WithTheirSubtitles()
    {
        var (shell, dialogs) = await FolderScreen(Full("10_video"));
        var ids = _library.ListWorks().Where(w => w.SourcePath.StartsWith(@"10_video\", StringComparison.Ordinal) && w.Unit == WorkUnit.File
            && !w.SourcePath.Contains('@')).ToDictionary(w => Path.GetFileName(w.SourcePath), w => w.Id);
        // 2 つの動画と、動画の付属の字幕（作品といっしょに変わるので別には変えない）を選ぶ
        foreach (var row in shell.Items.OfType<WorkRow>())
            shell.ToggleSelectCommand.Execute(row);
        dialogs.Rule = new BulkRenameRule(true, "", "", "架空の動画 ##");

        await shell.BulkRenameCommand.ExecuteAsync(null);

        Assert.Contains("ABC-123 架空の品番作品 (1).mp4  →  架空の動画 01.mp4", dialogs.Lines);
        Assert.Contains("星見サークル; 夜明けの記録.mp4  →  架空の動画 02.mp4", dialogs.Lines);
        Assert.Null(dialogs.Error);
        Assert.True(File.Exists(Full(@"10_video\架空の動画 01.mp4")));
        Assert.True(File.Exists(Full(@"10_video\架空の動画 02.mp4")));
        Assert.True(File.Exists(Full(@"10_video\架空の動画 02.ja.srt"))); // 付属の字幕も
        var works = _library.ListWorks().ToDictionary(w => w.Id);
        Assert.Equal(@"10_video\架空の動画 02.mp4", works[ids["星見サークル; 夜明けの記録.mp4"]].SourcePath); // 同じ作品のまま
        Assert.Contains("件の名前を変えました", shell.StatusText);
    }

    /// <summary>ライブラリの外のファイルはファイルとして変える（置換は大文字小文字を区別しない）。</summary>
    [Fact]
    public async Task OutsideFiles_AreRenamedAsFiles()
    {
        var folder = _temp.Combine("E", "ダウンロード");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "DSC_0001.jpg", "DSC_0002.jpg", "dsc_0003.jpg" })
            File.WriteAllBytes(Path.Combine(folder, name), [1, 2, 3]);
        var (shell, dialogs) = await FolderScreen(folder);
        shell.SelectAllCommand.Execute(null);
        dialogs.Rule = new BulkRenameRule(false, "DSC_", "旅_", "");

        await shell.BulkRenameCommand.ExecuteAsync(null);

        Assert.Equal(["旅_0001.jpg", "旅_0002.jpg", "旅_0003.jpg"], Directory.GetFiles(folder).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("3 件の名前を変えました", shell.StatusText);
    }

    /// <summary>新しい名前どうしがぶつかる・空になるときは決定できない（ファイルは変えない）。1 件だけでは出さない。</summary>
    [Fact]
    public async Task Preview_RefusesCollisions_AndEmptyNames()
    {
        var folder = _temp.Combine("E", "ぶつかる");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a1.txt", "a2.txt" })
            File.WriteAllText(Path.Combine(folder, name), "");
        var (shell, dialogs) = await FolderScreen(folder);
        shell.SelectAllCommand.Execute(null);

        dialogs.Probe = new BulkRenameRule(false, "1", "2", "");
        await shell.BulkRenameCommand.ExecuteAsync(null);
        Assert.Contains("同じ名前（a2.txt）", dialogs.ProbeError);
        dialogs.Probe = new BulkRenameRule(false, "a1", "", "");
        await shell.BulkRenameCommand.ExecuteAsync(null);
        Assert.Contains("空", dialogs.ProbeError);
        Assert.True(File.Exists(Path.Combine(folder, "a1.txt")));

        shell.ClickCommand.Execute(shell.Items.OfType<WorkRow>().Last()); // 1 つだけ選ぶ
        dialogs.Probe = null;
        await shell.BulkRenameCommand.ExecuteAsync(null);
        Assert.Contains("2 つ以上", shell.StatusText);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        /// <summary>決定する決まり（null はやめる）。</summary>
        public BulkRenameRule? Rule { get; set; }

        /// <summary>決める前に試す決まりと、その結果のエラー。</summary>
        public BulkRenameRule? Probe { get; set; }

        public string? ProbeError { get; private set; }

        public IReadOnlyList<string> Lines { get; private set; } = [];

        public string? Error { get; private set; }

        public BulkRenameRule? PromptBulkRename(string heading, string sampleName, Func<BulkRenameRule, RenamePreview> preview)
        {
            if (Probe is not null)
                ProbeError = preview(Probe).Error;
            if (Rule is not null)
                (Error, Lines) = preview(Rule) is var result ? (result.Error, result.Lines) : default;
            return Rule;
        }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
