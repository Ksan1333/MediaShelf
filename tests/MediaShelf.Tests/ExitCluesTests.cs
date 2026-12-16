using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Threading;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>2026-12-15: 窓を閉じたのに終わらないとき、次に調べられるように、画面のスレッドの様子を crash.log に残す。</summary>
public sealed class ExitCluesTests
{
    /// <summary>何もせずに待っているだけ（2026-11-27・12-03 と同じ）なら、終わり始めていないことと、残っている窓の種類が分かる。</summary>
    [Fact]
    public void AnIdleUiThread_LeavesItsStateAndTheOpenWindows()
    {
        var lines = new ConcurrentQueue<string>();
        UiThread.Run(async () =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            var window = new Window { Title = "架空の作品", Left = -10000, Top = -10000, Width = 200, Height = 120, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            // 窓を出した直後は、まだ描く処理などをしていることがある。待ちに入ったところを読めるまでくり返す
            for (var i = 0; i < 50 && !lines.Any(l => l.Contains("GetMessage", StringComparison.Ordinal)); i++)
            {
                await Task.Delay(100);
                lines.Clear();
                await Task.Run(() => ExitClues.Write(ui, () => [window], lines.Enqueue));
            }
            window.Close();
        });
        var text = string.Join("\n", lines);
        Assert.Equal(3, lines.Count);
        Assert.Contains("終了処理 画面の停止の場所", text);
        Assert.Contains("GetMessage", text); // 待っているところ
        Assert.Contains("終了処理 画面のスレッド: 終わり始めていない", text);
        Assert.Contains("終了処理 残っている窓: Window（見えている）", text);
        Assert.DoesNotContain("架空の作品", text); // 題名（作品の名前）は書かない
    }

    /// <summary>何かの処理で止まっているときは、その場所が分かり、返事を待ち続けない。</summary>
    [Fact]
    public void AStoppedUiThread_LeavesThePlace_WithoutWaitingForIt()
    {
        var lines = new ConcurrentQueue<string>();
        using var stopped = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        UiThread.Run(async () =>
        {
            var ui = Dispatcher.CurrentDispatcher;
            var writing = Task.Run(() =>
            {
                stopped.Wait(TimeSpan.FromSeconds(30)); // 止まってから調べる（先に調べると、まだ止まっていない場所が出る）
                ExitClues.Write(ui, () => [], lines.Enqueue);
            });
            var finished = writing.ContinueWith(_ => go.Set(), TaskScheduler.Default);
            StopTheUiThreadForTheTest(stopped, go);
            await finished;
        });
        var text = string.Join("\n", lines);
        Assert.Contains("アプリの中では MediaShelf.Tests.ExitCluesTests.StopTheUiThreadForTheTest", text);
        Assert.Contains("終了処理 残っている窓: 画面のスレッドが返事をしない", text);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void StopTheUiThreadForTheTest(ManualResetEventSlim stopped, ManualResetEventSlim go)
    {
        stopped.Set();
        Assert.True(go.Wait(TimeSpan.FromSeconds(30)));
    }
}
