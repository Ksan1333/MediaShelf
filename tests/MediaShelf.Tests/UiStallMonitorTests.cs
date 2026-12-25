using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>
/// フリーズ対策の見張り（2026-11-20）: 画面のスレッドが止まったら 1 行残す・短い処理では残さない・止まり続けていれば途中でも残す・
/// 直前の操作は画面のスレッドの印だけ。時間で測るので、閾値と止める長さの差を大きく取る（並べて動く別のテストで少し揺れても落ちないように）。
/// 印（UiActivity）はプロセスで 1 つなので、このクラスのテストは順に動く（xUnit は同じクラスのテストを並べない）。
/// </summary>
public sealed class UiStallMonitorTests
{
    private static readonly TimeSpan Ping = TimeSpan.FromMilliseconds(20);

    [Fact]
    public void WritesALineWithTheLastOperationWhenTheUiThreadIsBlocked()
    {
        var lines = new ConcurrentQueue<string>();
        UiThread.Run(async () =>
        {
            using var monitor = new UiStallMonitor(Dispatcher.CurrentDispatcher, () => new UiStallContext(2, true), lines.Enqueue,
                interval: Ping, threshold: TimeSpan.FromMilliseconds(400));
            monitor.Start();
            await Task.Delay(150);
            var background = new Thread(() => UiActivity.Mark("裏のスレッドの処理"));
            background.Start();
            background.Join();
            UiActivity.Mark("テストの重い処理");
            Thread.Sleep(900); // 画面のスレッドを止める
            await WaitFor(() => lines.Any(l => l.Contains("テストの重い処理", StringComparison.Ordinal)));
        });
        var line = lines.First(l => l.Contains("テストの重い処理", StringComparison.Ordinal));
        Assert.StartsWith("画面の停止 ", line);
        Assert.True(StalledSeconds(line) >= 0.4, line);
        Assert.Matches(@"・GC の停止 \d+ ms・gen2 \d+ 回・ダウンロード中 2 件・バックアップ中$", line);
        Assert.DoesNotContain("裏のスレッドの処理", line); // 裏のスレッドの処理は画面を止めないので覚えない
    }

    [Fact]
    public void WritesNothingWhileTheUiThreadKeepsUp()
    {
        var lines = new ConcurrentQueue<string>();
        UiThread.Run(async () =>
        {
            using var monitor = new UiStallMonitor(Dispatcher.CurrentDispatcher, () => new UiStallContext(0, false), lines.Enqueue,
                interval: Ping, threshold: TimeSpan.FromSeconds(1));
            monitor.Start();
            for (var i = 0; i < 10; i++)
            {
                UiActivity.Mark("短い処理");
                Thread.Sleep(30);
                await Task.Delay(20);
            }
        });
        Assert.Empty(lines);
    }

    [Fact]
    public void WritesWhileTheUiThreadStaysStopped_AndTheLengthWhenItComesBack()
    {
        var lines = new ConcurrentQueue<string>();
        var whileStopped = 0;
        UiThread.Run(async () =>
        {
            using var monitor = new UiStallMonitor(Dispatcher.CurrentDispatcher, () => new UiStallContext(0, false), lines.Enqueue,
                interval: Ping, threshold: TimeSpan.FromMilliseconds(300), stillEvery: TimeSpan.FromMilliseconds(500));
            monitor.Start();
            await Task.Delay(150);
            UiActivity.Mark("止まったままの処理");
            Thread.Sleep(1400);
            whileStopped = lines.Count; // 止まっている間に裏のスレッドが書いた分
            await WaitFor(() => lines.Any(l => !l.StartsWith("画面の停止 続いている ", StringComparison.Ordinal)));
        });
        Assert.True(whileStopped >= 1, string.Join("\n", lines));
        var ongoing = lines.First();
        Assert.StartsWith("画面の停止 続いている ", ongoing);
        Assert.Contains("止まったままの処理", ongoing);
        Assert.DoesNotContain("ダウンロード中", ongoing); // 画面のスレッドでしか読めない様子は、止まっている間は書かない
        var back = lines.First(l => !l.StartsWith("画面の停止 続いている ", StringComparison.Ordinal));
        Assert.True(StalledSeconds(back) >= 1.0, back);
        Assert.Contains("止まったままの処理", back);
        Assert.EndsWith("・ダウンロード中 0 件・バックアップなし", back);
    }

