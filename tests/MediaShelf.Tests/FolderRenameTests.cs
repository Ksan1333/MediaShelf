using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-11-13 ユーザー希望「フォルダの名前を変えれるようにしたい」: フォルダーの名前の変更（中の作品とフォルダーの設定を引き継ぐ）。</summary>
public sealed class FolderRenameTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _rootPath;

    public FolderRenameTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), journal);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>作品のある一番上のフォルダー（例: 30_manga）。</summary>
    private string TopFolder() => _library.ListWorks().Select(w => w.SourcePath.Split('\\')[0]).First(f => Directory.Exists(Path.Combine(_rootPath, f)));

    [Fact]
    public void RenameFolder_KeepsTheWorksAndSettings()
    {
        var folder = TopFolder();
        var inside = _library.ListWorks().Where(w => w.SourcePath.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(inside);
        _library.SetFavorite(inside, true);
        _library.SetWorkTags(inside[0], ["屋外"]);
        _library.SetFolderSetting(new FolderSetting(_rootId, folder, null, AgeRating.R15));

        var error = _library.RenameFolder(_rootId, folder, folder + "_新", _library.GetRoots());

        Assert.Null(error);
        Assert.False(Directory.Exists(Path.Combine(_rootPath, folder)));
        Assert.True(Directory.Exists(Path.Combine(_rootPath, folder + "_新")));
        var after = _library.ListWorks().Where(w => inside.Any(i => i.Id == w.Id)).ToList();
        Assert.Equal(inside.Count, after.Count); // 同じ作品（ID）のまま
        Assert.All(after, w => Assert.StartsWith(folder + "_新\\", w.SourcePath));
        Assert.All(after, w => Assert.True(w.IsFavorite));
        Assert.Contains("屋外", after.Single(w => w.Id == inside[0].Id).Tags);
        Assert.Equal(AgeRating.R15, _library.GetFolderPolicies().Resolve(_rootId, folder + "_新").AgeRating);

        // 走査し直しても、同じ作品のまま（新しい作品として増えない）
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Equal(inside.Count, _library.ListWorks().Count(w => w.SourcePath.StartsWith(folder + "_新\\", StringComparison.OrdinalIgnoreCase)));
        Assert.All(_library.ListWorks().Where(w => inside.Any(i => i.Id == w.Id)), w => Assert.True(w.IsFavorite));
    }

    /// <summary>2026-11-13 アーティストの統合: 作者のフォルダーを、同じ場所にあれば中身をまとめ、なければ名前を変える。作品は同じまま。</summary>
    [Theory]
    [InlineData("架空作家H", "架空作家G", 7)]
    [InlineData("架空作家G", "架空作家H", 7)]
    public async Task MergeAuthorFolders_MovesTheWorksIntoTheOtherAuthor(string from, string into, int total)
    {
        DemoLibrary.AddAuthorFolders(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = new MediaShelf.App.ViewModels.ShellViewModel(_library, new NullOpener(), new NullDialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        var fromWorks = _library.ListWorks().Where(w => AuthorFolders.Find(w.SourcePath)?.Name == from).ToList();
        _library.SetFavorite(fromWorks, true);
        Assert.Equal(["架空作家G", "架空作家H"], shell.AuthorItems.Select(a => a.Name));

        var plan = shell.PlanAuthorFolderMerge(AuthorFolders.Key(from), AuthorFolders.Key(into), into);
        Assert.Contains(plan, p => p.IntoExists); // 30_manga には両方ある
        var problems = await shell.MergeAuthorFoldersAsync(plan);

        Assert.Empty(problems);
        var author = Assert.Single(shell.AuthorItems);
        Assert.Equal((into, total), (author.Name, author.Count));
        var moved = _library.ListWorks().Where(w => fromWorks.Any(f => f.Id == w.Id)).ToList();
        Assert.Equal(fromWorks.Count, moved.Count);
        Assert.All(moved, w => Assert.Equal(into, AuthorFolders.Find(w.SourcePath)?.Name));
        Assert.All(moved, w => Assert.True(w.IsFavorite));
        Assert.False(Directory.Exists(Path.Combine(_rootPath, "30_manga", "作者^" + from))); // 空になった元のフォルダーは消す
    }

    /// <summary>
    /// 2026-11-29 ADR 0011: Dlsite の中の「[名前] 作品名」は作品のフォルダーそのものなので、統合では [ ] の中だけを先の作者の名前に変える。
    /// ほかの作者のフォルダーの中身を Dlsite の作品のフォルダーへまとめない（先の作者に「作者^名前」がなければ、その名前で作る）。
    /// </summary>
    [Fact]
    public async Task MergeAuthorFolders_RenamesOnlyTheCircleOfDlsiteWorkFolders()
    {
        DemoLibrary.AddAuthorFolders(_rootPath);
        void Write(string relative)
        {
            var path = Path.Combine(_rootPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[6000]);
        }
        Write(@"60_voice\Dlsite\[架空サークルP] 架空の音声作品\本編\01_はじめ.mp3");
        Write(@"60_voice\Dlsite\[架空サークルP] 架空の音声作品\特典\おまけ.mp3");
        Write(@"60_voice\Dlsite\[架空作家G] 架空の別の音声作品\本編\01_はじめ.mp3");
        Write(@"60_voice\Dlsite\[架空作家G] 架空の別の音声作品\特典\おまけ.mp3");
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = new MediaShelf.App.ViewModels.ShellViewModel(_library, new NullOpener(), new NullDialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        Assert.Equal(["架空サークルP", "架空作家G", "架空作家H"], shell.AuthorItems.Select(a => a.Name).Order(StringComparer.Ordinal));
        var gCount = shell.AuthorItems.Single(a => a.Name == "架空作家G").Count;

        // 作者 → サークル: 「作者^架空作家G」は「作者^架空サークルP」に名前を変え、G の Dlsite の作品は [ ] の中だけを変える（P の作品のフォルダーにはまとめない）
        var toCircle = shell.PlanAuthorFolderMerge(AuthorFolders.Key("架空作家G"), AuthorFolders.Key("架空サークルP"), "架空サークルP");
        Assert.Equal(4, toCircle.Count);
        Assert.All(toCircle, p => Assert.False(p.IntoExists));
        Assert.Equal(3, toCircle.Count(p => Path.GetFileName(p.Into) == "作者^架空サークルP" && Path.GetDirectoryName(p.Into) == Path.GetDirectoryName(p.From)));
        Assert.Contains(toCircle, p => p.From == @"60_voice\Dlsite\[架空作家G] 架空の別の音声作品" && p.Into == @"60_voice\Dlsite\[架空サークルP] 架空の別の音声作品");

        // サークル → 作者: P の作品のフォルダーの [ ] の中を G にする（G の「作者^架空作家G」にはまとめない）
        var work = _library.ListWorks().Single(w => w.SourcePath == @"60_voice\Dlsite\[架空サークルP] 架空の音声作品");
        _library.SetFavorite([work], true);
        var plan = shell.PlanAuthorFolderMerge(AuthorFolders.Key("架空サークルP"), AuthorFolders.Key("架空作家G"), "架空作家G");
        var step = Assert.Single(plan);
        Assert.Equal((@"60_voice\Dlsite\[架空サークルP] 架空の音声作品", @"60_voice\Dlsite\[架空作家G] 架空の音声作品", false), (step.From, step.Into, step.IntoExists));
        Assert.Empty(await shell.MergeAuthorFoldersAsync(plan));

        Assert.Equal(["架空作家G", "架空作家H"], shell.AuthorItems.Select(a => a.Name));
        Assert.Equal(gCount + 1, shell.AuthorItems.Single(a => a.Name == "架空作家G").Count);
        var moved = _library.ListWorks().Single(w => w.Id == work.Id); // 同じ作品（ID）のまま
        Assert.Equal(@"60_voice\Dlsite\[架空作家G] 架空の音声作品", moved.SourcePath);
        Assert.True(moved.IsFavorite);
        Assert.False(Directory.Exists(Path.Combine(_rootPath, @"60_voice\Dlsite\[架空サークルP] 架空の音声作品")));
        Assert.True(File.Exists(Path.Combine(_rootPath, @"60_voice\Dlsite\[架空作家G] 架空の別の音声作品\本編\01_はじめ.mp3")));
    }

    private sealed class NullOpener : MediaShelf.Core.Platform.IFileOpener
    {
        public MediaShelf.Core.Platform.OpenResult Open(string fullPath) => MediaShelf.Core.Platform.OpenResult.Opened;

        public MediaShelf.Core.Platform.OpenResult Reveal(string fullPath) => MediaShelf.Core.Platform.OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }

    [Fact]
    public void RenameFolder_RefusesKeptFoldersAndTheRoot()
    {
        var folder = TopFolder();
        Assert.Contains("使えない", _library.PlanFolderRename(_rootId, folder, "a:b", _library.GetRoots()).Error);
        _library.SetFolderSetting(new FolderSetting(_rootId, folder, FolderHandling.Keep, null));

        Assert.Contains("保管", _library.RenameFolder(_rootId, folder, folder + "_新", _library.GetRoots()));
        Assert.True(Directory.Exists(Path.Combine(_rootPath, folder)));
        Assert.NotNull(_library.PlanFolderRename(_rootId, "", "x", _library.GetRoots()).Error);
    }
}
