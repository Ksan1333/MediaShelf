namespace MediaShelf.Core.Jobs;

/// <summary>列に入れる作業。1 つのファイルごとに <see cref="JobTurns.NextAsync"/> で順番をもらい、読み終えたら返す。</summary>
public sealed class BackgroundJob
{
    internal BackgroundJob(string id, string kind, string name, JobPriority priority, bool onlyWhenAway, long order, DateTime createdUtc)
    {
        (Id, Kind, Name, Priority, OnlyWhenAway, Order, CreatedUtc, UpdatedUtc) = (id, kind, name, priority, onlyWhenAway, order, createdUtc, createdUtc);
    }

    public string Id { get; }
    public string Kind { get; }
    public string Name { get; }
    public JobPriority Priority { get; }

    /// <summary>PC を使っていないとき（入力が 10 分ない）だけ動かす。</summary>
    public bool OnlyWhenAway { get; }

    public JobState State { get; internal set; }

    /// <summary>待っている・休んでいる・失敗した理由（なければ null）。</summary>
    public string? Reason { get; internal set; }

    public IReadOnlyList<JobResource> Resources { get; internal set; } = [];
    public double? Percent { get; internal set; }

    /// <summary>今のファイルの進み具合（0〜100。負の数は分からない。null は出さない）。</summary>
    public double? FilePercent { get; internal set; }

    /// <summary>いくつものファイルを扱う（<see cref="Percent"/> は、その全体の進み具合）。</summary>
    public bool IsMany { get; internal set; }

    public string Detail { get; internal set; } = "";

    /// <summary>続きの印（どこまでやったか。作業ごとの JSON）。</summary>
    public string? Mark { get; internal set; }

    /// <summary>飛ばしたファイルの数。</summary>
    public int Skipped { get; internal set; }

    public DateTime CreatedUtc { get; }
    public DateTime UpdatedUtc { get; internal set; }

    public bool IsEnded => State is JobState.Done or JobState.Failed or JobState.Stopped;

    public bool IsPausedByOwner => PausedByOwner;

    /// <summary>止めると言われた（止まる前に、終えた分を残す）。</summary>
    public CancellationToken Cancel => Stop.Token;

    /// <summary>終わった・止まったあとに終わる（失敗しても例外は出さない）。</summary>
    public Task Completion => Ended.Task;

    internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>この作業だけの動かし方（閉じると消える）。なければ、種類ごとの動かし方。</summary>
    internal Func<JobTurns, Task>? Run { get; init; }

    internal long Order { get; set; }
    internal bool PausedByOwner { get; set; }
    internal bool HoldsTurn { get; set; }

    /// <summary>休む番か（長く読むループが、鍵を取らずに見る）。</summary>
    internal bool ShouldRest
    {
        get => Volatile.Read(ref _shouldRest);
        set => Volatile.Write(ref _shouldRest, value);
    }

    private bool _shouldRest;
    internal bool Selected { get; set; }
    internal bool NeedsRun { get; set; } = true;
    internal TaskCompletionSource? Waiter { get; set; }
    internal CancellationTokenSource Stop { get; } = new();

    internal JobRecord ToRecord() => new(Id, Kind, Name, Priority, State, IsEnded ? null : Mark, Reason, CreatedUtc, UpdatedUtc);
}

/// <summary>
/// 裏の作業の列。優先 → 入った順に、使うもの（物理ディスク・GPU）が空いている作業だけを動かす。
/// 札は 1 つのファイルを読む間だけ持つので、先の作業が来ると、今のファイルを読み終えたところで替わる。
/// 休むとき（持ち主が休ませた・動画を見ているなど）は、ファイルの途中でも止まって札を返す（<see cref="JobPause"/>）。
/// </summary>
public sealed class JobQueue : IAsyncDisposable
{
    public static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(10);
    private const int MaxFailures = 3;

