using System.IO;
using MediaShelf.Core.Jobs;

namespace MediaShelf.Tests;

/// <summary>裏の作業の列（docs/design/features/background-jobs.md）。</summary>
public sealed class JobQueueTests
{
    private static readonly JobResource DiskD = JobResource.Disk(1, false, "ディスク D:");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private sealed class MemoryStore : IJobStore
    {
        private readonly Dictionary<string, JobRecord> _rows = [];
        public IReadOnlyList<JobRecord> Load() { lock (_rows) return [.. _rows.Values]; }
        public void Save(JobRecord job) { lock (_rows) _rows[job.Id] = job; }
        public void Delete(string id) { lock (_rows) _rows.Remove(id); }
    }

    /// <summary>書いた順を覚える置き場所。Before は、書く直前に割り込む（別のスレッドの動きを、いちばん悪いところに合わせる）。</summary>
    private sealed class OrderedStore : IJobStore
    {
        private readonly List<JobRecord> _written = [];
        public Action<JobRecord>? Before { get; set; }
        public JobRecord[] Written { get { lock (_written) return [.. _written]; } }
        public IReadOnlyList<JobRecord> Load() => [];
        public void Save(JobRecord job)
        {
            Before?.Invoke(job);
            lock (_written)
                _written.Add(job);
        }

        public void Delete(string id) { }

        /// <summary>この状態が書かれるまで待つ（来なければ、少しであきらめる）。</summary>
        public void WaitFor(JobState state) => SpinWait.SpinUntil(() => Written.Any(r => r.State == state), 500);
    }

    [Fact]
    public async Task AnotherJobEndsWhileOneIsAdded_TheFinishedOneIsNotLeftAsWaiting()
    {
        // 足した記録を書く前に、別の作業の終わりが列を並べ直すと、その場で始まって先に終わることがある
        var store = new OrderedStore();
        await using var queue = new JobQueue(store);
        store.Before = record =>
        {
            if (record.State != JobState.Waiting)
                return;
            _ = Task.Run(queue.Refresh);
            store.WaitFor(JobState.Done);
        };

        var job = queue.AddOnce("短い作業", JobPriority.Started, _ => Task.CompletedTask, "tags", "印");
        await job.Completion.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(JobState.Done, store.Written[^1].State); // 「待っている」が最後に残ると、次に開いたときにもう一度始まる
    }

    [Fact]
    public async Task StoppedWhileKeepingItsPlace_StaysStopped()
    {
        var store = new OrderedStore();
        await using var queue = new JobQueue(store);
        BackgroundJob? job = null;
        store.Before = record =>
        {
            if (record.Mark != "2")
                return;
            _ = Task.Run(() => queue.Stop(job!));
            store.WaitFor(JobState.Stopped);
        };
        var added = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        job = queue.AddOnce("長い作業", JobPriority.Started, async turns =>
        {
            await added.Task;
            turns.Keep("2");
            await Task.Delay(Timeout.Infinite, turns.Cancel); // 止められるまで終わらない
        }, "tags", "1");
        added.SetResult();
        await job.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        SpinWait.SpinUntil(() => store.Written.Any(r => r.State == JobState.Stopped), 5000);

        Assert.Equal(JobState.Stopped, store.Written[^1].State); // 止めた作業が、次に開いたときに動き出さない
    }

    /// <summary>1 つずつ手で進める作業。Entered は読み始めた数、Release で 1 つ読み終える。</summary>
    private sealed class Steps(int count, params JobResource[] resources)
    {
        private readonly SemaphoreSlim _release = new(0);
        private int _entered;
        public int Entered => Volatile.Read(ref _entered);
        public void Release(int n = 1) => _release.Release(n);

        public async Task Run(JobTurns turns)
        {
            for (var i = turns.Mark is { } mark ? int.Parse(mark) : 0; i < count; i++)
            {
                await turns.RunAsync(resources, async cancel =>
                {
                    Interlocked.Increment(ref _entered);
                    await _release.WaitAsync(cancel);
                });
                turns.Keep($"{i + 1}");
            }
        }
    }

