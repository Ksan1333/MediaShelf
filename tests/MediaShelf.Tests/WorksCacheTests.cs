using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 起動のキャッシュ（2026-11-12 ユーザー希望「ライブラリを開くと読み込みに時間がかかるため、フォルダはキャッシュから読み込んで…」）。
/// 前回の作品の一覧をファイルに残し、起動したらまずそれを出す。裏で DB を読み直し、違っていたときだけ差し替える。
/// </summary>
public sealed class WorksCacheTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public WorksCacheTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        var root = DemoLibrary.Create(_temp.Combine("E"));
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Data => _temp.Combine("data");

    private string CacheFile => Path.Combine(Data, WorksCache.FileName);

    private ShellViewModel Shell()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: Data);
        TestShell.Flat(shell);
        return shell;
    }

    /// <summary>キャッシュのファイルを書いた時刻（なければ null）。</summary>
    private DateTime? CacheStamp => File.Exists(CacheFile) ? File.GetLastWriteTimeUtc(CacheFile) : null;

    /// <summary>裏で書くキャッシュのファイルが、前のもの（書かせる前の <see cref="CacheStamp"/>）から書き換わるまで待つ。</summary>
    private async Task WaitForCacheAsync(DateTime? before)
    {
        for (var i = 0; i < 200 && (CacheStamp is not { } now || now == before); i++)
            await Task.Delay(50);
        Assert.NotEqual(before, CacheStamp);
        await Task.Delay(100); // 書き終わり（一時ファイルから置き換える）
    }

    [Fact]
    public void Serialize_RoundTripsEveryField()
    {
        var work = new WorkSummary("id-1", "root-1", @"30_manga\作者^架空作家\架空の本.zip", WorkUnit.File, MediaKind.Manga, "架空の本",
            AgeRating.R18, true, "理由", Availability.Online, 12345, new DateTime(2026, 11, 12, 1, 2, 3, DateTimeKind.Utc), @"thumbs\a.jpg", ThumbnailMode.ZipFirstImage)
        {
            MainExtension = "zip",
            PreviousName = "前の名前.zip",
            IsFavorite = true,
            HasAiTags = true,
            AgeRatingIsManual = true,
            AiAgeRating = AgeRating.R15, // 2026-11-21
            SiteAgeRating = AgeRating.R18,
            CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            ModifiedAt = new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc),
            ReviewedAt = null,
            PlayTime = TimeSpan.FromMinutes(42),
            Tags = ["架空のタグ", "もう一つ"],
            Facts = [new NameFact("author", "架空作家", "bracket"), new NameFact("tag", "架空のタグ", "hash")],
        };
        var plain = new WorkSummary("id-2", "root-1", "b.mp4", WorkUnit.File, MediaKind.Video, "b", AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UnixEpoch);

        var bytes = WorksCache.Serialize([work, plain]);
        var back = WorksCache.Deserialize(bytes)!;

        Assert.Equal(2, back.Count);
        var a = back[0];
        Assert.Equal(work with { Tags = a.Tags, Facts = a.Facts }, a);
        Assert.Equal(work.Tags, a.Tags);
        Assert.Equal(work.Facts, a.Facts);
        Assert.Equal(DateTimeKind.Utc, a.UpdatedAt.Kind);
        Assert.Equal(plain with { Tags = back[1].Tags, Facts = back[1].Facts }, back[1]);
        Assert.Equal(bytes, WorksCache.Serialize(back)); // 同じ一覧なら同じバイト列（DB と比べるのに使う）
        Assert.Null(WorksCache.Deserialize([.. bytes.Take(bytes.Length / 2)])); // 壊れたファイルは使わない
        Assert.Null(WorksCache.Deserialize([1, 2, 3]));
    }

    /// <summary>
    /// 登録したフォルダーがなくなっているあいだの起動では、キャッシュからも作品を出さない。そのあいだに書いたキャッシュには DB の印を付けないので、
    /// フォルダーが戻れば（DB は変わっていない）、次の起動で作品が戻る。
    /// </summary>
    [Fact]
    public void AMissingFolder_IsNotShownFromTheCache_AndComesBackLater() => UiThread.Run(async () =>
    {
        var folder = _library.GetRoots().Single().CurrentPath!;
        var started = CacheStamp;
        var first = Shell();
        await first.ReloadAsync();
        await WaitForCacheAsync(started);
        var count = first.LibraryWorks.Count;
        Assert.True(count > 0);

        Directory.Move(folder, folder + "x");
        var second = Shell();
        Assert.True(await second.ShowCachedLibraryAsync());
        Assert.Empty(second.LibraryWorks);
        Assert.True(second.HasMissingFolders);
        File.Delete(CacheFile); // なくなっているあいだの一覧で書き直させる
        started = CacheStamp;
        var third = Shell();
        await third.ReloadAsync();
        await WaitForCacheAsync(started);

        Directory.Move(folder + "x", folder);
        var last = Shell();
        await last.ShowCachedLibraryAsync();
        await last.ReloadAsync();
        Assert.Equal(count, last.LibraryWorks.Count);
        Assert.False(last.HasMissingFolders);
    });

    /// <summary>
    /// 2 回目の起動はキャッシュから出す（DB を読む前に同じ件数の一覧が出る）。DB と同じなら読み直しても一覧を差し替えない。
    /// 前回のあとで DB が変わっていれば、読み直したときに差し替え、キャッシュも書き換える。
    /// </summary>
    [Fact]
    public void SecondStart_ShowsTheCache_AndReplacesItOnlyWhenTheDatabaseDiffers() => UiThread.Run(async () =>
    {
        var first = Shell();
        Assert.False(await first.ShowCachedLibraryAsync()); // まだキャッシュがない
        var started = CacheStamp;
        await first.ReloadAsync();
        await WaitForCacheAsync(started);
        var count = first.Roots.Single().WorkCount;
        first.SelectedNav = first.NavItems.Single(n => n.Label == "動画");
        await first.TreeFoldersLoading; // 2026-11-23: 作品のない本物のフォルダーのカードは裏で読んでから足す
        var videos = first.Items.Count;

        var second = Shell();
        Assert.True(await second.ShowCachedLibraryAsync());
        Assert.True(second.IsShowingCachedWorks);
        Assert.Equal(count, second.Roots.Single().WorkCount);
        second.SelectedNav = second.NavItems.Single(n => n.Label == "動画");
        await second.TreeFoldersLoading;
        Assert.Equal(videos, second.Items.Count);
        var shown = second.Items;
        await second.ReloadAsync();
        Assert.False(second.IsShowingCachedWorks);
        Assert.Same(shown, second.Items); // DB と同じ: 作り直さない

        // 前回のあとで DB が変わった（ほかの画面でお気に入りにした）
        var video = _library.ListWorks().First(w => w.Kind == MediaKind.Video);
        _library.SetFavorite([video], true);
        var third = Shell();
        Assert.True(await third.ShowCachedLibraryAsync());
        third.SelectedNav = third.NavItems.Single(n => n.Label == "動画");
        // 2026-11-22: メディアはフォルダーの階層で開く（いちばん上はフォルダーのカード）ので、作品の行は一覧の作品から探す
        Assert.False(third.Works.Single(r => r.Work.Id == video.Id).Work.IsFavorite); // キャッシュは前のまま
        var changed = CacheStamp;
        await third.ReloadAsync();
        Assert.True(third.Works.Single(r => r.Work.Id == video.Id).Work.IsFavorite); // 読み直したら差し替える
        await WaitForCacheAsync(changed);
        Assert.True(WorksCache.Deserialize(WorksCache.ReadFile(Data)!.Payload)!.Single(w => w.Id == video.Id).IsFavorite);
    });

    /// <summary>
    /// 2026-11-19: キャッシュを書いたあと DB に書き込みがなければ（DB の印が同じ）、起動しても DB から全部を読み直さない。
    /// 書き込みがあれば（このアプリでも、ほかのツールでも）読み直す。
    /// </summary>
    [Fact]
    public void SecondStart_SkipsTheFullRead_OnlyWhileTheDatabaseIsUnchanged() => UiThread.Run(async () =>
    {
        var first = Shell();
        var started = CacheStamp;
        await first.ReloadAsync();
        await WaitForCacheAsync(started);
        Assert.Equal(1, first.FullLoadCount);
        Assert.NotNull(WorksCache.ReadFile(Data)!.Token); // DB から読んだ一覧なので印が付く

        // 何も書いていない: 読み直さない（何度起動しても）
        for (var i = 0; i < 2; i++)
        {
            var again = Shell();
            Assert.True(await again.ShowCachedLibraryAsync());
            var shown = again.Items;
            await again.ReloadAsync();
            Assert.Equal(0, again.FullLoadCount);
            Assert.False(again.IsShowingCachedWorks);
            Assert.Same(shown, again.Items);
        }

        // ほかのツールが DB の題を書き換えた（このアプリを通さない書き込み）: 読み直して差し替える
        var target = _library.ListWorks().First(w => w.Kind == MediaKind.Video);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(Data, "library.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE works SET title = '架空の書き換え' WHERE id = $id;";
            command.Parameters.AddWithValue("$id", target.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var changed = Shell();
        Assert.True(await changed.ShowCachedLibraryAsync());
        var written = CacheStamp;
        await changed.ReloadAsync();
        Assert.Equal(1, changed.FullLoadCount);
        changed.SelectedNav = changed.NavItems.Single(n => n.Label == "動画");
        Assert.Equal("架空の書き換え", changed.Works.Single(r => r.Work.Id == target.Id).Work.Title);
        await WaitForCacheAsync(written);

        // 書き直したキャッシュは新しい印付きなので、次は読み直さない
        var next = Shell();
        Assert.True(await next.ShowCachedLibraryAsync());
        await next.ReloadAsync();
        Assert.Equal(0, next.FullLoadCount);
        next.SelectedNav = next.NavItems.Single(n => n.Label == "動画");
        Assert.Equal("架空の書き換え", next.Works.Single(r => r.Work.Id == target.Id).Work.Title);
    });

    /// <summary>前の版のキャッシュ（印のない形）も読めて、DB と比べてから使う。</summary>
    [Fact]
    public void OldCacheWithoutToken_IsShown_ThenCheckedAgainstTheDatabase() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Data);
        File.WriteAllBytes(CacheFile, WorksCache.Serialize(_library.ListWorks(includeMissing: false)));
        var shell = Shell();
        Assert.True(await shell.ShowCachedLibraryAsync());
        Assert.Null(WorksCache.ReadFile(Data)!.Token);
        await shell.ReloadAsync();
        Assert.Equal(1, shell.FullLoadCount);
    });

    /// <summary>壊れたキャッシュは使わず、ふつうに DB から読む。</summary>
    [Fact]
    public void BrokenCache_IsIgnored() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Data);
        File.WriteAllBytes(CacheFile, [77, 83, 87, 67, 1, 0, 0, 0, 9, 9, 9]);
        var shell = Shell();
        Assert.False(await shell.ShowCachedLibraryAsync());
        await shell.ReloadAsync();
        Assert.True(shell.Roots.Single().WorkCount > 0);
    });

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
