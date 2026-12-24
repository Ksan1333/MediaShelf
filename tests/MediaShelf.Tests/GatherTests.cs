using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>メディアのフォルダーを 1 か所に集める（2026-12-17 ユーザー決定）: 作品の ID・タグ・お気に入りを保ったまま、一覧で選んだものだけ移す。</summary>
public sealed class GatherTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly CatalogStore _store;
    private readonly string _home;
    private readonly string _old;

    public GatherTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), journal: new OperationJournal(_temp.Combine("data", "journal.jsonl")));
        _home = _temp.Combine("E", "Home");
        _old = _temp.Combine("E", "Old");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(_home, @"絵\作者A\絵1.mp4");
        Write(_old, @"写真\旅\写真1.mp4");
        Write(_old, @"本\棚\本1.mp4");
        Write(_old, @"本\ほか\外1.mp4");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static void Write(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    /// <summary>置き場所に「絵」、外に「絵」の 2 つ目（登録ごと）と「本」（登録の中のフォルダー）を持つライブラリ。</summary>
    private async Task<(ShellViewModel Shell, Dialogs Dialogs)> LibraryAsync()
    {
        var home = _library.RegisterFolder(_home, addToBuiltinMedia: false).Root!;
        var photo = _library.RegisterFolder(Path.Combine(_old, "写真"), addToBuiltinMedia: false).Root!;
        var books = _library.RegisterFolder(Path.Combine(_old, "本"), addToBuiltinMedia: false).Root!;
        _library.AddMediaDefinition("絵", "film", MediaKind.Video, ["mp4"], [new MediaFolder(home.Id, "絵"), new MediaFolder(photo.Id, "")], null);
        _library.AddMediaDefinition("本", "book", MediaKind.Video, ["mp4"], [new MediaFolder(books.Id, "棚")], null);
        foreach (var root in _library.GetRoots())
            _library.ScanRoot(root);
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")),
            dataDirectory: _temp.Combine("data")));
        shell.Reload();
        shell.SetLibraryHome(_home);
        await Task.CompletedTask;
        return (shell, dialogs);
    }

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title == title);

    [Fact]
    public void TheList_ShowsEveryOutsideFolder_AndCancelMovesNothing() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        dialogs.Choose = _ => null;

        await shell.GatherMediaFoldersCommand.ExecuteAsync(null);

        Assert.Equal(2, dialogs.Shown!.Count);
        var photo = dialogs.Shown.Single(i => i.MediaNames == "絵");
        Assert.Equal((Path.Combine(_old, "写真"), Path.Combine(_home, "絵", "写真"), 1, GatherState.Ready), (photo.From, photo.To, photo.Works, photo.State)); // 置き場所にある絵の中へ
        Assert.Equal(Path.Combine(_home, "本"), dialogs.Shown.Single(i => i.MediaNames == "本").To); // まだなければメディアの名前で
        Assert.True(File.Exists(Path.Combine(_old, @"写真\旅\写真1.mp4")));
        Assert.False(Directory.Exists(Path.Combine(_home, "本")));
    });

    [Fact]
    public void Gathering_KeepsTheWorksAndTheirTags_AndUndoBringsThemBack() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var before = Work("写真1");
        _library.SetFavorite([before], true);
        Assert.Null(_library.SetWorkTags(before, ["架空のタグ"]));
        var book = Work("本1").Id;
        var photoRoot = before.RootId;
        dialogs.Choose = items => [.. items.Select(i => new GatherChoice(i))];

        await shell.GatherMediaFoldersCommand.ExecuteAsync(null);

        Assert.Contains("2 個のフォルダー（2 件）", shell.StatusText);
        Assert.True(File.Exists(Path.Combine(_home, @"絵\写真\旅\写真1.mp4")));
        Assert.True(File.Exists(Path.Combine(_home, @"本\本1.mp4")));
        Assert.True(File.Exists(Path.Combine(_old, @"本\ほか\外1.mp4"))); // メディアの外のものは動かさない
        var moved = Work("写真1");
        Assert.Equal((before.Id, @"絵\写真\旅\写真1.mp4", true), (moved.Id, moved.SourcePath, moved.IsFavorite));
        Assert.Contains("架空のタグ", moved.Tags);
        Assert.Equal(book, Work("本1").Id);
        Assert.DoesNotContain(_library.GetRoots(), r => r.Root.Id == photoRoot); // 空になった登録は外す
        foreach (var root in _library.GetRoots())
            _library.ScanRoot(root);
        Assert.Equal(3, _library.ListWorks().Count); // 走査し直しても、同じ作品のまま（増えない・消えない）
        Assert.Equal(before.Id, Work("写真1").Id);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(_old, @"写真\旅\写真1.mp4")));
        Assert.True(File.Exists(Path.Combine(_old, @"本\棚\本1.mp4")));
        Assert.Equal((before.Id, true), (Work("写真1").Id, Work("写真1").IsFavorite));
        foreach (var root in _library.GetRoots())
            _library.ScanRoot(root);
        Assert.Equal([before.Id], _library.ListWorks().Where(w => w.Title == "写真1").Select(w => w.Id));
        var media = _library.GetMediaDefinitions().Single(m => m.Name == "絵");
        Assert.Equal(2, media.Folders.Count);
    });

    [Fact]
    public void AMissingFolder_CanBePointedToItsNewPlace_WithoutTouchingFiles() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var before = Work("写真1");
        _library.SetFavorite([before], true);
        var now = _temp.Combine("E", "Elsewhere", "写真の今の場所");
        Directory.CreateDirectory(Path.GetDirectoryName(now)!);
        Directory.Move(Path.Combine(_old, "写真"), now); // ユーザーがエクスプローラーで動かした
        shell.Reload();
        dialogs.Choose = items => [new GatherChoice(items.Single(i => i.State == GatherState.Missing), now)];

        await shell.GatherMediaFoldersCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(now, @"旅\写真1.mp4")));
        var work = _library.ListWorks().Single(w => w.Id == before.Id);
        Assert.True(work.IsFavorite);
        var root = _library.GetRoots().Single(r => r.Root.Id == work.RootId);
        Assert.Equal(Path.Combine(now, @"旅\写真1.mp4"), Path.Combine(root.CurrentPath!, work.SourcePath));
    });

    // ---- なくなったフォルダー（2026-12-17 ユーザー希望「ルートなし系どうにかならない？」） ----

    /// <summary>なくなったフォルダーの作品は一覧に出さず、お手入れに知らせを出す。フォルダーが戻れば、また出る。</summary>
    [Fact]
    public void AMissingFolder_LeavesTheLists_AndComesBackWithTheFolder() => UiThread.Run(async () =>
    {
        var (shell, _) = await LibraryAsync();
        var (folder, away) = (Path.Combine(_old, "写真"), Path.Combine(_old, "別の所"));
        string[] Titles() => [.. shell.LibraryWorks.Select(w => w.Title).Order()];
        Assert.Contains("写真1", Titles());
        Assert.False(shell.HasMissingFolders);

        Directory.Move(folder, away);
        shell.Reload();
        Assert.DoesNotContain("写真1", Titles());
        Assert.Contains("本1", Titles());
        Assert.True(shell.HasMissingFolders);
        Assert.Contains("「お手入れ」で直せます", shell.StatusText);
        Assert.Contains(_library.ListWorks(), w => w.Title == "写真1"); // 記録は残す

        Directory.Move(away, folder);
        shell.Reload();
        Assert.Contains("写真1", Titles());
        Assert.False(shell.HasMissingFolders);
    });

    /// <summary>名前を変えた・途中のフォルダーの名前を変えた・登録したフォルダーの中へ移したものは、今の場所を見つける。違うフォルダーは勧めない。</summary>
    [Theory]
    [InlineData(@"E\Old\写真", @"E\Old\写真（整理済み）", @"E\Old\写真（整理済み）")]
    [InlineData(@"E\Old", @"E\Older", @"E\Older\写真")]
    [InlineData(@"E\Old\写真", @"E\Home\絵\写真", @"E\Home\絵\写真")]
    [InlineData(@"E\Old\写真", @"E\Old\深い\所\名前も違う", null)]
    public async Task TheNewPlace_IsFoundByTheFilesInside(string from, string to, string? found)
    {
        await LibraryAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(_temp.Combine(to))!);
        Directory.Move(_temp.Combine(from), _temp.Combine(to));
        var missing = _library.FindMissingFolders().Single(f => f.Path == Path.Combine(_old, "写真"));
        Assert.Equal((1, found is null ? null : _temp.Combine(found)), (missing.Works, missing.Candidate));
    }

    [Fact]
    public void FixingAMissingFolder_KeepsTheRecords_AndRemovingForgetsOnlyWhatWasChosen() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var (photo, book) = (Work("写真1"), Work("本1"));
        _library.SetFavorite([photo, book], true);
        var now = Path.Combine(_old, "写真（整理済み）");
        Directory.Move(Path.Combine(_old, "写真"), now);
        Directory.Move(Path.Combine(_old, "本"), _temp.Combine("E", "どこか"));
        shell.Reload();

        // やめれば何も変わらない
        dialogs.Fix = _ => null;
        await shell.FixMissingFoldersCommand.ExecuteAsync(null);
        Assert.Equal(2, _library.GetRoots().Count(r => r.State == RootState.Missing));

        dialogs.Fix = folders => [.. folders.Select(f => new MissingFolderChoice(f, f.Candidate))]; // 本は今の場所が分からないので、記録を消す
        await shell.FixMissingFoldersCommand.ExecuteAsync(null);

        var fixedWork = _library.ListWorks().Single(w => w.Id == photo.Id);
        Assert.True(fixedWork.IsFavorite);
        Assert.Equal(now, _library.GetRoots().Single(r => r.Root.Id == fixedWork.RootId).CurrentPath);
        Assert.DoesNotContain(_library.ListWorks(), w => w.Id == book.Id);
        Assert.True(File.Exists(_temp.Combine("E", "どこか", "棚", "本1.mp4"))); // ファイルには触れない
        Assert.False(shell.HasMissingFolders);
        Assert.Contains("1 件の場所を直しました", shell.StatusText);
        Assert.Contains("1 個のフォルダーの記録を消しました", shell.StatusText);
    });

    /// <summary>選んでいるあいだに戻ったフォルダーの記録は、消すと決めていても消さない。</summary>
    [Fact]
    public void AFolderThatCameBack_IsNotForgotten() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var (folder, away) = (Path.Combine(_old, "写真"), _temp.Combine("E", "よそ"));
        Directory.Move(folder, away);
        shell.Reload();
        dialogs.Fix = folders =>
        {
            Directory.Move(away, folder);
            return [.. folders.Select(f => new MissingFolderChoice(f, null))];
        };
        await shell.FixMissingFoldersCommand.ExecuteAsync(null);
        Assert.Contains(shell.LibraryWorks, w => w.Title == "写真1");
    });

    /// <summary>なくなったフォルダーが使われなくなっても、作品の記録があれば黙って消さない（一覧にないので 0 件に見える）。</summary>
    [Fact]
    public void AnUnusedMissingFolder_IsNotForgottenWithoutAsking() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var root = Work("写真1").RootId;
        Directory.Move(Path.Combine(_old, "写真"), _temp.Combine("E", "よそ"));
        shell.Reload();
        dialogs.Answer = false;
        var media = _library.GetMediaDefinitions().Single(m => m.Name == "絵");
        var edit = shell.BeginMediaEdit(shell.MediaRows.Single(m => m.Name == "絵"))!.Initial;
        await shell.SaveMediaAsync(media.Id, edit with { Folders = [.. media.Folders.Where(f => f.RootId != root)] });
        Assert.Contains("使われなくなりました", Assert.Single(dialogs.Asked));
        Assert.Contains(_library.ListWorks(), w => w.Title == "写真1");
    });

    [Fact]
    public void AKeptFolder_IsShownButNotMoved() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var photo = _library.GetRoots().Single(r => r.CurrentPath == Path.Combine(_old, "写真"));
        _library.SetFolderSetting(new FolderSetting(photo.Root.Id, "", FolderHandling.Keep, null));
        dialogs.Choose = _ => null;
        await shell.GatherMediaFoldersCommand.ExecuteAsync(null);
        Assert.Equal(GatherState.Blocked, dialogs.Shown!.Single(i => i.MediaNames == "絵").State);
    });

    [Fact]
    public void WhenTheRecordsCannotBeMoved_TheFolderGoesBack()
    {
        // ライブラリにない場所から移そうとしたとき
        var from = _temp.Combine("E", "Unknown");
        Write(from, "a.mp4");
        var (error, _) = _library.MoveFolderTree(from, Path.Combine(_home, "Unknown"));
        Assert.NotNull(error);
        Assert.True(File.Exists(Path.Combine(from, "a.mp4")));
        Assert.False(Directory.Exists(Path.Combine(_home, "Unknown")));
    }

    [Fact]
    public void AWatchedFolder_CanStillBeMoved()
    {
        // 本体は登録したフォルダーを見張っている。見張ったままでも移せること
        var from = Path.Combine(_old, "写真");
        using var watcher = new FileSystemWatcher(from) { IncludeSubdirectories = true, EnableRaisingEvents = true };
        Assert.Null(LibraryService.RenameLoose(from, Path.Combine(_old, "写真2")));
    }

    /// <summary>フォルダーの名前を変えても、メディア・解除した印・並べ方・ピン留め・探すフォルダーが、同じフォルダーを指し続ける。</summary>
    [Fact]
    public void ARenamedFolder_KeepsItsMediaAndSettings() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var book = Work("本1");
        var root = _library.GetRoots().Single(r => r.Root.Id == book.RootId);
        Write(_old, @"本\棚\解除.mp4");
        _library.ScanRoot(root);
        _library.ExcludeWorks([Work("解除")]);
        var key = root.Root.Id + "|棚";
        var (before, after) = (Path.Combine(_old, "本", "棚"), Path.Combine(_old, "本", "書棚"));
        new ViewSettingsStore(_temp.Combine("data", "settings.json")).Save(new ViewSettings(
            FolderViews: new() { [key] = new FolderViewSettings(SortBy.Size, true) }, PinnedPlaces: [new("メディア別", "x", key, "棚")],
            RecentFolders: [before], ContentFolders: [Path.Combine(before, "中")], DuplicateFolders: [before],
            RecentDestinations: [new(root.Root.Id, @"棚\中")]));
        shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")),
            dataDirectory: _temp.Combine("data")));
        shell.Reload();
        dialogs.Name = "書棚";

        shell.PrepareCardMenu(new FolderItem(new FolderLocation(root.Root.Id, "棚"), "棚", 1, 0));
        await shell.CardActionCommand.ExecuteAsync("rename-folder");

        Assert.True(Directory.Exists(after));
        Assert.Equal("書棚", Assert.Single(_library.GetMediaDefinitions().Single(m => m.Name == "本").Folders).RelativePath);
        Assert.Equal("書棚", Assert.Single(shell.MediaRows.Single(m => m.Name == "本").Media.Folders).RelativePath);
        _library.ScanRoot(root);
        Assert.DoesNotContain(_library.ListWorks(), w => w.Title == "解除"); // 解除した作品は、戻ってこない
        var saved = new ViewSettingsStore(_temp.Combine("data", "settings.json")).Load();
        var now = root.Root.Id + "|書棚";
        Assert.Equal(SortBy.Size, saved.FolderViews![now].SortBy);
        Assert.Equal((now, "書棚"), (saved.PinnedPlaces![0].Group, saved.PinnedPlaces[0].Name));
        Assert.Equal([after], saved.RecentFolders!);
        Assert.Equal([Path.Combine(after, "中")], saved.ContentFolders!);
        Assert.Equal([after], saved.DuplicateFolders!);
        Assert.Equal([new(root.Root.Id, @"書棚\中")], saved.RecentDestinations!); // 前の名前のフォルダーを作り直さない
    });

    /// <summary>登録したフォルダーの上のフォルダーの名前を変えても、中の作品は同じ作品のまま見える。</summary>
    [Fact]
    public void ARenamedFolderAboveTheLibrary_KeepsTheWorks() => UiThread.Run(async () =>
    {
        var (shell, dialogs) = await LibraryAsync();
        var before = Work("写真1");
        _library.SetFavorite([before], true);
        dialogs.Name = "New";

        shell.PrepareCardMenu(new FolderItem(FolderLocation.OnDisk(_old), "Old", 0, 0));
        await shell.CardActionCommand.ExecuteAsync("rename-folder");

        Assert.True(Directory.Exists(_temp.Combine("E", "New", "写真")));
        Assert.False(shell.HasMissingFolders);
        Assert.Contains(shell.LibraryWorks, w => w.Id == before.Id && w.IsFavorite);
        Assert.Contains(shell.LibraryWorks, w => w.Title == "本1");
        Assert.Equal(2, _library.GetMediaDefinitions().Single(m => m.Name == "絵").Folders.Count);
    });

    [Fact]
    public void SavedRecords_FollowTheFolder()
    {
        var store = new Store(_temp.Combine("data", "collect.db"));
        store.RecordSaved(Sources.Pixiv, "1", null, null, Path.Combine(_old, @"写真\a.jpg"));
        store.RecordSaved(Sources.Pixiv, "2", null, null, Path.Combine(_old, @"写真館\b.jpg"));
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv), Path.Combine(_old, "写真"));
        store.SetSetting("ほかの設定", Path.Combine(_old, "写真"));

        Assert.Equal(1, store.RebaseSavedPaths(Path.Combine(_old, "写真"), Path.Combine(_home, "写真")));

        Assert.Equal(Path.Combine(_home, @"写真\a.jpg"), store.GetSavedPath(Sources.Pixiv, "1"));
        Assert.Equal(Path.Combine(_old, @"写真館\b.jpg"), store.GetSavedPath(Sources.Pixiv, "2")); // 名前の頭が同じだけの隣のフォルダーは変えない
        Assert.Equal(Path.Combine(_home, "写真"), store.GetSetting(SettingKeys.SaveFolderFor(Sources.Pixiv)));
        Assert.Equal(Path.Combine(_old, "写真"), store.GetSetting("ほかの設定"));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public Func<IReadOnlyList<GatherItem>, IReadOnlyList<GatherChoice>?> Choose { get; set; } = _ => null;

        public IReadOnlyList<GatherItem>? Shown { get; private set; }

        public string? PickFolder(string title) => null;

        public string? Name { get; set; }

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => Name;

        public Func<IReadOnlyList<MissingFolder>, IReadOnlyList<MissingFolderChoice>?> Fix { get; set; } = _ => null;

        public IReadOnlyList<MissingFolderChoice>? ConfirmMissingFolders(IReadOnlyList<MissingFolder> folders) => Fix(folders);

        public bool Answer { get; set; } = true;

        public List<string> Asked { get; } = [];

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked.Add(heading);
            return Answer;
        }

        public IReadOnlyList<GatherChoice>? ConfirmGather(string home, IReadOnlyList<GatherItem> items) => Choose(Shown = items);
    }
}
