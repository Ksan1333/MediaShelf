using System.Diagnostics;
using System.Runtime.InteropServices;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.Services;

/// <summary>
/// 動かした道具（ffmpeg）が、動いたまま進まなくなったかを見る（2026-12-23: 音声を変える所で計算が終わらなくなり、1 時間止まったまま、後ろの作業も待たせた）。
/// 時間は見た回数で数えるので、休ませている間と、PC が眠っている間は入らない。
/// </summary>
internal sealed class StallWatch(int limit)
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    /// <summary>これだけ続けて（5 分）何も進まなければ、止まったとみなす。</summary>
    private const int Limit = 60;

    private (long Time, ulong Read) _last = (-1, 0);
    private int _still;

    /// <summary>1 回見る。できた長さも、読んだ量も、limit 回続けて変わらなければ true。</summary>
    public bool Look(long time, ulong read, bool resting)
    {
        if (resting || (time, read) != _last)
            (_last, _still) = ((time, read), 0);
        else
            _still++;
        return _still >= limit;
    }

    /// <summary>process が終わるか、返したものを捨てるまで見る。止まったら stalled を 1 回呼ぶ。</summary>
    public static IDisposable Follow(Process process, Func<long> time, Action stalled)
    {
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        var watch = new StallWatch(Limit);
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(Every, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (token.IsCancellationRequested)
                    return;
                try
                {
                    if (!GetProcessIoCounters(process.Handle, out var io))
                        return;
                    if (!watch.Look(time(), io.ReadBytes, JobPause.IsResting))
                        continue;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    return; // もう終わっている
                }
                stalled();
                return;
            }
        }, CancellationToken.None);
        return new Following(stop);
    }

    private sealed class Following(CancellationTokenSource stop) : IDisposable
    {
        public void Dispose() => stop.Cancel();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Others, ReadBytes, WrittenBytes, OtherBytes;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
}
