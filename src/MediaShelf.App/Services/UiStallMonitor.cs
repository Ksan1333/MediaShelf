using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using MediaShelf.App.Collect;

namespace MediaShelf.App.Services;

/// <summary>画面が止まったときに、画面のスレッドで読むそのときの様子（ダウンロード中の数・バックアップ中か）。</summary>
public readonly record struct UiStallContext(int Downloads, bool BackupRunning);

/// <summary>
/// 画面のスレッドが止まったら crash.log に 1 行残す見張り（2026-11-20 フリーズ対策の見張り。仕様書の 11.6）。
/// 裏のスレッドが 100ms ごとに画面のスレッドへいちばん高い優先度（Send）で合図を送り、返るまでの時間を測る。
/// 500ms 以上かかったら、止まった長さ・直前の操作（<see cref="UiActivity.Mark"/>）・その間の GC の停止時間と gen2 の回数・
/// ダウンロード中の数・バックアップ中かを書く。返らないまま 10 秒たつごとに「続いている」も書く（止まったまま強制終了されても残るように）。
/// 時間はスリープ・休止状態の間は進まない時計で測る（スリープをはさんだ合図を、止まったと数えない）。
/// 2026-11-21: 止まったまま <see cref="DefaultSampleAfter"/> たったら、画面のスレッドのスタックを読んで「画面の停止の場所」の行も書く
/// （1 回の停止につき 1 回・起動 1 回につき <see cref="DefaultMaxSamples"/> 回まで。印のない停止の原因を記録から突き止めるため）。
/// </summary>
public sealed class UiStallMonitor : IDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan DefaultThreshold = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultStillEvery = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultSampleAfter = TimeSpan.FromMilliseconds(800);
    public const int DefaultMaxSamples = 30;

    /// <summary>何も処理していないのに返事がないとき、何を待っているかを調べて起こし直すまでの長さ。</summary>
    public static readonly TimeSpan DefaultRouseAfter = TimeSpan.FromSeconds(3);

    private readonly Dispatcher _dispatcher;
    private readonly Func<UiStallContext>? _context;
    private readonly Action<string> _write;
    private readonly TimeSpan _interval;
    private readonly TimeSpan _threshold;
    private readonly TimeSpan _stillEvery;
    private readonly Func<int, IReadOnlyList<string>?>? _sampleStack;
    private readonly TimeSpan _sampleAfter, _rouseAfter;
    private int _samplesLeft;
    private readonly ManualResetEvent _stop = new(false);
    private readonly AutoResetEvent _replied = new(false); // 閉じない（止めたあとに届いた合図が Set しても落ちないように）
    private readonly Action _ping;
    private int _started;
    private uint _thread; // 画面のスレッド（Windows の番号）

    // 送った合図（裏のスレッドが書いてから BeginInvoke で送り、画面のスレッドが読む）
    private TimeSpan _sentAt;
    private TimeSpan _pauseAtSend;
    private int _gen2AtSend;
    private string? _report; // 画面のスレッドが作った 1 行（止まっていなければ null）

    /// <param name="context">止まったときだけ、画面のスレッドで呼ぶ。</param>
    /// <param name="write">書く先（既定は crash.log）。裏のスレッドで呼ぶ。</param>
    /// <param name="sampleStack">止まっている最中に、画面のスレッド（マネージドのスレッド ID）のスタックを読む（null なら読まない）。裏のスレッドで呼ぶ。</param>
    public UiStallMonitor(Dispatcher dispatcher, Func<UiStallContext>? context = null, Action<string>? write = null,
        TimeSpan? interval = null, TimeSpan? threshold = null, TimeSpan? stillEvery = null,
        Func<int, IReadOnlyList<string>?>? sampleStack = null, TimeSpan? sampleAfter = null, int maxSamples = DefaultMaxSamples, TimeSpan? rouseAfter = null)
    {
        _rouseAfter = rouseAfter ?? DefaultRouseAfter;
        _sampleStack = sampleStack;
        _sampleAfter = sampleAfter ?? DefaultSampleAfter;
        _samplesLeft = maxSamples;
        _dispatcher = dispatcher;
        _context = context;
        _write = write ?? CrashLog.Write;
        _interval = interval ?? DefaultInterval;
        _threshold = threshold ?? DefaultThreshold;
        _stillEvery = stillEvery ?? DefaultStillEvery;
        _ping = OnPing;
    }

    /// <summary>見張りを始める（1 回だけ）。画面のスレッドで呼ぶ。</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;
        UiActivity.BindTo(_dispatcher.Thread.ManagedThreadId);
        _thread = UiWait.GetCurrentThreadId();
        _dispatcher.ShutdownStarted += (_, _) => _stop.Set(); // 終わるときの片付けは測らない
        new Thread(Run) { IsBackground = true, Name = "MediaShelf UI stall monitor" }.Start();
    }

    public void Dispose() => _stop.Set();

    private void Run()
    {
        try
        {
            Watch();
        }
        catch (Exception ex)
        {
            // 見張りのせいでアプリを落とさない（裏のスレッドの例外はプロセスごと終わらせる）。見張りだけをやめる
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    private void Watch()
    {
        WaitHandle[] handles = [_replied, _stop];
        while (!_stop.WaitOne(0))
        {
            _report = null;
            var sentAt = _sentAt = Now();
            var pauseAtSend = _pauseAtSend = GC.GetTotalPauseDuration();
            var gen2AtSend = _gen2AtSend = GC.CollectionCount(2);
            var operation = _dispatcher.BeginInvoke(DispatcherPriority.Send, _ping);
            if (operation.Status == DispatcherOperationStatus.Aborted)
                return; // 画面のスレッドが終わった
            var nextStill = _stillEvery;
            var sampled = _sampleStack is null || _samplesLeft <= 0;
            // 待っているだけなら、この長さで起こし直す。スタックを記録する回数を使い切ったあとは、そのときに読んで確かめる
            var rouseAt = _sampleStack is not null && sampled ? _rouseAfter : TimeSpan.MaxValue;
            var isIdle = false;
            while (true)
            {
                var wake = Math.Min(nextStill.Ticks, sampled ? rouseAt.Ticks : _sampleAfter.Ticks);
                var timeout = TimeSpan.FromTicks(wake) - (Now() - sentAt);
                var index = WaitHandle.WaitAny(handles, timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout);
                if (index == 0)
                    break;
                if (index == 1 || operation.Status == DispatcherOperationStatus.Aborted)
                    return;
                var waited = Now() - sentAt;
                if (!sampled && waited >= _sampleAfter)
                {
                    sampled = true;
                    _samplesLeft--;
                    var frames = _sampleStack!(_dispatcher.Thread.ManagedThreadId);
                    _write(UiStackSampler.Describe(waited, frames));
                    isIdle = UiWait.IsIdle(frames);
                    rouseAt = isIdle ? _rouseAfter : TimeSpan.MaxValue;
                    continue;
                }
                if (waited >= rouseAt)
                {
                    if (!isIdle && !UiWait.IsIdle(_sampleStack!(_dispatcher.Thread.ManagedThreadId)))
                    {
                        rouseAt = TimeSpan.MaxValue;
                        continue;
                    }
                    (isIdle, rouseAt) = (true, waited + _stillEvery);
                    _write($"画面が待ちから起きない（{Seconds(waited)} 秒）。起こし直す。{UiWait.Describe(_thread)}");
                    UiWait.Rouse(_thread);
                    continue;
                }
                if (waited < nextStill)
                    continue;
                // 止まり続けている: 画面のスレッドでは読めないので、様子（ダウンロード・バックアップ）は書かない
                _write(Describe(waited, UiActivity.Latest(), sentAt, GC.GetTotalPauseDuration() - pauseAtSend, GC.CollectionCount(2) - gen2AtSend, null, ongoing: true));
                nextStill += _stillEvery;
            }
            if (Volatile.Read(ref _report) is { } line && !_stop.WaitOne(0)) // 返事と「止める」が重なったら、止めるほうに従う
                _write(line); // ファイルに書くのは裏のスレッドで
            if (_stop.WaitOne(_interval))
                return;
        }
    }

    /// <summary>画面のスレッドで: 送ってからの時間を測り、長ければ 1 行を作る（直前の操作は、このあと別の印で変わる前に読む）。</summary>
    private void OnPing()
    {
        try
        {
            var waited = Now() - _sentAt;
            if (waited < _threshold)
                return;
            UiStallContext? context = null;
            try
            {
                context = _context?.Invoke();
            }
            catch (Exception ex)
            {
                // 様子が読めなくても、止まった長さは残す（見張りのせいで画面の処理の例外を出さない）
                System.Diagnostics.Debug.WriteLine(ex);
            }
            Volatile.Write(ref _report, Describe(waited, UiActivity.Latest(), _sentAt, GC.GetTotalPauseDuration() - _pauseAtSend, GC.CollectionCount(2) - _gen2AtSend, context));
        }
        finally
        {
            _replied.Set();
        }
    }

    /// <summary>
    /// crash.log の 1 行。例: 「画面の停止 1.23 秒・直前の操作 ApplyFilter（止まって 0.00 秒後）、MergeAsync（止まる 0.35 秒前）・GC の停止 12 ms・gen2 1 回・ダウンロード中 2 件・バックアップ中」。
    /// </summary>
    /// <param name="stalledAt">止まり始めた（合図を送った）時刻。直前の操作がそれより前か後かを書く。</param>
    public static string Describe(TimeSpan length, IReadOnlyList<UiActivity.Entry> recent, TimeSpan stalledAt, TimeSpan gcPause, int gen2,
        UiStallContext? context, bool ongoing = false)
    {
        var text = new StringBuilder(ongoing ? "画面の停止 続いている " : "画面の停止 ");
        text.Append(Seconds(length)).Append(" 秒・直前の操作 ");
        if (recent.Count == 0)
            text.Append("なし");
        else
            text.AppendJoin("、", recent.Select(e => e.At <= stalledAt
                ? $"{e.Name}（止まる {Seconds(stalledAt - e.At)} 秒前）"
                : $"{e.Name}（止まって {Seconds(e.At - stalledAt)} 秒後）"));
        text.Append(CultureInfo.InvariantCulture, $"・GC の停止 {gcPause.TotalMilliseconds:0} ms・gen2 {gen2} 回");
        if (context is { } c)
            text.Append(CultureInfo.InvariantCulture, $"・ダウンロード中 {c.Downloads} 件・").Append(c.BackupRunning ? "バックアップ中" : "バックアップなし");
        return text.ToString();
    }

    private static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>スリープ・休止状態の間は進まない時計（QueryUnbiasedInterruptTime。分解能はおよそ 16ms）。</summary>
    public static TimeSpan Now() =>
        QueryUnbiasedInterruptTime(out var ticks) ? TimeSpan.FromTicks((long)ticks) : TimeSpan.FromMilliseconds(Environment.TickCount64);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
