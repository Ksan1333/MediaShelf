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
        // 1 行だけ書いてもらい、残りはまとめて足す（1 行ごとにディスクへ書き切るのを 3,000 回待たない）
        journal.Append(new JournalEntry("seed-0", DateTime.UtcNow, "move", "done", moves));
        var seed = File.ReadAllText(journal.FilePath);
        File.AppendAllText(journal.FilePath, string.Concat(Enumerable.Range(1, 2999).Select(i => seed.Replace("seed-0", $"seed-{i}"))));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
        using var longest = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (reads, appended) = (0, 0);
        // ほかのテストが裏の処理を使い切っていても始まるように、専用のスレッドで動かす。どちらも、相手が 1 回は動くまで続ける（PC が混んでいると、片方が時間内に始まらないことがある。相手が失敗したら、30 秒でやめる）
        var reader = Task.Factory.StartNew(() =>
        {
            while (!stop.IsCancellationRequested || (Volatile.Read(ref appended) == 0 && !longest.IsCancellationRequested))
            {
                journal.ReadAll();
                reads++;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var writer = Task.Factory.StartNew(() =>
        {
            while (!stop.IsCancellationRequested || (Volatile.Read(ref reads) == 0 && !longest.IsCancellationRequested))
            {
                journal.Append(new JournalEntry($"new-{appended}", DateTime.UtcNow, "move", "planned", moves));
                appended++;
                Thread.Sleep(1); // アプリでは、次を書くまでにファイルの移動がはさまる（空けずに書き続けると、読む側に鍵が回らない）
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        await Task.WhenAll(reader, writer); // 前は書く側が IOException（別のプロセスが使用中）で終わった

        Assert.True(reads > 0, "読んだ回数");
        Assert.True(appended > 0, "書いた回数");
        Assert.Equal(3000 + appended, journal.ReadAll().Count); // 書いた行はすべて読める（書きかけの行を読まない）
    }

    [Fact]
    public void AnotherProgramOpeningTheJournalBriefly_TheMoveWaitsAndWrites()
    {
        // ウイルス対策・バックアップのコピーなど、ほかのプログラムが一瞬だけ開いていることがある。少し待って書く
        var journal = new OperationJournal(_temp.Combine("journal", "operations.jsonl"));
        journal.Append(new JournalEntry("first", DateTime.UtcNow, "move", "done", Moves(1)));
        var held = new FileStream(journal.FilePath, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = new Thread(() => // 専用のスレッド（混んでいると、スレッドプールでは始まるのが遅れる）
        {
            Thread.Sleep(150);
            held.Dispose();
        });
        release.Start();

        journal.Append(new JournalEntry("second", DateTime.UtcNow, "move", "planned", Moves(1))); // 前はすぐ IOException

        release.Join();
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