    private static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow + Limit;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "待っても変わらなかった");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task SameDisk_RunsOneAtATime_InOrder()
    {
        await using var queue = new JobQueue();
        Steps a = new(2, DiskD), b = new(1, JobResource.Disk(1, false, "ディスク E:")); // 文字が違っても同じディスク
        queue.Register("a", a.Run);
        queue.Register("b", b.Run);
        var first = queue.Add("a", "先", JobPriority.New);
        await Until(() => a.Entered == 1);
        var second = queue.Add("b", "後", JobPriority.New);
        await Until(() => second.State == JobState.Waiting);
        a.Release();
        await Until(() => a.Entered == 2); // 1 つ読み終えても、先の作業が続く
        Assert.Equal(0, b.Entered);
        a.Release();
        await Until(() => b.Entered == 1);
        Assert.Equal(JobState.Done, first.State);
        b.Release();
        await Until(() => second.State == JobState.Done);
    }

    /// <summary>動画を見ている間・休ませたときは、持ち主が始めた作業も、読んでいるファイルの途中で止まってディスクを空ける。</summary>
    [Fact]
    public async Task Resting_StopsInTheMiddleOfAFile_AndGivesTheDiskBack()
    {
        await using var queue = new JobQueue();
        var reads = 0;
        var done = false;
        queue.Register("big", turns =>
        {
            turns.Run([DiskD], () =>
            {
                while (!Volatile.Read(ref done))
                {
                    JobPause.Checkpoint();
                    Interlocked.Increment(ref reads);
                    Thread.Sleep(1);
                }
            });
            return Task.CompletedTask;
        });
        var big = queue.Add("big", "大きなファイル", JobPriority.Started);
        await Until(() => Volatile.Read(ref reads) > 3);

        async Task AssertStopped()
        {
            await Until(() => big.State == JobState.Resting);
            var at = Volatile.Read(ref reads);
            await Task.Delay(100);
            Assert.Equal(at, Volatile.Read(ref reads));
        }
        async Task AssertGoesOn()
        {
            var at = Volatile.Read(ref reads);
            await Until(() => big.State == JobState.Running && Volatile.Read(ref reads) > at);
        }

        queue.SetConditions(new() { Playing = true });
        await AssertStopped();
        Assert.Equal("動画を見ているので休んでいます。止めると、自動で続けます", big.Reason);
        queue.SetConditions(new() { Viewing = true }); // 一時停止: 持ち主が始めた作業は続ける
        await AssertGoesOn();

        queue.Rest(big);
        await AssertStopped();
        var other = new Steps(1, DiskD);
        queue.Register("b", other.Run);
        queue.Add("b", "同じディスク", JobPriority.New);
        queue.SetConditions(new());
        await Until(() => other.Entered == 1); // 休んでいる間、ほかの作業が使える
        queue.Resume(big);
        other.Release();
        await AssertGoesOn();

        queue.Rest(big);
        await AssertStopped();
        queue.Stop(big); // 休んでいる途中でも止められる
        await big.Completion.WaitAsync(Limit);
        Volatile.Write(ref done, true);
    }

    /// <summary>作業が動かしている道具（ffmpeg など）も途中で止まり、続けると最後まで動く。</summary>
    [Fact]
    public async Task Resting_HoldsTheToolItRuns()
    {
        await using var queue = new JobQueue();
        var lines = 0;
        var code = -1;
        queue.Register("tool", turns =>
        {
            turns.Run([JobResource.Gpu], () => code = App.Services.ToolProcess.Run(Environment.GetEnvironmentVariable("ComSpec")!,
                ["/d", "/c", "for /L %i in (1,1,60000) do @echo x 1>&2"], null, _ => Interlocked.Increment(ref lines), turns.Cancel).Code);
            return Task.CompletedTask;
        });
        var job = queue.Add("tool", "変換", JobPriority.Started);
        await Until(() => Volatile.Read(ref lines) > 10);

        queue.SetConditions(new() { Playing = true });
        await Until(() => job.State == JobState.Resting);
        await Task.Delay(200); // 書き出し済みの行を読み終える
        var at = Volatile.Read(ref lines);
        await Task.Delay(300);
        Assert.Equal(at, Volatile.Read(ref lines));
        Assert.True(at < 60000);

        queue.SetConditions(new());
        await job.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal((JobState.Done, 0, 60000), (job.State, code, lines));
    }

    /// <summary>待たずに書けない処理（重複を探すなど）も、1 ファイルごとに同じ順番を待つ。</summary>
    [Fact]
    public async Task PlainCode_WaitsForItsTurn_AndStopsWhileWaiting()
    {
        await using var queue = new JobQueue();
        var first = new Steps(1, DiskD);
        queue.Register("a", first.Run);
        queue.Add("a", "先", JobPriority.Started);
        await Until(() => first.Entered == 1);
        var read = 0;
        Task Read(JobTurns turns)
        {
            turns.Run([DiskD], () => read++);
            return Task.CompletedTask;
        }
        var second = queue.AddOnce("後", JobPriority.Started, Read);
        var third = queue.AddOnce("止める", JobPriority.Started, Read);
        await Until(() => second.State == JobState.Waiting && third.State == JobState.Waiting);
        queue.Stop(third);
        await third.Completion.WaitAsync(Limit);
        Assert.Equal((JobState.Stopped, 0), (third.State, read));
        first.Release();
        await second.Completion.WaitAsync(Limit);
        Assert.Equal((JobState.Done, 1), (second.State, read));
    }

    /// <summary>列の外の走査は待たずに使い、列の作業は今のファイルのあとで待つ。すべて休んでいる間も借りられる。</summary>
    [Fact]
    public async Task Borrowed_MakesJobsWait_AfterTheCurrentFile()
    {
        await using var queue = new JobQueue();
        Steps same = new(2, DiskD), other = new(1, JobResource.Disk(2, false, "ディスク E:"));
        queue.Register("same", same.Run);
        queue.Register("other", other.Run);
        var job = queue.Add("same", "同じディスク", JobPriority.Started);
        await Until(() => same.Entered == 1);
        using (queue.Borrow([DiskD]))
        using (queue.Borrow([DiskD])) // 2 つ重なっても、両方返すまで待つ
        {
            same.Release();
            await Until(() => job.State == JobState.Waiting);
            queue.Add("other", "別のディスク", JobPriority.New);
            await Until(() => other.Entered == 1);
            Assert.Equal(1, same.Entered);
        }
        await Until(() => same.Entered == 2);
        same.Release();
        other.Release();
        await Until(() => job.State == JobState.Done);
    }

    /// <summary>手で進める時計。待つ（Delay）と、長さを覚えてすぐ終わる。</summary>
    private sealed class HandClock : TimeProvider
    {
        private long _now;
        public List<TimeSpan> Waits { get; } = [];
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _now);
        public void Pass(double milliseconds) => Interlocked.Add(ref _now, TimeSpan.FromMilliseconds(milliseconds).Ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (Waits)
                Waits.Add(dueTime);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>使っている間は半分の速さ。小さいファイルの分は、まとめて間を空ける。長くても 2 秒。</summary>
    [Fact]
    public async Task HalfSpeed_AddsUpSmallFiles()
    {
        var clock = new HandClock();
        await using var queue = new JobQueue(time: clock);
        queue.SetConditions(new() { Viewing = true });
        var job = queue.AddOnce("押した", JobPriority.Started, turns =>
        {
            foreach (var took in new[] { 20, 20, 20, 10, 5000 })
                turns.Run([DiskD], () => clock.Pass(took));
            return Task.CompletedTask;
        });
        await job.Completion.WaitAsync(Limit);
        Assert.Equal([TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(2)], clock.Waits);
    }

    [Fact]
    public async Task OwnersJob_GoesFirst_AfterTheCurrentFile()
    {
        await using var queue = new JobQueue();
        Steps back = new(2, DiskD), owner = new(1, DiskD);
        queue.Register("back", back.Run);
        queue.Register("owner", owner.Run);
        queue.Add("back", "見張り", JobPriority.Scheduled);
        await Until(() => back.Entered == 1);
        queue.Add("owner", "押した", JobPriority.Started);
        await Task.Delay(50);
        Assert.Equal(0, owner.Entered); // 今のファイルは最後まで読む
        back.Release();
        await Until(() => owner.Entered == 1);
        Assert.Equal(1, back.Entered);
        owner.Release();
        await Until(() => back.Entered == 2);
        back.Release();
    }

    [Fact]
    public async Task Viewing_RestsBackgroundJobs_AndContinuesAfterwards()
    {
        await using var queue = new JobQueue();
        Steps back = new(3, DiskD), owner = new(1, JobResource.Gpu);
        queue.Register("back", back.Run);
        queue.Register("owner", owner.Run);
        var job = queue.Add("back", "新しい作品", JobPriority.New);
        await Until(() => back.Entered == 1);
        queue.SetConditions(new() { Viewing = true });
        back.Release();
        await Until(() => job.State == JobState.Resting);
        Assert.Contains("ビューア", job.Reason);
        queue.Add("owner", "押した", JobPriority.Started);
        await Until(() => owner.Entered == 1); // 押して始めたものは続ける
        Assert.Equal(1, back.Entered);
        queue.SetConditions(new());
        await Until(() => back.Entered == 2);
        back.Release(2);
        owner.Release();
        await Until(() => job.State == JobState.Done);
    }

    /// <summary>列に乗せる前の下調べも、作業と同じときに休む。</summary>
    [Fact]
    public async Task RestTime_IsTheSameAsForJobs()
    {
        await using var queue = new JobQueue();
        Assert.False(queue.IsRestTime(JobPriority.Scheduled));
        queue.SetConditions(new() { Viewing = true });
        Assert.True(queue.IsRestTime(JobPriority.Scheduled));
        Assert.False(queue.IsRestTime(JobPriority.Started));
        queue.SetConditions(new() { Playing = true });
        Assert.True(queue.IsRestTime(JobPriority.Started));
        queue.SetConditions(new());
        queue.RestAll(TimeSpan.MaxValue);
        Assert.True(queue.IsRestTime(JobPriority.Started));
        queue.ResumeAll();
        Assert.False(queue.IsRestTime(JobPriority.Scheduled));
    }

    [Fact]
    public async Task AwayOnly_WaitsForTenMinutesWithoutInput()
    {
        await using var queue = new JobQueue();
        var steps = new Steps(1, DiskD);
        queue.Register("watch", steps.Run);
        var job = queue.Add("watch", "見張り", JobPriority.Scheduled, onlyWhenAway: true);
        queue.SetConditions(new() { Idle = TimeSpan.FromMinutes(9) });
        Assert.Equal(JobState.Resting, job.State);
        queue.SetConditions(new() { Idle = TimeSpan.FromMinutes(10) });
        await Until(() => steps.Entered == 1);
        steps.Release();
    }

    [Fact]
    public async Task Closing_KeepsTheMark_AndTheNextStartContinues()
    {
        var store = new MemoryStore();
        var before = new Steps(3, DiskD);
        var queue = new JobQueue(store);
        queue.Register("k", before.Run);
        queue.Add("k", "続き", JobPriority.New);
        await Until(() => before.Entered == 1);
        before.Release();
        await Until(() => before.Entered == 2);
        await queue.DisposeAsync();
        Assert.Equal("1", Assert.Single(store.Load()).Mark);

        await using var next = new JobQueue(store);
        var after = new Steps(3, DiskD);
        next.Restore();
        next.Register("k", after.Run);
        after.Release(2);
        await Until(() => next.Jobs[0].State == JobState.Done);
        Assert.Equal(2, after.Entered); // 済んだ 1 つ目はやり直さない
    }

    [Fact]
    public async Task ThreeFailuresInARow_Stop_WithTheReason()
    {
        await using var queue = new JobQueue();
        var tries = 0;
        queue.Register("bad", _ => { tries++; throw new IOException("読めません"); });
        var job = queue.Add("bad", "失敗", JobPriority.New);
        await Until(() => job.State == JobState.Failed);
        Assert.Equal((3, "読めません"), (tries, job.Reason));
    }

    [Fact]
    public async Task StopRestAndMoveFirst()
    {
        await using var queue = new JobQueue();
        Steps a = new(1, DiskD), b = new(1, DiskD), c = new(1, DiskD);
        queue.Register("a", a.Run);
        queue.Register("b", b.Run);
        queue.Register("c", c.Run);
        queue.RestAll(TimeSpan.MaxValue);
        var ja = queue.Add("a", "a", JobPriority.Started);
        var jb = queue.Add("b", "b", JobPriority.New);
        var jc = queue.Add("c", "c", JobPriority.Scheduled);
        Assert.All(queue.Jobs, j => Assert.Equal(JobState.Resting, j.State));
        queue.MoveFirst(jc);
        queue.Rest(ja);
        // 始まった順に左右されないように、2 つとも同じディスクを待ってから空ける
        using (queue.Borrow([DiskD]))
        {
            queue.ResumeAll();
            await Until(() => jb.State == JobState.Waiting && jc.State == JobState.Waiting);
        }
        await Until(() => c.Entered == 1);
        Assert.Equal((0, 0), (a.Entered, b.Entered));
        queue.Stop(jc); // 読んでいる途中でも止まり、札を返す
        await Until(() => b.Entered == 1);
        Assert.Equal(JobState.Stopped, jc.State);
        b.Release();
        await Until(() => jb.State == JobState.Done);
        Assert.Equal(JobState.Resting, ja.State);
        queue.Resume(ja);
        await Until(() => a.Entered == 1);
        a.Release();
    }

    [Fact]
    public async Task EndedJobs_AreForgottenAfterADay()
    {
        var store = new MemoryStore();
        var old = DateTime.UtcNow - TimeSpan.FromHours(25);
        store.Save(new("1", "k", "古い", JobPriority.New, JobState.Done, null, null, old, old));
        store.Save(new("2", "k", "今日", JobPriority.New, JobState.Done, null, null, old, DateTime.UtcNow));
        await using var queue = new JobQueue(store);
        queue.Restore();
        Assert.Equal("2", Assert.Single(queue.Jobs).Id);
        Assert.Single(store.Load());
    }
}