    /// <summary>終わった作業を一覧に残す長さ。</summary>
    private static readonly TimeSpan KeepEnded = TimeSpan.FromDays(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Func<JobTurns, Task>> _runners = [];
    private readonly List<BackgroundJob> _jobs = [];
    private readonly List<IReadOnlyList<JobResource>> _borrowed = [];
    private readonly Dictionary<string, Task> _running = [];
    private readonly IJobStore? _store;
    private readonly TimeProvider _time;
    private JobConditions _conditions = new();
    private DateTimeOffset? _restUntil;
    private long _order;
    private long _front;
    private bool _closing;

    public JobQueue(IJobStore? store = null, TimeProvider? time = null) => (_store, _time) = (store, time ?? TimeProvider.System);

    /// <summary>並び・状態・進み具合が変わった（どのスレッドからも来る）。</summary>
    public event Action? Changed;

    /// <summary>種類ごとの動かし方。前に閉じたときの続きは、登録したときに始まる。</summary>
    public void Register(string kind, Func<JobTurns, Task> run)
    {
        lock (_gate)
            _runners[kind] = run;
        Arrange();
    }

    /// <summary>前に閉じたときの続きと、終わった作業（1 日以内）を読み戻す。裏で呼ぶ。</summary>
    public void Restore()
    {
        if (_store is null)
            return;
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var record in _store.Load().OrderBy(r => r.CreatedUtc))
        {
            var ended = record.State is JobState.Done or JobState.Failed or JobState.Stopped;
            if (ended && now - record.UpdatedUtc > KeepEnded)
            {
                _store.Delete(record.Id);
                continue;
            }
            lock (_gate)
            {
                if (_jobs.Any(j => j.Id == record.Id))
                    continue;
                _jobs.Add(new(record.Id, record.Kind, record.Name, record.Priority, false, ++_order, record.CreatedUtc)
                {
                    State = ended ? record.State : JobState.Waiting, Mark = record.Mark, Reason = ended ? record.Reason : null,
                    UpdatedUtc = record.UpdatedUtc, NeedsRun = !ended,
                });
            }
        }
        Arrange();
    }