    /// <summary>2026-11-21: 止まっている最中に画面のスレッドのスタックを本物のスナップショットから読み、止めているメソッドを書く（1 回の停止につき 1 回）。</summary>
    [Fact]
    public void WritesWhereTheUiThreadIsStopped_FromItsStack()
    {
        var lines = new ConcurrentQueue<string>();
        UiThread.Run(async () =>
        {
            using var monitor = new UiStallMonitor(Dispatcher.CurrentDispatcher, null, lines.Enqueue,
                interval: Ping, threshold: TimeSpan.FromMilliseconds(300), sampleStack: UiStackSampler.Read, sampleAfter: TimeSpan.FromMilliseconds(400));
            monitor.Start();
            await Task.Delay(150);
            StopTheUiThreadForTheTest();
            await WaitFor(() => lines.Any(l => l.StartsWith("画面の停止 ", StringComparison.Ordinal)));
        });
        var places = lines.Where(l => l.StartsWith("画面の停止の場所", StringComparison.Ordinal)).ToList();
        var place = Assert.Single(places);
        Assert.Contains("アプリの中では MediaShelf.Tests.UiStallMonitorTests.StopTheUiThreadForTheTest", place);
        // 止めている所まで読めている（.NET が Thread.Sleep を呼び出し元に埋め込むと、その名前は出ない）。落ちたときに、読めたスタックを全部出す
        Assert.True(place.Contains("Thread.Sleep", StringComparison.Ordinal)
            || place.Contains("[InlinedCallFrame] ← MediaShelf.Tests.UiStallMonitorTests.StopTheUiThreadForTheTest", StringComparison.Ordinal), place);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void StopTheUiThreadForTheTest() => Thread.Sleep(2000);

    /// <summary>何も処理していないのに返事がないときは、待っている相手を残して起こし直す（起こし直しても、そのまま動き続ける）。</summary>
    [Theory]
    [InlineData(30)]
    [InlineData(0)] // スタックを記録する回数を使い切ったあとも、起こし直す
    public void RousesTheUiThread_WhenItIsOnlyWaiting(int maxSamples)
    {
        var lines = new ConcurrentQueue<string>();
        var after = 0;
        UiThread.Run(async () =>
        {
            // スタックは「合図を待っている」ものに差し替える（本当に起きてこない状態は作れない）
            using var monitor = new UiStallMonitor(Dispatcher.CurrentDispatcher, () => new UiStallContext(0, false), lines.Enqueue,
                interval: Ping, threshold: TimeSpan.FromMilliseconds(300), sampleAfter: TimeSpan.FromMilliseconds(350), maxSamples: maxSamples, rouseAfter: TimeSpan.FromMilliseconds(500),
                sampleStack: _ => ["[InlinedCallFrame]", "(dynamicClass).IL_STUB_PInvoke", "System.Windows.Threading.Dispatcher.GetMessage", "System.Windows.Threading.Dispatcher.PushFrameImpl"]);
            monitor.Start();
            await Task.Delay(150);
            Thread.Sleep(1200);
            await WaitFor(() => lines.Any(l => l.StartsWith("画面の停止 ", StringComparison.Ordinal)));
            for (; after < 5; after++)
                await Task.Delay(10);
        });
        Assert.Equal(5, after);
        var line = Assert.Single(lines, l => l.StartsWith("画面が待ちから起きない（", StringComparison.Ordinal));
        Assert.Contains("待っている相手: ", line);
        Assert.DoesNotContain("聞けない", line);
        Assert.True(UiWait.IsIdle(["[InlinedCallFrame]", "(dynamicClass).IL_STUB_CLRtoCOM", "System.Windows.Threading.Dispatcher.GetMessage"]));
        Assert.False(UiWait.IsIdle(["System.IO.File.Exists", "MediaShelf.App.Program.Main", "System.Windows.Threading.Dispatcher.GetMessage"]));
        Assert.False(UiWait.IsIdle(null));
    }

    [Fact]
    public void DescribesTheStackInOneLine()
    {
        Assert.Equal("画面の停止の場所（止まって 1.00 秒）: アプリの中では MediaShelf.App.A.B・スタック System.X.Y ← MediaShelf.App.A.B ← System.Z.W",
            UiStackSampler.Describe(TimeSpan.FromSeconds(1), ["System.X.Y", "MediaShelf.App.A.B", "System.Z.W"]));
        Assert.Equal("画面の停止の場所（止まって 0.80 秒）: 読めませんでした", UiStackSampler.Describe(TimeSpan.FromMilliseconds(800), null));
    }

    [Fact]
    public void WritesNothingAfterItIsStopped()
    {
        var lines = new ConcurrentQueue<string>();
        UiThread.Run(async () =>
        {
            var monitor = new UiStallMonitor(Dispatcher.CurrentDispatcher, null, lines.Enqueue, interval: Ping, threshold: TimeSpan.FromMilliseconds(300));
            monitor.Start();
            await Task.Delay(100);
            monitor.Dispose();
            await Task.Delay(150);
            lines.Clear(); // PC が混んでいると、止める前に本当に待たされた分が残っている
            Thread.Sleep(800);
            await Task.Delay(200);
        });
        Assert.Empty(lines);
    }

    [Fact]
    public void DescribesTheStallInOneLine()
    {
        var start = TimeSpan.FromSeconds(100);
        var line = UiStallMonitor.Describe(TimeSpan.FromMilliseconds(1234),
            [new("ApplyFilter", start + TimeSpan.FromMilliseconds(10)), new("MergeAsync", start - TimeSpan.FromMilliseconds(350))],
            start, TimeSpan.FromMilliseconds(12.4), 1, new UiStallContext(2, true));
        Assert.Equal("画面の停止 1.23 秒・直前の操作 ApplyFilter（止まって 0.01 秒後）、MergeAsync（止まる 0.35 秒前）・GC の停止 12 ms・gen2 1 回・ダウンロード中 2 件・バックアップ中", line);
        Assert.Equal("画面の停止 続いている 10.00 秒・直前の操作 なし・GC の停止 0 ms・gen2 0 回",
            UiStallMonitor.Describe(TimeSpan.FromSeconds(10), [], start, TimeSpan.Zero, 0, null, ongoing: true));
    }

    [Fact]
    public void KeepsTheNewestMarksOfTheUiThread_JoiningRepeats()
    {
        UiActivity.BindTo(Environment.CurrentManagedThreadId);
        foreach (var name in new[] { "A", "B", "C", "C", "D" })
            UiActivity.Mark(name);
        var other = new Thread(() => UiActivity.Mark("裏"));
        other.Start();
        other.Join();
        var latest = UiActivity.Latest();
        Assert.Equal(["D", "C", "B"], latest.Select(e => e.Name));
        Assert.True(latest[0].At >= latest[1].At && latest[1].At >= latest[2].At);
    }

    private static double StalledSeconds(string line) =>
        double.Parse(Regex.Match(line, @"^画面の停止 (?:続いている )?(\d+\.\d\d) 秒").Groups[1].Value, CultureInfo.InvariantCulture);

    private static async Task WaitFor(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(20);
    }
}
