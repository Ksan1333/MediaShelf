using System.Diagnostics;
using System.Runtime.InteropServices;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.Services;

/// <summary>裏の作業が休む間、その作業で動かしている道具（ffmpeg など）も途中で止めておき、続けるときにそのまま動かす。</summary>
internal static class ProcessRest
{
    private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(200);

    /// <summary>process が終わるか、返したものを捨てるまで見る。</summary>
    public static IDisposable Follow(Process process)
    {
        var stop = new CancellationTokenSource();
        var token = stop.Token;
        var watching = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                if (JobPause.IsResting)
                    Rest(process);
                await Task.Delay(Every, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }, CancellationToken.None);
        return new Following(stop, watching);
    }

    private static void Rest(Process process)
    {
        try
        {
            if (process.HasExited || NtSuspendProcess(process.Handle) != 0)
                return;
            try
            {
                JobPause.Checkpoint();
            }
            catch (OperationCanceledException)
            {
                // 作業を止めた（道具は、止める側が終わらせる）
            }
            finally
            {
                _ = NtResumeProcess(process.Handle);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // もう終わっている
        }
    }

    private sealed class Following(CancellationTokenSource stop, Task watching) : IDisposable
    {
        public void Dispose()
        {
            stop.Cancel();
            watching.GetAwaiter().GetResult();
            stop.Dispose();
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(nint process);

    [DllImport("ntdll.dll")]
    private static extern int NtResumeProcess(nint process);
}
