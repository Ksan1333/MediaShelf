using System.IO;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;
using MediaShelf.Platform;

namespace MediaShelf.Tests;

/// <summary>名前の変更・ごみ箱への移動（§5.11 / §5.13）。実ファイルはテスト専用の一時フォルダーだけで扱う。</summary>
public sealed class WorkFileOperationsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly OperationJournal _journal;
    private readonly string _root;

    public WorkFileOperationsTests()
    {
        _root = _temp.Combine("root");
        Directory.CreateDirectory(_root);
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
    }

    public void Dispose() => _temp.Dispose();

    private string Write(string relative, string content = "x") => _temp.WriteFile(Path.Combine("root", relative), content);

    [Fact]
    public void RenameFile_MovesSidecars_KeepsExtension_AndJournals()
    {
        Write(@"v\movie.mp4");
        Write(@"v\movie.ja.srt");
        Write(@"v\movie.jpg");
        Write(@"v\other.srt");

        var plan = WorkFileOperations.PlanRename(_root, @"v\movie.mp4", WorkUnit.File,
            [@"v\movie.mp4", @"v\movie.ja.srt", @"v\movie.jpg"], " 新しい題 ");

        Assert.True(plan.IsValid, plan.Error);
        Assert.Equal(@"v\新しい題.mp4", plan.ToSourcePath);
        Assert.Null(WorkFileOperations.ExecuteRename(plan, _journal));
        Assert.Equal(["other.srt", "新しい題.ja.srt", "新しい題.jpg", "新しい題.mp4"],
            Directory.GetFiles(Path.Combine(_root, "v")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["planned", "done"], _journal.ReadAll().Select(e => e.State));
        Assert.Equal(3, _journal.ReadAll()[0].Moves.Count);
    }

    [Fact]
    public void RenameFolder_MovesWholeFolder()
    {
        Write(@"40_voice\[RJ01234567] 作品\01.mp3");

        var plan = WorkFileOperations.PlanRename(_root, @"40_voice\[RJ01234567] 作品", WorkUnit.Folder, [], "作品 改");

        Assert.Null(WorkFileOperations.ExecuteRename(plan, _journal));
        Assert.True(File.Exists(Path.Combine(_root, @"40_voice\作品 改\01.mp3")));
    }

    [Fact]
    public void ExistingTarget_IsNeverOverwritten()
    {
        Write(@"v\a.mp4", "A");
        Write(@"v\b.mp4", "B");

        var plan = WorkFileOperations.PlanRename(_root, @"v\a.mp4", WorkUnit.File, [@"v\a.mp4"], "b");

        Assert.False(plan.IsValid);
        Assert.Contains("上書きしません", plan.Error);
        Assert.Equal("B", File.ReadAllText(Path.Combine(_root, @"v\b.mp4")));
        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public void TargetCreatedAfterPlanning_StopsBeforeMoving()
    {
        Write(@"v\a.mp4", "A");
        var plan = WorkFileOperations.PlanRename(_root, @"v\a.mp4", WorkUnit.File, [@"v\a.mp4"], "b");
        Write(@"v\b.mp4", "B");

        Assert.Contains("上書きしません", WorkFileOperations.ExecuteRename(plan, _journal));
        Assert.Equal(("A", "B"), (File.ReadAllText(Path.Combine(_root, @"v\a.mp4")), File.ReadAllText(Path.Combine(_root, @"v\b.mp4"))));
    }

    [Fact]
    public void SourceChangedAfterPlanning_IsRejected()
    {
        var path = Write(@"v\a.mp4", "A");
        var plan = WorkFileOperations.PlanRename(_root, @"v\a.mp4", WorkUnit.File, [@"v\a.mp4"], "c");
        File.WriteAllText(path, "changed content");

        Assert.Contains("変更されました", WorkFileOperations.ExecuteRename(plan, _journal));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void CaseOnlyRename_Works()
    {
        Write(@"v\abc.mp4");
        var plan = WorkFileOperations.PlanRename(_root, @"v\abc.mp4", WorkUnit.File, [@"v\abc.mp4"], "ABC");

        Assert.Null(WorkFileOperations.ExecuteRename(plan, _journal));
        Assert.Equal(["ABC.mp4"], Directory.GetFiles(Path.Combine(_root, "v")).Select(Path.GetFileName));
    }

    [Fact]
    public void FailureMidway_RollsBackDoneMoves()
    {
        Write(@"v\movie.mp4");
        var sidecar = Write(@"v\movie.srt");
        var plan = WorkFileOperations.PlanRename(_root, @"v\movie.mp4", WorkUnit.File, [@"v\movie.mp4", @"v\movie.srt"], "new");

        string? error;
        using (new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read)) // 使用中で移動できない
            error = WorkFileOperations.ExecuteRename(plan, _journal);

        Assert.Contains("元に戻しました", error);
        Assert.Equal(["movie.mp4", "movie.srt"], Directory.GetFiles(Path.Combine(_root, "v")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["planned", "failed"], _journal.ReadAll().Select(e => e.State));
    }

    [Theory]
    [InlineData("", "入力")]
    [InlineData("a:b", "使えません")]
    [InlineData("a?", "使えません")]
    [InlineData("末尾.", "最後")]
    [InlineData("CON", "予約名")]
    [InlineData("nul.txt", "予約名")]
    public void InvalidNames_AreRejected(string name, string reason) =>
        Assert.Contains(reason, WorkFileOperations.ValidateName(name));

    [Fact]
    public void UnchangedName_IsNotAPlan()
    {
        Write(@"v\a.mp4");
        Assert.False(WorkFileOperations.PlanRename(_root, @"v\a.mp4", WorkUnit.File, [], "a").IsValid);
    }

    [Fact]
    public void Delete_SendsWorkAndSidecarsToRecycleBin_AndJournals()
    {
        Write(@"v\movie.mp4", "12345");
        Write(@"v\movie.srt", "12");
        var bin = new FakeRecycleBin();

        var plan = WorkFileOperations.PlanDelete(_root, @"v\movie.mp4", WorkUnit.File, [@"v\movie.mp4", @"v\movie.srt"], bin);

        Assert.Equal([@"v\movie.mp4", @"v\movie.srt"], plan.Paths);
        Assert.Equal(7L, plan.TotalBytes);
        Assert.Null(WorkFileOperations.ExecuteDelete(plan, bin, _journal));
        Assert.Equal([Path.Combine(_root, @"v\movie.mp4"), Path.Combine(_root, @"v\movie.srt")], bin.Recycled);
        Assert.Equal(["planned", "done"], _journal.ReadAll().Select(e => e.State));
    }

    /// <summary>読み取り専用のファイルも、完全に消せる。</summary>
    [Fact]
    public void PermanentDelete_RemovesReadOnlyFiles()
    {
        Write(@"v\movie.mp4");
        Write(@"game\data\a.bin");
        File.SetAttributes(Path.Combine(_root, @"v\movie.mp4"), FileAttributes.ReadOnly);
        File.SetAttributes(Path.Combine(_root, @"game\data\a.bin"), FileAttributes.ReadOnly);
        foreach (var (path, unit) in new[] { (@"v\movie.mp4", WorkUnit.File), ("game", WorkUnit.Folder) })
            Assert.Null(WorkFileOperations.ExecutePermanentDelete(WorkFileOperations.PlanDelete(_root, path, unit, [], new FakeRecycleBin()), _journal));
        Assert.False(File.Exists(Path.Combine(_root, @"v\movie.mp4")));
        Assert.False(Directory.Exists(Path.Combine(_root, "game")));
    }

    [Fact]
    public void Delete_IsRefused_WhereThereIsNoRecycleBin()
    {
        Write(@"v\movie.mp4");
        var bin = new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がないため、削除しません" };

        var plan = WorkFileOperations.PlanDelete(_root, @"v\movie.mp4", WorkUnit.File, [], bin);

        Assert.Equal("このドライブにはごみ箱がないため、削除しません", plan.Error);
        Assert.Contains("ごみ箱", WorkFileOperations.ExecuteDelete(plan, bin, _journal));
        Assert.Empty(bin.Recycled);
        Assert.True(File.Exists(Path.Combine(_root, @"v\movie.mp4")));
    }

    [Fact]
    public void WindowsRecycleBin_RefusesNetworkPaths_AndAcceptsLocalTemp()
    {
        var bin = new WindowsRecycleBin();
        Assert.NotNull(bin.CheckAvailable(@"\\server\share\a.mp4"));
        Assert.Null(bin.CheckAvailable(_root)); // テストの一時フォルダーは固定ドライブ（実際には移動しない）
    }

    /// <summary>2026-11-20「削除の取り消し」: ごみ箱の情報（$I）の 2 つの形式を読む。中身（$R）や形式の違うものは読まない。</summary>
    [Fact]
    public void RecycleBinFolder_ReadsBothInfoFormats()
    {
        var bin = _temp.Combine("bin");
        Directory.CreateDirectory(bin);
        var when = new DateTime(2026, 11, 20, 1, 2, 3, DateTimeKind.Utc);

        var v2 = Path.Combine(bin, "$IABC123.mp4");
        RecycleBinFolder.WriteInfo(v2, @"E:\架空\動画.mp4", when, 1234);
        var item = RecycleBinFolder.Read(v2)!;
        Assert.Equal(@"E:\架空\動画.mp4", item.OriginalPath);
        Assert.Equal(when, item.DeletedUtc);
        Assert.Equal(1234, item.Size);
        Assert.Equal(Path.Combine(bin, "$RABC123.mp4"), item.DataPath);

        // Vista・7 の形式（260 文字ぶんの場所に NUL で終わるパス）
        var v1 = Path.Combine(bin, "$IDEF456.txt");
        using (var writer = new BinaryWriter(File.Create(v1)))
        {
            writer.Write(1L);
            writer.Write(5L);
            writer.Write(when.ToFileTimeUtc());
            var path = new byte[520];
            System.Text.Encoding.Unicode.GetBytes(@"C:\架空\メモ.txt").CopyTo(path, 0);
            writer.Write(path);
        }
        Assert.Equal(@"C:\架空\メモ.txt", RecycleBinFolder.Read(v1)!.OriginalPath);

        File.WriteAllBytes(Path.Combine(bin, "$IBAD.bin"), [1, 2, 3]);
        Assert.Null(RecycleBinFolder.Read(Path.Combine(bin, "$IBAD.bin")));
        Assert.Null(RecycleBinFolder.Read(Path.Combine(bin, "$RABC123.mp4")));
    }

    /// <summary>2026-12-17 アプリの中のごみ箱: 一覧・選んで戻す・完全に消す。中身のない情報は出さず、上書きせず、ごみ箱の名前でないものは消さない。</summary>
    [Fact]
    public void RecycleBinFolder_ListsRestoresAndPurges()
    {
        var bin = _temp.Combine("bin");
        Directory.CreateDirectory(bin);
        void Put(string id, string ext, string original, bool folder = false)
        {
            RecycleBinFolder.WriteInfo(Path.Combine(bin, $"$I{id}{ext}"), original, DateTime.UtcNow, 3);
            if (folder)
            {
                Directory.CreateDirectory(Path.Combine(bin, $"$R{id}", "奥"));
                File.WriteAllText(Path.Combine(bin, $"$R{id}", "奥", "a.txt"), "abc");
                File.SetAttributes(Path.Combine(bin, $"$R{id}", "奥", "a.txt"), FileAttributes.ReadOnly);
                File.SetAttributes(Path.Combine(bin, $"$R{id}", "奥"), FileAttributes.ReadOnly | FileAttributes.Directory);
            }
            else
                File.WriteAllText(Path.Combine(bin, $"$R{id}{ext}"), "abc");
        }
        var (movie, taken, album) = (Path.Combine(_root, "なくなったフォルダー", "動画.mp4"), Path.Combine(_root, "ある.txt"), Path.Combine(_root, "アルバム"));
        File.WriteAllText(taken, "今あるもの");
        Put("AAAAAA", ".mp4", movie);
        Put("BBBBBB", ".txt", taken);
        Put("CCCCCC", "", album, folder: true);
        RecycleBinFolder.WriteInfo(Path.Combine(bin, "$IDDDDDD.txt"), Path.Combine(_root, "中身なし.txt"), DateTime.UtcNow, 1);

        var items = RecycleBinFolder.List(bin);
        Assert.Equal(new[] { movie, taken, album }.Order(StringComparer.Ordinal), items.Select(i => i.OriginalPath).Order(StringComparer.Ordinal));

        var (restored, error) = RecycleBinFolder.Restore([.. items.Where(i => i.OriginalPath != album)]);
        Assert.Equal([movie], restored.Select(i => i.OriginalPath));
        Assert.Contains("上書きしません", error);
        Assert.Equal(("abc", "今あるもの"), (File.ReadAllText(movie), File.ReadAllText(taken)));

        var (_, refused) = RecycleBinFolder.Purge([new RecycledItem(Path.Combine(bin, "$IX.txt"), taken, taken, DateTime.UtcNow, 1)]);
        Assert.Contains("消しません", refused);
        Assert.True(File.Exists(taken));

        var (purged, none) = RecycleBinFolder.Purge(RecycleBinFolder.List(bin)); // 読み取り専用のファイルの入ったフォルダーも
        Assert.Equal((2, (string?)null), (purged.Count, none));
        Assert.Empty(RecycleBinFolder.List(bin));
        Assert.Empty(Directory.EnumerateFileSystemEntries(bin, "$R*"));
    }

    /// <summary>exFAT・FAT32 のごみ箱は、SID のフォルダーがなく直下に並ぶ（2027-01-02 ユーザー指摘「ちゃんと削除出来てるか分からない」）。NTFS の形と同じに、一覧に出して戻す。</summary>
    [Theory]
    [InlineData(@"$Recycle.Bin")]
    [InlineData(@"$Recycle.Bin\S-1-5-21-1-2-3-1001")]
    public void RecycleBinFolder_ReadsBothPlacesOnADrive(string place)
    {
        var drive = _temp.Combine("drive");
        var bin = Path.Combine(drive, place);
        Directory.CreateDirectory(Path.Combine(drive, @"$Recycle.Bin\S-1-5-21-9-9-9-1001")); // ほかの人の分
        Directory.CreateDirectory(Path.Combine(bin, "$RABC123"));
        File.WriteAllText(Path.Combine(bin, "desktop.ini"), "");
        File.WriteAllText(Path.Combine(bin, "$RABC123", "01.wav"), "abc");
        var original = Path.Combine(_root, "架空の音声", "wav_SE無し");
        RecycleBinFolder.WriteInfo(Path.Combine(bin, "$IABC123"), original, DateTime.UtcNow, 3);

        var bins = RecycleBinFolder.On(drive, "S-1-5-21-1-2-3-1001");
        Assert.Equal(original, Assert.Single(bins.SelectMany(RecycleBinFolder.List)).OriginalPath);
        var (restored, error) = RecycleBinFolder.Restore(bins, [original], DateTime.UtcNow.AddMinutes(-1));
        Assert.Null(error);
        Assert.Equal([original], restored);
        Assert.Equal("abc", File.ReadAllText(Path.Combine(original, "01.wav")));
        Assert.Empty(bins.SelectMany(RecycleBinFolder.List));
    }

    /// <summary>最後の「.」より後ろに空白のある名前は、Windows がごみ箱の中の名前に拡張子を付けない（2026-12-24 実際のごみ箱で確かめた）。</summary>
    [Fact]
    public void RecycleBinFolder_Restore_FindsNamesWhoseExtensionHasASpace()
    {
        var bin = _temp.Combine("bin");
        Directory.CreateDirectory(Path.Combine(bin, "$RABC123"));
        var original = Path.Combine(_root, "架空の作品 v1.2 [DL版]");
        RecycleBinFolder.WriteInfo(Path.Combine(bin, "$IABC123"), original, DateTime.UtcNow, 0);
        var (restored, error) = RecycleBinFolder.Restore([bin], [original], DateTime.UtcNow.AddMinutes(-1));
        Assert.Null(error);
        Assert.Equal([original], restored);
        Assert.True(Directory.Exists(original));
    }

    /// <summary>2026-11-20「削除の取り消し」: ごみ箱のフォルダーから元の場所へ戻す（取り消す操作より後に入ったうちの新しいほう・上書きしない・フォルダーも戻す）。</summary>
    [Fact]
    public void RecycleBinFolder_Restore_PutsTheNewestBack_WithoutOverwriting()
    {
        var bin = _temp.Combine("bin");
        Directory.CreateDirectory(bin);
        var since = DateTime.UtcNow;
        void Recycled(string id, string original, DateTime at, string content, bool folder = false)
        {
            var ext = folder ? "" : Path.GetExtension(original);
            RecycleBinFolder.WriteInfo(Path.Combine(bin, $"$I{id}{ext}"), original, at, 1);
            var data = Path.Combine(bin, $"$R{id}{ext}");
            if (folder)
            {
                Directory.CreateDirectory(data);
                File.WriteAllText(Path.Combine(data, "中.txt"), content);
            }
            else
            {
                File.WriteAllText(data, content);
            }
        }
        var movie = Path.Combine(_root, @"v\movie.mp4");
        Recycled("OLD001", movie, since.AddMinutes(-10), "前に消したもの"); // 取り消す操作より前に入ったものは戻さない
        Recycled("NEW001", movie, since.AddSeconds(1), "古いほう");
        Recycled("NEW002", movie, since.AddSeconds(2), "新しいほう");
        var album = Path.Combine(_root, @"消えたフォルダー\アルバム");
        Recycled("DIR001", album, since.AddSeconds(1), "フォルダーの中", folder: true);
        var taken = Path.Combine(_root, "ある.txt");
        Recycled("TXT001", taken, since.AddSeconds(1), "ごみ箱の中");
        File.WriteAllText(taken, "あとから作った");

        var (restored, error) = RecycleBinFolder.Restore([bin], [movie, album, taken], since);

        Assert.Equal([movie, album], restored);
        Assert.Equal("新しいほう", File.ReadAllText(movie));
        Assert.Equal("フォルダーの中", File.ReadAllText(Path.Combine(album, "中.txt"))); // 入っていたフォルダーも作り直す
        Assert.Equal("あとから作った", File.ReadAllText(taken)); // 上書きしない
        Assert.Contains("同じ名前", error);
        Assert.True(File.Exists(Path.Combine(bin, "$RTXT001.txt")));
        Assert.False(File.Exists(Path.Combine(bin, "$INEW002.mp4"))); // 戻したものの情報は消す
        Assert.True(File.Exists(Path.Combine(bin, "$INEW001.mp4"))); // ほかはごみ箱に残す
        Assert.True(File.Exists(Path.Combine(bin, "$ROLD001.mp4")));

        var (none, missing) = RecycleBinFolder.Restore([bin], [Path.Combine(_root, "ない.txt")], since);
        Assert.Empty(none);
        Assert.Contains("見つかりません", missing);
    }
}

/// <summary>
/// ごみ箱の代わりに、渡されたファイルを記録して消す（テスト専用の一時フォルダーでだけ使う）。
/// Holding を渡すと、消さずにそのフォルダーへ預け、Restore で元の場所へ戻せる（2026-11-20「削除の取り消し」）。
/// </summary>
internal sealed class FakeRecycleBin : IRecycleBin
{
    private readonly List<(string Original, string Held, DateTime At)> _held = [];

    public string? Unavailable { get; init; }

    /// <summary>ごみ箱の代わりに預けるフォルダー（null なら消す。そのときは戻せない）。</summary>
    public string? Holding { get; init; }

    public List<string> Recycled { get; } = [];

    public List<string> Restored { get; } = [];

    /// <summary>1 件ずつ移す直前に呼ぶ（移している途中で「中止」を押すテスト。2026-11-20 重複画面の段階①）。</summary>
    public Action<string>? BeforeMove { get; set; }

    /// <summary>入るかを確かめるときに呼ぶ（まとめた zip を書き直し始める直前で止めるテスト）。</summary>
    public Action? BeforeCheck { get; set; }

    public string? CheckAvailable(string fullPath)
    {
        BeforeCheck?.Invoke();
        return Unavailable;
    }

    public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
    {
        foreach (var path in fullPaths)
        {
            BeforeMove?.Invoke(path);
            Recycled.Add(path);
            if (Holding is { } holding)
            {
                var held = Path.Combine(holding, _held.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), Path.GetFileName(path));
                Directory.CreateDirectory(Path.GetDirectoryName(held)!);
                if (Directory.Exists(path))
                    Directory.Move(path, held);
                else
                    File.Move(path, held);
                _held.Add((path, held, DateTime.UtcNow));
            }
            else if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
        }
        return null;
    }

    public IReadOnlyList<RecycledItem> List() => [.. _held.Select(h => new RecycledItem("", h.Held, h.Original, h.At, 1))];

    public (IReadOnlyList<RecycledItem> Done, string? Error) Restore(IReadOnlyList<RecycledItem> items) => (items, Restore([.. items.Select(i => i.OriginalPath)], DateTime.MinValue));

    public (IReadOnlyList<RecycledItem> Done, string? Error) Purge(IReadOnlyList<RecycledItem> items)
    {
        _held.RemoveAll(h => items.Any(i => i.DataPath == h.Held));
        return (items, null);
    }

    public string? Restore(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc)
    {
        if (Holding is null)
            return "ごみ箱から戻せません";
        string? error = null;
        foreach (var path in fullPaths)
        {
            var index = _held.FindLastIndex(h => string.Equals(h.Original, path, StringComparison.OrdinalIgnoreCase) && h.At >= deletedAfterUtc);
            if (index < 0)
            {
                error ??= $"「{Path.GetFileName(path)}」がごみ箱に見つかりません";
                continue;
            }
            if (File.Exists(path) || Directory.Exists(path))
            {
                error ??= $"「{Path.GetFileName(path)}」と同じ名前のものが元の場所にあるため、戻しません（上書きしません）";
                continue;
            }
            var held = _held[index].Held;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (Directory.Exists(held))
                Directory.Move(held, path);
            else
                File.Move(held, path);
            _held.RemoveAt(index);
            Restored.Add(path);
        }
        return error;
    }
}