    public BackgroundJob Add(string kind, string name, JobPriority priority, string? mark = null, bool onlyWhenAway = false)
    {
        BackgroundJob job;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            job = new(Guid.NewGuid().ToString("N"), kind, name, priority, onlyWhenAway, ++_order, _time.GetUtcNow().UtcDateTime) { Mark = mark };
            _jobs.Add(job);
        }
        _store?.Save(job.ToRecord());
        Arrange();
        return job;
    }

    /// <summary>
    /// 動かし方をその場で渡す作業。kind と続きの印（mark）を付けると残しておき、途中で閉じたら、次に開いたときに
    /// <see cref="TakeUnfinished"/> で受け取って頼み直せる。付けなければ、閉じると消える。
    /// </summary>
    public BackgroundJob AddOnce(string name, JobPriority priority, Func<JobTurns, Task> run, string kind = "", string? mark = null)
    {
        BackgroundJob job;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            job = new(Guid.NewGuid().ToString("N"), kind, name, priority, false, ++_order, _time.GetUtcNow().UtcDateTime) { Run = run, Mark = mark };
            _jobs.Add(job);
        }
        Save(job.ToRecord(), job);
        Arrange();
        return job;
    }

    /// <summary>前に閉じたときに途中だった作業を列から外して渡す（受け取った側が頼み直す）。<see cref="Restore"/> のあとに呼ぶ。</summary>
    public IReadOnlyList<JobRecord> TakeUnfinished(string kind)
    {
        List<BackgroundJob> taken;
        lock (_gate)
        {
            taken = [.. _jobs.Where(j => j.Kind == kind && j.Run is null && !j.IsEnded)];
            _jobs.RemoveAll(taken.Contains);
        }
        foreach (var job in taken)
            _store?.Delete(job.Id);
        if (taken.Count > 0)
            Changed?.Invoke();
        return [.. taken.Select(j => j.ToRecord())];
    }

    private void Save(JobRecord record, BackgroundJob job)
    {
        if (job.Run is null || job.Kind.Length > 0)
            _store?.Save(record);
    }

    public IReadOnlyList<BackgroundJob> Jobs
    {
        get
        {
            lock (_gate)
                return [.. _jobs.OrderBy(Rank)];
        }
    }

    public void SetConditions(JobConditions conditions)
    {
        lock (_gate)
        {
            if (_conditions == conditions)
                return;
            _conditions = conditions;
        }
        Arrange();
    }

    /// <summary>すべて休む（TimeSpan.MaxValue は、再開するまで）。</summary>
    public void RestAll(TimeSpan length)
    {
        lock (_gate)
            _restUntil = length == TimeSpan.MaxValue ? DateTimeOffset.MaxValue : _time.GetUtcNow() + length;
        Arrange();
    }

    public void ResumeAll()
    {
        lock (_gate)
            _restUntil = null;
        Arrange();
    }

    public bool IsRestingAll
    {
        get
        {
            lock (_gate)
                return _restUntil > _time.GetUtcNow();
        }
    }

    /// <summary>この優先の作業が、今は休む番か（列に乗せる前の下調べも、同じときに休ませる）。</summary>
    public bool IsRestTime(JobPriority priority)
    {
        lock (_gate)
            return RestReason(new("", "", "", priority, false, 1, default)) is not null;
    }

    public void Rest(BackgroundJob job) => SetPaused(job, true);

    public void Resume(BackgroundJob job) => SetPaused(job, false);

    private void SetPaused(BackgroundJob job, bool paused)
    {
        lock (_gate)
            job.PausedByOwner = paused;
        Arrange();
    }

    /// <summary>一番上へ動かす。</summary>
    public void MoveFirst(BackgroundJob job)
    {
        lock (_gate)
            job.Order = --_front;
        Arrange();
    }

    public void Stop(BackgroundJob job)
    {
        lock (_gate)
        {
            if (job.IsEnded)
                return;
            (job.State, job.Reason, job.NeedsRun) = (JobState.Stopped, null, false);
            job.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        }
        job.Stop.Cancel();
        lock (_gate)
            if (!_running.ContainsKey(job.Id))
                job.Ended.TrySetResult(); // まだ始まっていなかった
        Save(job.ToRecord(), job);
        Arrange();
    }

    /// <summary>
    /// 列の外の短い仕事（走査）が、待たずにすぐ使う。返すまで、列の作業は今のファイルを読み終えたところで待つ（すべて休んでいる間も使える）。
    /// </summary>
    public IDisposable Borrow(IReadOnlyList<JobResource> resources)
    {
        lock (_gate)
            _borrowed.Add(resources);
        Arrange();
        return new Loan(this, resources);
    }

    /// <summary>時間で変わるもの（「1 時間休む」の終わり）を見直す。ときどき呼ぶ。</summary>
    public void Refresh() => Arrange();

    // 「先にする」を押したもの（Order が 0 以下）は優先より前、そのほかは 優先 → 入った順
    private static (int Group, long Order) Rank(BackgroundJob job) => (job.Order <= 0 ? -1 : (int)job.Priority, job.Order);

    private string? RestReason(BackgroundJob job)
    {
        if (job.PausedByOwner)
            return "休ませています";
        if (_restUntil > _time.GetUtcNow())
            return "すべて休んでいます";
        if (_conditions.Playing)
            return "動画を見ている間は休みます"; // 同じ HDD を読むと動画が止まるので、持ち主が始めた作業も
        if (job.Priority == JobPriority.Started)
            return null;
        if (_conditions.Hidden)
            return "MediaShelf の窓を開くと続けます";
        if (_conditions.BusyReason is { } busy)
            return busy;
        return job.OnlyWhenAway && _conditions.Idle < AwayAfter ? "PC を使っていないときに続けます" : null;
    }

    private void Arrange()
    {
        List<BackgroundJob> start = [];
        List<TaskCompletionSource> wake = [];
        lock (_gate)
        {
            if (_closing)
                return;
            var old = _time.GetUtcNow().UtcDateTime - KeepEnded;
            _jobs.RemoveAll(j => j.IsEnded && j.UpdatedUtc < old && !_running.ContainsKey(j.Id));
            // 今のファイルを読んでいる作業の札は、読み終えるまで空かない
            var held = new Dictionary<string, int>();
            var planned = new Dictionary<string, int>();
            foreach (var resource in _borrowed.SelectMany(r => r))
                held[resource.Key] = planned[resource.Key] = planned.GetValueOrDefault(resource.Key) + 1;
            foreach (var resource in _jobs.Where(j => j.HoldsTurn).SelectMany(j => j.Resources))
                held[resource.Key] = held.GetValueOrDefault(resource.Key) + 1;
            foreach (var job in _jobs.Where(j => !j.IsEnded).OrderBy(Rank))
            {
                job.Selected = false;
                if (job.Run is null && !_runners.ContainsKey(job.Kind))
                {
                    (job.State, job.Reason) = (JobState.Waiting, "準備ができると続けます");
                    continue;
                }
                var reason = RestReason(job);
                job.ShouldRest = reason is not null;
                if (reason is { } rest)
                {
                    // 今のファイルの区切りで止まる（JobPause）まで、または読み終えるまでは動いている
                    (job.State, job.Reason) = (job.HoldsTurn ? JobState.Running : JobState.Resting, rest);
                    continue;
                }
                if (job.Resources.FirstOrDefault(r => planned.GetValueOrDefault(r.Key) >= r.Limit) is { } full)
                {
                    (job.State, job.Reason) = (job.HoldsTurn ? JobState.Running : JobState.Waiting, $"{full.Label}を使っている作業のあと");
                    continue;
                }
                foreach (var resource in job.Resources)
                    planned[resource.Key] = planned.GetValueOrDefault(resource.Key) + 1;
                (job.Selected, job.State, job.Reason) = (true, JobState.Running, null);
                if (job.NeedsRun)
                {
                    job.NeedsRun = false;
                    start.Add(job);
                }
                else if (job.Waiter is { } waiter && job.Resources.All(r => held.GetValueOrDefault(r.Key) < r.Limit))
                {
                    foreach (var resource in job.Resources)
                        held[resource.Key] = held.GetValueOrDefault(resource.Key) + 1;
                    (job.HoldsTurn, job.Waiter) = (true, null);
                    wake.Add(waiter);
                }
            }
            foreach (var job in start)
                _running[job.Id] = Task.Run(() => RunAsync(job));
        }
        foreach (var waiter in wake)
            waiter.TrySetResult();
        Changed?.Invoke();
    }

    private async Task RunAsync(BackgroundJob job)
    {
        var state = JobState.Done;
        string? reason = null;
        for (var failures = 0; ;)
        {
            var mark = job.Mark;
            try
            {
                Func<JobTurns, Task> run;
                lock (_gate)
                    run = job.Run ?? _runners[job.Kind];
                await run(new(this, job)).ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) when (job.Stop.IsCancellationRequested)
            {
                state = JobState.Stopped;
                break;
            }
            catch (JobFailedException ex)
            {
                (state, reason) = (JobState.Failed, ex.Message);
                break;
            }
            catch (Exception ex)
            {
                failures = job.Mark == mark ? failures + 1 : 1; // 進んでから失敗したら、数え直す
                if (failures >= MaxFailures)
                {
                    (state, reason) = (JobState.Failed, ex.Message);
                    break;
                }
            }
            finally
            {
                lock (_gate)
                    (job.HoldsTurn, job.Waiter) = (false, null);
            }
        }
        JobRecord? record = null;
        lock (_gate)
        {
            _running.Remove(job.Id);
            // 閉じるために止めたものは、待っているまま残す（次に開いたときに続ける）
            if (!_closing && !job.IsEnded)
            {
                (job.State, job.Reason, job.UpdatedUtc) = (state, reason, _time.GetUtcNow().UtcDateTime);
                record = job.ToRecord();
            }
        }
        if (record is not null)
            Save(record, job);
        job.Ended.TrySetResult();
        Arrange();
    }

    internal async Task<IDisposable> NextAsync(BackgroundJob job, IReadOnlyList<JobResource> resources)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            job.Stop.Token.ThrowIfCancellationRequested();
            if (job.HoldsTurn)
                throw new InvalidOperationException("前の順番を返してから、次をもらう");
            (job.Resources, job.Waiter) = (resources, waiter);
        }
        using var stop = job.Stop.Token.Register(() => waiter.TrySetCanceled(job.Stop.Token));
        Arrange();
        await waiter.Task.ConfigureAwait(false);
        return new Turn(this, job);
    }

    /// <summary>ファイルの途中で休む: 札を返し、続けてよくなったら、もう一度もらう（返すのは前にもらった Turn）。</summary>
    internal void RestHere(BackgroundJob job)
    {
        lock (_gate)
        {
            if (!job.HoldsTurn)
                return; // 札を返したあとの後片付け
            job.HoldsTurn = false;
        }
        NextAsync(job, job.Resources).GetAwaiter().GetResult();
    }

    /// <summary>持ち主が押して始めた作業は休まない代わりに、使われている間は同じ長さだけ間を空けて、読む速さを半分にする。</summary>
    internal bool IsHalfSpeed(BackgroundJob job)
    {
        lock (_gate)
            return job.Priority == JobPriority.Started && _conditions.BusyReason is not null;
    }

    internal TimeProvider Time => _time;

    internal void Update(BackgroundJob job, Action<BackgroundJob> change, bool save)
    {
        JobRecord record;
        lock (_gate)
        {
            if (job.IsEnded)
                return;
            change(job);
            job.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            record = job.ToRecord();
        }
        if (save)
            Save(record, job);
        Changed?.Invoke();
    }

    /// <summary>今のファイルを読み終えるのを待って閉じる。続きの印は残る。</summary>
    public async ValueTask DisposeAsync()
    {
        Task[] running;
        lock (_gate)
        {
            if (_closing)
                return;
            _closing = true;
            running = [.. _running.Values];
        }
        foreach (var job in Jobs.Where(j => !j.IsEnded))
            await job.Stop.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private sealed class Loan(JobQueue queue, IReadOnlyList<JobResource> resources) : IDisposable
    {
        private int _returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) != 0)
                return;
            lock (queue._gate)
                queue._borrowed.Remove(resources);
            queue.Arrange();
        }
    }

    private sealed class Turn(JobQueue queue, BackgroundJob job) : IDisposable
    {
        private int _returned;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _returned, 1) != 0)
                return;
            lock (queue._gate)
                job.HoldsTurn = false;
            queue.Arrange();
        }
    }
}

