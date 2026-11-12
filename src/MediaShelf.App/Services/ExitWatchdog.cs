using System.Diagnostics;
using MediaShelf.App.Collect;

namespace MediaShelf.App.Services;

/// <summary>
/// 窓を閉じたのに MediaShelf が終わらず、裏に残り続けるのを防ぐ（2026-11-12 ユーザー指摘「閉じてるんだけどバックグラウンドプロセスとして開いてることになってる」）。
/// crash.log で「起動」のあと「終了」がない回があった（窓は消えたが、終わる途中で止まっていた）。
/// 窓を閉じ始めてから <see cref="Limit"/> たっても終わっていなければ、そのことを crash.log に書いてプロセスを終わらせる。
/// 続きからの位置などの保存は、閉じる処理（最大 5 秒待つ）で済ませてある。
/// </summary>
public static class ExitWatchdog
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static int _started;

    /// <summary>一度だけ見張りを始める。<paramref name="kill"/> はテスト用（既定はこのプロセスを終わらせる）。</summary>
    public static bool Start(TimeSpan? limit = null, Action? kill = null)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return false;
        var wait = limit ?? Limit;
        var end = kill ?? (() => Process.GetCurrentProcess().Kill());
        new Thread(() =>
        {
            Thread.Sleep(wait);
            CrashLog.Write($"終了処理 窓を閉じてから {wait.TotalSeconds:0} 秒たっても終わらないので、終わらせる");
            end();
        })
        { IsBackground = true, Name = "MediaShelf exit watchdog" }.Start();
        return true;
    }
}
