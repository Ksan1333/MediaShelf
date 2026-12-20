using System.IO;
using MediaShelf.App;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>バックアップの置き場所と古さ（docs/design/features/backup-321.md）。</summary>
[Collection(ViewCollection.Name)]
public sealed class BackupPlacesTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _source;

    public BackupPlacesTests()
    {
        foreach (var (id, drive) in new[] { ("vol-e", "E"), ("vol-d", "D"), ("vol-x", "X") })
            _volumes.Set(id, Directory.CreateDirectory(_temp.Combine(drive)).FullName);
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()));
        _source = Directory.CreateDirectory(_temp.Combine("E", "架空の写真")).FullName;
        Assert.Null(_library.AddMirrorPair(_source, Directory.CreateDirectory(_temp.Combine("D", "家の写し")).FullName));
        Assert.Null(_library.AddMirrorPair(_source, Directory.CreateDirectory(_temp.Combine("X", "持ち出す写し")).FullName)); // 同じ元に、2 つ目の先
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService()));
        shell.LoadBackups();
        return shell;
    }

    [Fact]
    public void Cards_CountCopiesDisksAndPlaces()
    {
        BackupCopy Copy(string disk, bool away, int? days) => new("a", "架空の写真", "disk:1", disk, away, days is { } d ? Now.AddDays(-d) : null);
        string Say(params BackupCopy[] copies) => BackupPlaces.Count(copies, Now, 30).Single() is var c ? $"{c.CopiesText}／{c.DisksText}／{c.AwayText}／{c.HasCopies} {c.HasDisks} {c.HasAway} {c.IsOld}" : "";
        Assert.Equal("コピー 3（元を含む）／ディスク 3 台／別の場所 1・42 日前のまま／True True False True", Say(Copy("disk:2", false, 3), Copy("vol-x", true, 42)));
        Assert.Equal("コピー 3（元を含む）／ディスク 3 台／別の場所 1・30 日前のまま／True True True False", Say(Copy("disk:2", false, 3), Copy("vol-x", true, 30)));
        Assert.Equal("コピー 2（元を含む）／ディスク 1 台／別の場所 なし／False False False False", Say(Copy("disk:1", false, 0), Copy("vol-x", true, null))); // まだ写していない組は数えない
    }

    [Fact]
    public void AwayCopy_IsNotMissedWhileItIsOut_ButSaysWhenItIsOld()
    {
        var pairs = _library.GetMirrorPairs();
        _library.SetMirrorPlace(pairs[1].Id, "実家");
        _store.RecordMirrorRun(pairs[0].Id, BackupRun.Done, DateTime.UtcNow);
        _store.RecordMirrorRun(pairs[1].Id, BackupRun.Done, DateTime.UtcNow.AddDays(-20));
        _volumes.Volumes.RemoveAll(v => v.VolumeId == "vol-x");
        var shell = Shell();
        Assert.Equal(["家", "実家"], shell.Mirrors.Select(m => m.PlaceText));
        Assert.False(shell.BackupNeedsAttention); // つながっていないのが、ふつう
        Assert.Equal(3, Assert.Single(shell.BackupPlaceCards).Copies);

        _store.RecordMirrorRun(pairs[1].Id, BackupRun.Done, DateTime.UtcNow.AddDays(-42));
        shell.LoadBackups();
        Assert.Equal("別の場所のコピーが 42 日前のままです", shell.BackupStateTitle);
        var home = HomeNumbers.Reader(_library, null, null, null, () => 0)();
        Assert.Equal("別の場所のコピーが 42 日前のままです", HomeViewModel.Describe(home, null, DateTime.UtcNow).Single(c => c.Page == ShellViewModel.BackupLabel).Detail);
        shell.AwayLimit = ShellViewModel.AwayLimitOptions.Single(o => o.Days == 60);
        Assert.False(shell.BackupNeedsAttention);
    }

    [Fact]
    public async Task WhenTheAwayDiskIsConnected_ItAsksOnce_EvenUnderAnotherDriveLetter()
    {
        var pair = _library.GetMirrorPairs()[1];
        _library.SetMirrorPlace(pair.Id, MirrorPair.Away);
        _store.RecordMirrorRun(pair.Id, BackupRun.Done, DateTime.UtcNow.AddDays(-5));
        _volumes.Volumes.RemoveAll(v => v.VolumeId == "vol-x");
        var shell = Shell();
        shell.OnDrivesChanged();
        await shell.AwayChecking;
        Assert.Empty(shell.Running.Items);

        Directory.Move(_temp.Combine("X"), _temp.Combine("Y")); // ドライブの文字が変わった
        _volumes.Set("vol-x", _temp.Combine("Y"));
        shell.OnDrivesChanged();
        await shell.AwayChecking;
        var notice = Assert.Single(shell.Running.Items);
        Assert.Equal(("このディスクは「別の場所」のコピーです", "5 日前のままです。そろえますか？", "そろえる…"), (notice.Text, notice.Detail, notice.OpenText));
        notice.Cancel!.Execute(null);
        shell.OnDrivesChanged(); // ほかのドライブが変わった: もう聞いたので、出さない
        await shell.AwayChecking;
        Assert.Empty(shell.Running.Items);
    }
}