/// <summary>やり直しても直らない失敗（モデルを読めないなど）。すぐ止めて理由を出す。</summary>
public sealed class JobFailedException(string message) : Exception(message);

/// <summary>動いている作業が、列とやり取りする窓口。</summary>
public sealed class JobTurns
{
    private static readonly TimeSpan LongestGap = TimeSpan.FromSeconds(2);

    /// <summary>これより短い間は空けずに、次の分と合わせる（タイマーは 15 ミリ秒より細かく待てず、小さいファイルが続くと半分よりずっと遅くなる）。</summary>
    private static readonly TimeSpan ShortestGap = TimeSpan.FromMilliseconds(50);

    private readonly JobQueue _queue;
    private readonly Lock _resting = new();
    private TimeSpan _owed;

    internal JobTurns(JobQueue queue, BackgroundJob job) => (_queue, Job) = (queue, job);

    public BackgroundJob Job { get; }

    public string? Mark => Job.Mark;

    public CancellationToken Cancel => Job.Stop.Token;

    /// <summary>順番をもらって 1 つ処理する。休む間・札が空くまでは、ここで待つ。</summary>
    public async Task RunAsync(IReadOnlyList<JobResource> resources, Func<CancellationToken, Task> work)
    {
        var started = 0L;
        using (await _queue.NextAsync(Job, resources).ConfigureAwait(false))
        {
            started = _queue.Time.GetTimestamp();
            JobPause.Enter(this);
            await work(Cancel).ConfigureAwait(false);
        }
        _owed = _queue.IsHalfSpeed(Job) ? _owed + _queue.Time.GetElapsedTime(started) : TimeSpan.Zero;
        if (_owed < ShortestGap)
            return;
        var gap = _owed < LongestGap ? _owed : LongestGap;
        _owed = TimeSpan.Zero;
        await Task.Delay(gap, _queue.Time, Cancel).ConfigureAwait(false);
    }

