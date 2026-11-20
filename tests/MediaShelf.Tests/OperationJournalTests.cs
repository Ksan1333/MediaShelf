using System.IO;
using MediaShelf.Organizing;

namespace MediaShelf.Tests;

/// <summary>
/// ファイル操作の記録（operations.jsonl）の読み書き（2026-11-20: 記録を読んでいる間に始めた移動が
/// 「別のプロセスが使用中」で失敗し、移せなかった。crash.log の「画面の処理の例外」）。
/// </summary>
public sealed class OperationJournalTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static List<PlannedMove> Moves(int count) =>
        [.. Enumerable.Range(0, count).Select(i => new PlannedMove($@"C:\架空\元\架空の作品 {i}.mp4", $@"C:\架空\先\架空の作品 {i}.mp4"))];

    [Fact]
    public async Task ReadingTheJournal_DoesNotMakeAMoveFailToWrite()
    {
        // 移し終わるたびに「中断した操作」を探すために記録を全部読む。その間に次の移動が予定を書いても失敗しない
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        var moves = Moves(20);
        for (var i = 0; i < 3000; i++)
            journal.Append(new JournalEntry($"seed-{i}", DateTime.UtcNow, "move", "done", moves));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        var reads = 0;
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                journal.ReadAll();
                reads++;
            }
        });
        var appended = 0;
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                journal.Append(new JournalEntry($"new-{appended}", DateTime.UtcNow, "move", "planned", moves));
                appended++;
            }
        });

        await Task.WhenAll(reader, writer); // 前は書く側が IOException（別のプロセスが使用中）で終わった

        Assert.True(reads > 0, "読んだ回数");
        Assert.True(appended > 0, "書いた回数");
        Assert.Equal(3000 + appended, journal.ReadAll().Count); // 書いた行はすべて読める（書きかけの行を読まない）
    }

    [Fact]
    public async Task AnotherProgramOpeningTheJournalBriefly_TheMoveWaitsAndWrites()
    {
        // ウイルス対策・バックアップのコピーなど、ほかのプログラムが一瞬だけ開いていることがある。少し待って書く
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        journal.Append(new JournalEntry("first", DateTime.UtcNow, "move", "done", Moves(1)));
        var held = new FileStream(journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(150);
            held.Dispose();
        });

        journal.Append(new JournalEntry("second", DateTime.UtcNow, "move", "planned", Moves(1))); // 前はすぐ IOException

        await release;
        Assert.Equal(["first", "second"], journal.ReadAll().Select(e => e.Id));
    }

    [Fact]
    public void AProgramKeepingTheJournalOpen_StillFailsAfterWaiting()
    {
        // ずっと開かれたままなら、待ち続けずに失敗を返す（移動の側は「移せませんでした」にする）
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        journal.Append(new JournalEntry("first", DateTime.UtcNow, "move", "done", Moves(1)));
        using (new FileStream(journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.ThrowsAny<IOException>(() => journal.Append(new JournalEntry("second", DateTime.UtcNow, "move", "planned", Moves(1))));
            Assert.InRange(watch.ElapsedMilliseconds, 0, 5_000);
        }
        Assert.Equal(["first"], journal.ReadAll().Select(e => e.Id));
    }
}
