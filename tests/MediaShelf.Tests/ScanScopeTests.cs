using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-12 ユーザー指示「あくまでも走査するのは各メディアで登録したフォルダかつ有効なメディアのみとしてください」:
/// 走査は隠していないメディアの対象フォルダーと新着の整理（受信箱のフォルダー・@tmp）だけ。範囲の外の作品はライブラリから外す。
/// フォルダー・ファイル名はすべて架空。
/// </summary>
public sealed class ScanScopeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public ScanScopeTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        foreach (var relative in new[] { @"1_movie\架空の映画.mp4", @"8_backup\架空の映画.mp4", @"9_other\架空の写真.jpg", @"2_photo\架空の写真.jpg" })
            Write(relative);
        _library.RegisterFolder(_rootPath, addToBuiltinMedia: false); // 今の登録のしかた（メディアの対象として足す）
    }

    public void Dispose() => _temp.Dispose();

    private RootStatus Root => Assert.Single(_library.GetRoots());

    private void Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private IReadOnlyList<string> Paths() => _library.ListWorks().Select(w => w.SourcePath).Order(StringComparer.Ordinal).ToList();

    private MediaDefinition Media(string name, MediaKind kind, string ext, string folder) =>
        _library.AddMediaDefinition(name, "", kind, [ext], [new MediaFolder(Root.Root.Id, folder)], null);

    [Fact]
    public void WithoutMediaFolders_TheWholeRootIsScanned()
    {
        _library.ScanRoot(Root);

        Assert.Equal(4, Paths().Count);
    }

    [Fact]
    public void OnlyTheFoldersOfShownMediaAreScanned_AndWorksOutsideAreRemoved()
    {
        _library.ScanRoot(Root); // 前の版: ルート全体を取り込んでいた
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");
        var hidden = Media("架空の画像", MediaKind.Image, ".jpg", "2_photo");
        _store.UpdateMediaDefinition(hidden.Id, hidden.Name, hidden.Icon, hidden: true);

        _library.ScanRoot(Root);

        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
        Assert.True(File.Exists(Path.Combine(_rootPath, @"8_backup\架空の映画.mp4"))); // ファイルはそのまま
    }

    [Fact]
    public void InboxFoldersAndTmpAreScanned()
    {
        Write(@"@tmp\架空の新着.mp4");
        Write(@"7_inbox\架空の受信.mp4");
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");
        _library.SetFolderSetting(new FolderSetting(Root.Root.Id, "7_inbox", FolderHandling.Inbox, null));

        _library.ScanRoot(Root);

        Assert.Equal([@"1_movie\架空の映画.mp4", @"7_inbox\架空の受信.mp4", @"@tmp\架空の新着.mp4"], Paths());
    }

    [Fact]
    public void ScanningAFolderOutsideTheScope_DoesNotAddIt()
    {
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");

        _library.ScanFolders(Root, ["8_backup"]);
        _library.ScanFolders(Root, [""]);

        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
    }

    [Fact]
    public void RemoveWorksOutsideScope_CleansUpWithoutScanning()
    {
        _library.ScanRoot(Root);
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");

        Assert.Equal(3, _library.RemoveWorksOutsideScope());
        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
    }

    /// <summary>2026-11-14 ユーザー希望「メディアフォルダから除去フォルダを設定できるようにしたい。それを走査対象から外したい」。</summary>
    private MediaDefinition Exclude(MediaDefinition media, params string[] folders)
    {
        _library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, media.Folders, media.Grouping, media.ReadAiPrompt,
            [.. folders.Select(f => new MediaFolder(Root.Root.Id, f))]);
        return _library.GetMediaDefinitions().Single(m => m.Id == media.Id);
    }

    [Fact]
    public void ExcludedFolders_AreSaved_AndKeptWhenSavingWithoutThem()
    {
        var media = Exclude(Media("架空の動画", MediaKind.Video, ".mp4", "1_movie"), @"1_movie\架空の除外", @"8_backup");

        Assert.Equal([new MediaFolder(Root.Root.Id, @"1_movie\架空の除外")], media.ExcludedFolders); // 対象フォルダーの外は入れない
        Assert.Equal([new MediaFolder(Root.Root.Id, "1_movie")], media.Folders);

        // 除外を渡さずに保存したら今のまま
        _library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, media.Folders, null);
        Assert.Single(_library.GetMediaDefinitions().Single(m => m.Id == media.Id).ExcludedFolders);
    }

    [Fact]
    public void ExcludedFolders_AreNotScanned_AndTheirWorksAreRemoved()
    {
        Write(@"1_movie\架空の除外\架空の録画.mp4");
        Write(@"1_movie\架空の除外\中\架空の録画2.mp4");
        var media = Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");
        _library.ScanRoot(Root);
        Assert.Equal(3, Paths().Count);

        Exclude(media, @"1_movie\架空の除外");
        Assert.Equal(2, _library.RemoveWorksOutsideScope()); // ディスクを読まずに外す
        _library.ScanRoot(Root);
        _library.ScanFolders(Root, [@"1_movie\架空の除外"]);

        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
        Assert.True(File.Exists(Path.Combine(_rootPath, @"1_movie\架空の除外\架空の録画.mp4"))); // ファイルはそのまま
    }

    [Fact]
    public void ExcludingInsideTheWholeRoot_StillSkipsTheFolder()
    {
        var media = Exclude(Media("架空の動画", MediaKind.Video, ".mp4", ""), "8_backup");

        _library.ScanRoot(Root);

        Assert.DoesNotContain(@"8_backup\架空の映画.mp4", Paths());
        Assert.Contains(@"1_movie\架空の映画.mp4", Paths());
        Assert.False(new MediaMatcher(media).InFolders(Root.Root.Id, @"8_backup\架空の映画.mp4"));
        Assert.True(new MediaMatcher(media).InFolders(Root.Root.Id, @"1_movie\架空の映画.mp4"));
    }

    [Fact]
    public void AFolderExcludedByOneMedia_IsStillScannedForAnotherMedia()
    {
        Write(@"1_movie\架空の写真集\架空の写真.jpg");
        Exclude(Media("架空の動画", MediaKind.Video, ".mp4", "1_movie"), @"1_movie\架空の写真集");
        Media("架空の画像", MediaKind.Image, ".jpg", @"1_movie\架空の写真集");

        _library.ScanRoot(Root);

        Assert.Equal([@"1_movie\架空の写真集\架空の写真.jpg", @"1_movie\架空の映画.mp4"], Paths());
    }

    [Fact]
    public void ExclusionsMove_WhenTheTargetFolderIsRemoved()
    {
        var media = Exclude(Media("架空の動画", MediaKind.Video, ".mp4", "1_movie"), @"1_movie\架空の除外");

        _library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, [new MediaFolder(Root.Root.Id, "2_photo")], null);

        Assert.Empty(_library.GetMediaDefinitions().Single(m => m.Id == media.Id).ExcludedFolders); // 対象の外になった除外は消える
    }

    /// <summary>
    /// 2026-11-12 ユーザー指摘「@KXが表示されたまま…@KXはメディアフォルダに設定していないはず」: フォルダー画面の一番上はメディアの対象フォルダー。
    /// 対象フォルダーの上（登録したフォルダー）は、アドレスバーにも「上へ」の先にも出さない。
    /// </summary>
    [Fact]
    public async Task FolderScreen_ShowsEveryFolderAndFile_NotJustTheMedia()
    {
        // 2026-11-13 ユーザー希望「メディア形式で自動で整理することもなくフラットにしてほしい」: メディアの外のフォルダーも、作品にまとめるファイルも、そのまま並べる
        Write(@"1_movie\架空の棚\架空の続編.mp4");
        Write(@"1_movie\架空の棚\架空の外伝.mp4");
        Write(@"9_memo\架空のメモ.txt");
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");
        _library.ScanRoot(Root);
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs());
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);

        shell.NavigateTo(FolderLocation.OnDisk(_rootPath));
        await shell.FolderLoading;
        var tops = shell.Items.OfType<FolderItem>().Select(f => f.Title).ToList();
        Assert.Contains("1_movie", tops);
        Assert.Contains("9_memo", tops); // メディアのないフォルダーも並ぶ

        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "1_movie"));
        await shell.FolderLoading;
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空の棚"));
        await shell.FolderLoading;
        Assert.Equal(["架空の外伝.mp4", "架空の続編.mp4"], shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal));
        Assert.Equal(["1_movie", "架空の棚"], shell.Breadcrumbs.TakeLast(2).Select(c => c.Label));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