    /// <summary>休む番なら、続けてよくなるまで待つ（並べて読んでいるときは、1 つが待ち、ほかはそれを待つ）。</summary>
    internal void RestHere()
    {
        if (!Job.ShouldRest)
            return;
        lock (_resting)
            if (Job.ShouldRest)
                _queue.RestHere(Job);
    }

    /// <summary><see cref="RunAsync"/> の、待たずに書けない処理（並べて読まない、ふつうの処理）から呼ぶ形。画面のスレッドでは呼ばない。</summary>
    public void Run(IReadOnlyList<JobResource> resources, Action work) => RunAsync(resources, _ =>
    {
        work();
        return Task.CompletedTask;
    }).GetAwaiter().GetResult();

    public void Report(double? percent, string detail) => Report(percent, detail, null, false);

    /// <param name="file">今のファイルの進み具合（<see cref="BackgroundJob.FilePercent"/>）。</param>
    /// <param name="many">いくつものファイルを扱うか。</param>
    public void Report(double? percent, string detail, double? file, bool many) =>
        _queue.Update(Job, j => (j.Percent, j.Detail, j.FilePercent, j.IsMany) = (percent, detail, file, many), save: false);

    /// <summary>続きの印を残す（閉じても、ここから続ける）。</summary>
    public void Keep(string mark) => _queue.Update(Job, j => j.Mark = mark, save: true);

    /// <summary>読めなかったファイルを飛ばした。</summary>
    public void Skip() => _queue.Update(Job, j => j.Skipped++, save: false);
}
