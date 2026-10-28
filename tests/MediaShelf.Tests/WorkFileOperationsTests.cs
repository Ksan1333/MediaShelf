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
}

/// <summary>ごみ箱の代わりに、渡されたファイルを記録して消す（テスト専用の一時フォルダーでだけ使う）。</summary>
internal sealed class FakeRecycleBin : IRecycleBin
{
    public string? Unavailable { get; init; }

    public List<string> Recycled { get; } = [];

    public string? CheckAvailable(string fullPath) => Unavailable;

    public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
    {
        foreach (var path in fullPaths)
        {
            Recycled.Add(path);
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
        }
        return null;
    }
}
