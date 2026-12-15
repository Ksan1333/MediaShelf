using System.Diagnostics;
using MediaShelf.App.Collect;

namespace MediaShelf.App.Services;

/// <summary>
/// 窓を閉じたのに MediaShelf が終わらず、裏に残り続けるのを防ぐ（2026-11-12 ユーザー指摘「閉じてるんだけどバックグラウンドプロセスとして開いてることになってる」）。
/// crash.log で「起動」のあと「終了」がない回があった（窓は消えたが、終わる途中で止まっていた）。
/// 窓を閉じ始めてから <see cref="Limit"/> たっても終わっていなければ、そのことを crash.log に書いてプロセスを終わらせる。
/// 続きからの位置などの保存は、閉じる処理（最大 5 秒待つ）で済ませてある。
/// 2026-12-15: 終わらせる前に、止まっている場所などの手がかり（<see cref="ExitClues"/>）も残す。
/// </summary>
public static class ExitWatchdog
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>手がかりを集めるのを待つ上限。集められなくても、必ず終わらせる。</summary>
    private static readonly TimeSpan CluesLimit = TimeSpan.FromSeconds(8);
    private static int _started;

    /// <summary>
    /// 一度だけ見張りを始める。<paramref name="kill"/> は終わらせ方（既定はこのプロセスを終わらせる）、
    /// <paramref name="clues"/> は終わらせる前に手がかりを残す処理。
    /// </summary>
    public static bool Start(TimeSpan? limit = null, Action? kill = null, Action? clues = null)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return false;
        var wait = limit ?? Limit;
        var end = kill ?? (() => Process.GetCurrentProcess().Kill());
        new Thread(() =>
        {
            Thread.Sleep(wait);
            CrashLog.Write($"終了処理 窓を閉じてから {wait.TotalSeconds:0} 秒たっても終わらないので、終わらせる");
            if (clues is not null)
            {
                var writing = new Thread(() => WriteClues(clues)) { IsBackground = true, Name = "MediaShelf exit clues" };
                writing.Start();
                writing.Join(CluesLimit);
            }
            end();
        })
        { IsBackground = true, Name = "MediaShelf exit watchdog" }.Start();
        return true;
    }

    private static void WriteClues(Action clues)
    {
        try
        {
            clues();
        }
        catch (Exception ex)
        {
            CrashLog.Write($"終了処理 手がかりを残せなかった: {ex.Message}");
        }
    }
}
