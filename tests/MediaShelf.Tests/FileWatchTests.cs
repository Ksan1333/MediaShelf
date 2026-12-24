using System.IO;
using System.IO.Compression;
using System.Text;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>壊れたファイルの見張り（2026-12-20。docs/design/features/integrity.md）。E のライブラリを D に写した形で確かめる。</summary>
[Collection(ViewCollection.Name)]
public sealed class FileWatchTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _bin;
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _shelf;
    private TimeSpan _later;
    private readonly string _backup;

    public FileWatchTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        _bin = new FakeRecycleBin { Holding = _temp.Combine("bin") };
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), _bin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            UtcNow = () => DateTime.UtcNow + _later,
        };
        _shelf = Directory.CreateDirectory(_temp.Combine("E", "架空の棚")).FullName;
        _backup = Directory.CreateDirectory(_temp.Combine("D", "写し")).FullName;
        Assert.Null(_library.AddRoot(_shelf).Error);
    }

    public void Dispose() => _temp.Dispose();

    private string Write(string name, string text)
    {
        var path = Path.Combine(_shelf, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>1 バイトだけ書き換えて、更新日時を戻す（ディスクの上で壊れたのと同じ形）。</summary>
    private static void Damage(string path, int? at = null)
    {
        var time = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        bytes[at ?? bytes.Length / 2] ^= 0x55;
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
    }

    /// <summary>棚を D へ写して、完全バックアップの組にする。</summary>
    private void BackUp()
    {
        Assert.Null(_library.AddMirrorPair(_shelf, _backup));
        foreach (var file in Directory.EnumerateFiles(_shelf, "*", SearchOption.AllDirectories))
        {
            var to = Path.Combine(_backup, Path.GetRelativePath(_shelf, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, overwrite: true);
            File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(file));
        }
    }

    [Fact]
    public void ChangedContentWithSameStamp_IsBroken_AndAnOwnersChangeIsNot()
    {
        var broken = Write("壊れる.txt", "見本の文章です");
        var edited = Write("書き直す.txt", "前の文章です");
        Assert.Equal((2, 0), (_library.RunWatch(true).Checked, _library.GetWatchProblems().Count));
        Assert.Equal(0, _library.RunWatch(false).Checked); // 90 日たつまでは読み直さない

        Damage(broken);
        File.WriteAllText(edited, "新しい文章です");
        File.SetLastWriteTimeUtc(edited, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(1, _library.RunWatch(false).Checked); // 変わったと分かるものだけ
        Assert.Empty(_library.GetWatchProblems());

        _later = TimeSpan.FromDays(91);
        Assert.Equal(2, _library.RunWatch(false).Checked);
        var problem = Assert.Single(_library.GetWatchProblems());
        Assert.Equal((broken, WatchState.Broken), (problem.Path, problem.State));
        Assert.NotNull(problem.OkAtUtc);

        Damage(broken); // もう一度同じ所を反転すると、元の中身に戻る
        _library.RunWatch(true);
        Assert.Empty(_library.GetWatchProblems());
    }

    [Fact]
    public void FilesThatCannotBeOpened_AreUnreadable()
    {
        using (var bitmap = new SKBitmap(400, 300))
        {
            bitmap.Erase(SKColors.SteelBlue);
            for (var i = 0; i < 400 * 300; i++)
                bitmap.SetPixel(i % 400, i / 400, new SKColor((uint)(0xFF000000 | (i * 2654435761))));
            foreach (var (name, format) in new[] { ("よい.jpg", SKEncodedImageFormat.Jpeg), ("よい.png", SKEncodedImageFormat.Png) })
            {
                using var data = bitmap.Encode(format, 90);
                File.WriteAllBytes(Path.Combine(_shelf, name), data.ToArray());
                File.WriteAllBytes(Path.Combine(_shelf, name.Replace("よい", "切れた")), data.ToArray()[..(int)(data.Size / 2)]);
            }
        }
        File.WriteAllBytes(Path.Combine(_shelf, "空の写真.jpg"), new byte[5000]);
        var good = Path.Combine(_shelf, "よい.zip");
        using (var zip = ZipFile.Open(good, ZipArchiveMode.Create))
        {
            using var entry = zip.CreateEntry("a.txt", CompressionLevel.NoCompression).Open();
            entry.Write(Encoding.UTF8.GetBytes(new string('a', 4000)));
        }
        File.Copy(good, Path.Combine(_shelf, "壊れた.zip"));
        Damage(Path.Combine(_shelf, "壊れた.zip"), 2000); // 中身の 1 バイト（目録は無事なので、CRC でしか分からない）
        File.WriteAllBytes(Path.Combine(_shelf, "切れた.zip"), File.ReadAllBytes(good)[..3000]);
        Write("切れた.pdf", "%PDF-1.7\n1 0 obj\n<< /Type /Catalog");
        File.WriteAllBytes(Path.Combine(_shelf, "切れた.mp4"), [0, 0, 0, 16, .. "ftypisom"u8, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, .. "mdat"u8, .. new byte[200]]);
        File.WriteAllBytes(Path.Combine(_shelf, "よい.mp4"), [0, 0, 0, 16, .. "ftypisom"u8, 0, 0, 0, 0, 0, 0, 0, 8, .. "moov"u8, 0, 0, 0, 16, .. "mdat"u8, .. new byte[8]]);
        Write("名前だけ.exe", "書庫ではない");

        _library.RunWatch(true);

        Assert.Equal(new[] { "切れた.jpg", "切れた.png", "空の写真.jpg", "壊れた.zip", "切れた.zip", "切れた.pdf", "切れた.mp4" }.Order(StringComparer.Ordinal),
            _library.GetWatchProblems().Select(p => Path.GetFileName(p.Path)).Order(StringComparer.Ordinal));
        Assert.All(_library.GetWatchProblems(), p => Assert.True(p is { State: WatchState.Unreadable, Detail.Length: > 0, CopyPath: null }));
    }

    [Fact]
    public void Restore_UsesTheBackup_AndKeepsTheBrokenOneInTheRecycleBin()
    {
        var path = Write(@"本\見本.txt", "正しい中身です");
        BackUp();
        _library.RunWatch(true);
        Damage(path);
        var damaged = File.ReadAllBytes(path);
        _library.RunWatch(true); // 壊れていることはまだ分からない（90 日たっていない）
        _later = TimeSpan.FromDays(91);
        _library.RunWatch(true);

        var problem = Assert.Single(_library.GetWatchProblems());
        Assert.Equal(Path.Combine(_backup, @"本\見本.txt"), problem.CopyPath);
        Assert.Null(_library.RestoreFromBackup(path));

        Assert.Equal("正しい中身です", File.ReadAllText(path));
        Assert.Equal(damaged, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_temp.Combine("bin"), "*", SearchOption.AllDirectories))));
        Assert.Empty(_library.GetWatchProblems());
        Assert.Equal(0, _library.RunWatch(true).Checked); // 戻したものは、調べ終わっている
    }

    [Fact]
    public void Restore_IsRefused_WhenTheBackupIsNotTheRecordedContent()
    {
        var path = Write("見本.txt", "正しい中身です");
        BackUp();
        _library.RunWatch(true);
        Damage(path);
        var damaged = File.ReadAllBytes(path);
        _later = TimeSpan.FromDays(91);
        _library.RunWatch(true);
        Assert.NotNull(Assert.Single(_library.GetWatchProblems()).CopyPath);

        Damage(Path.Combine(_backup, "見本.txt"), 1); // 調べたあとで、控えも壊れた
        Assert.Contains("正しいコピーが見つかりません", _library.RestoreFromBackup(path));
        Assert.Equal(damaged, File.ReadAllBytes(path));
        Assert.Empty(_bin.Recycled);

        _library.RunWatch(true);
        Assert.Null(Assert.Single(_library.GetWatchProblems()).CopyPath); // 次に調べると「戻せるコピーはありません」
    }

    [Fact]
    public void Restore_IsRefused_WhenTheFileChangedAfterTheCheck()
    {
        var path = Write("見本.txt", "正しい中身です");
        BackUp();
        _library.RunWatch(true);
        Damage(path);
        _later = TimeSpan.FromDays(91);
        _library.RunWatch(true);
        File.WriteAllText(path, "持ち主が書き直した");
        Assert.Contains("変わっています", _library.RestoreFromBackup(path));
        Assert.Equal("持ち主が書き直した", File.ReadAllText(path));
    }

    /// <summary>照合で違ったとき、記録があればどちらが壊れたかを答え、なければ「中身が違う」。</summary>
    [Fact]
    public void Verify_SaysWhichSideIsBroken()
    {
        var source = Write("元が壊れる.txt", "見本の中身 1");
        Write("先が壊れる.txt", "見本の中身 2");
        BackUp();
        _library.RunWatch(true);
        Write("記録がない.txt", "見本の中身 3");
        File.Copy(Path.Combine(_shelf, "記録がない.txt"), Path.Combine(_backup, "記録がない.txt"));
        Damage(source);
        Damage(Path.Combine(_backup, "先が壊れる.txt"));
        Damage(Path.Combine(_backup, "記録がない.txt"));

        _library.RunMirrorVerify(_library.PlanMirrorVerify(Assert.Single(_library.GetMirrorPairs())));

        Assert.Equal([("元が壊れる.txt", MirrorVerifyProblem.SourceBroken), ("先が壊れる.txt", MirrorVerifyProblem.TargetBroken), ("記録がない.txt", MirrorVerifyProblem.Different)],
            _library.GetMirrorVerifyProblems().Select(p => (p.Path, p.Kind)).OrderBy(p => p.Path[0] switch { '元' => 0, '先' => 1, _ => 2 }));
    }

    /// <summary>重複を探しても、同じ大きさ・更新日時の間は、最初の指紋を壊れた中身のもので上書きしない。</summary>
    [Fact]
    public void FindingDuplicates_DoesNotForgetTheGoodHash()
    {
        var path = Write("a.txt", "同じ中身です");
        Write("b.txt", "同じ中身です");
        _library.RunWatch(true);
        Damage(path);
        _library.FindDuplicates([_shelf]);
        _later = TimeSpan.FromDays(91);
        _library.RunWatch(true);
        Assert.Equal(path, Assert.Single(_library.GetWatchProblems()).Path);
    }

    /// <summary>アプリの中で移した・名前を変えたものは、指紋を引き継ぐ（そのあとの変化に気づける）。名前の前が同じ隣のフォルダーは変えない。</summary>
    [Fact]
    public void Relocating_CarriesTheHash()
    {
        var inside = Write(@"本\🍓一\見本.txt", "中身 1");
        var beside = Write(@"本\一の続き\見本.txt", "中身 2");
        _library.RunWatch(true);
        _store.RelocateContentHashes([(Path.Combine(_shelf, @"本\🍓一"), Path.Combine(_shelf, @"本\二"))]);
        Assert.Null(_store.GetWatchedFile(inside));
        Assert.Equal(Path.Combine(_shelf, @"本\二\見本.txt"), _store.GetWatchedFile(Path.Combine(_shelf, @"本\二\見本.txt"))?.Path);
        Assert.NotNull(_store.GetWatchedFile(beside));
    }

    [Fact]
    public void MovingThroughTheJournal_CarriesTheHash()
    {
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        var library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), _bin, journal);
        var path = Write("見本.txt", "中身です");
        library.RunWatch(true);
        var to = Path.Combine(_shelf, "別の名前.txt");
        Assert.Null(new MoveExecutor(journal, library.MoveEnvironment).Execute([new PlannedMove(path, to)]).Error);
        Assert.Equal((to, WatchState.Ok), (_store.GetWatchedFile(to)!.Path, _store.GetWatchedFile(to)!.State));
        Assert.Equal(0, library.RunWatch(true).Checked); // 読み直さない
    }

    [Fact]
    public void Cancelled_ContinuesNextTime_AndGoneFilesAreForgotten()
    {
        for (var i = 0; i < 5; i++)
            Write($"{i}.txt", $"中身 {i}");
        using var cancel = new CancellationTokenSource();
        var seen = 0;
        var first = _library.RunWatch(true, new Relay(p =>
        {
            if (!p.Counting && p.DoneFiles == 2 && seen++ == 0)
                cancel.Cancel();
        }), cancel.Token);
        Assert.True(first.Cancelled);
        Assert.Equal(5, first.Checked + first.Left);
        Assert.Equal(first.Left, _library.RunWatch(true).Checked);
        Assert.Equal(5, _library.CountWatched().Checked);

        File.Delete(Path.Combine(_shelf, "3.txt"));
        _library.RunWatch(true);
        Assert.Equal(4, _library.CountWatched().Checked);
    }

    [Fact]
    public async Task CareCard_AndThePage_ShowWhatToCheck_AndRestoreOnlyAfterConfirming()
    {
        var path = Write("見本.txt", "正しい中身です");
        BackUp();
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.SetFeature(Feature.Watch, false);
        Assert.DoesNotContain(shell.CareCards, c => c.Page == ShellViewModel.WatchLabel);
        Assert.False(shell.CanShowPage(ShellViewModel.WatchLabel));
        shell.SetFeature(Feature.Watch, true);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare);
        var card = shell.CareCards.Single(c => c.Page == ShellViewModel.WatchLabel);
        Assert.Equal(("まだ調べていません", "調べる"), (card.State, card.Action));

        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.Equal(("壊れたファイルはありません", "調べる", false), (card.State, card.Action, shell.IsWatching));
        Damage(path);
        _later = TimeSpan.FromDays(91);
        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.Equal(("壊れた疑いが 1 件", "見る", true), (card.State, card.Action, card.NeedsAttention));

        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.True(shell.IsWatchPage);
        await shell.WatchLoading;
        var row = Assert.Single(shell.WatchRows);
        Assert.True(row.CanRestore);
        await shell.RestoreWatchedCommand.ExecuteAsync(row); // 断る
        Assert.NotEqual("正しい中身です", File.ReadAllText(path));
        dialogs.Answer = true;
        await shell.RestoreWatchedCommand.ExecuteAsync(row);
        Assert.Equal("正しい中身です", File.ReadAllText(path));
        Assert.False(shell.HasWatchProblems);
        shell.PageUpCommand.Execute(null);
        Assert.True(shell.IsCarePage);
    }

    [Fact]
    public async Task IdleWatch_RunsOnlyWhenChosen_AndWaitsADayAfterFinishing()
    {
        Write("見本.txt", "中身です");
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.SetFeature(Feature.Watch, true);
        var now = DateTime.UtcNow;
        shell.UpdateIdleWatch(away: true, now);
        Assert.False(shell.IsWatching); // 既定は切
        shell.WatchWhenIdle = true;
        shell.UpdateIdleWatch(away: false, now);
        Assert.False(shell.IsWatching);
        shell.UpdateIdleWatch(away: true, now);
        await shell.IdleWatching;
        Assert.Equal(1, _library.CountWatched().Checked);

        Write("あとから.txt", "中身です");
        shell.UpdateIdleWatch(away: false, now.AddHours(1));
        shell.UpdateIdleWatch(away: true, now.AddHours(2));
        await shell.IdleWatching;
        Assert.Equal(1, _library.CountWatched().Checked);
        Assert.True(SpinWait.SpinUntil(() => !shell.Jobs.HasWork, TimeSpan.FromSeconds(10))); // 列の表示は少し遅れて片付く
        shell.UpdateIdleWatch(away: true, now.AddHours(25));
        await shell.IdleWatching;
        Assert.Equal(2, _library.CountWatched().Checked);
    }

    private sealed class Relay(Action<WatchProgress> report) : IProgress<WatchProgress>
    {
        public void Report(WatchProgress value) => report(value);
    }

    private sealed class Dialogs : IDialogService
    {
        public bool Answer { get; set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => Answer;
    }
}
