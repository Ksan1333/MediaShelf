using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// 前の形（1 つの zip）でまとめた漫画を、PC を使っていないときに 1 シリーズずつ作品のフォルダーにほどく（ADR 0024。2026-12-19 ユーザー決定）。
// 5 分触っていなくて、ほかの作業（走査・ダウンロード・バックアップなど）も動画の再生もないときだけ始め、触ったらすぐやめる（書きかけは消し、元の zip はそのまま）。
public sealed partial class ShellViewModel
{
    private static readonly TimeSpan UnbundleIdle = TimeSpan.FromMinutes(5);

    /// <summary>この起動の間に変えられなかった zip（空きが足りないなど。何度も試さない）。</summary>
    private readonly HashSet<string> _unbundleFailed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>1 分ごとに見て、手が空いていれば 1 シリーズずつ変える（起動したときに呼ぶ。ct で終わる）。</summary>
    public async Task WatchUnbundleAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                try
                {
                    while (await UnbundleNextAsync(MediaShelf.Platform.UserIdle.Time, ct))
                    {
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    CrashLog.Write($"まとめた漫画を分けられなかった: {ex.Message}"); // 次の番でまた試す
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>手が空いていれば 1 シリーズだけ変える。変えたら true（idle は最後に触ってからの時間。テストで差し替える）。</summary>
    internal async Task<bool> UnbundleNextAsync(Func<TimeSpan> idle, CancellationToken ct)
    {
        if (idle() < UnbundleIdle || IsScanning || IsExecuting || WorkActivities.Any() || (Group?.Shells ?? [this]).Any(s => s.IsWatchingVideo || s.IsPlayingVideo) || _rewritingBundle || Jobs.Queue.IsRestingAll)
            return false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var watching = StopWhenTouchedAsync(idle, stop);
        StatusActivity? activity = null;
        try
        {
            // 見ている漫画は変えない（ほかのタブにしまったものも）
            var skip = new HashSet<string>(_unbundleFailed, StringComparer.OrdinalIgnoreCase);
            foreach (var open in ScreenTabs.Select(t => t.Viewer?.Work).Append(_viewerWork).OfType<WorkRow>())
            {
                if (FullPathOf(open) is { } path)
                    skip.Add(path);
            }
            var roots = _roots;
            if (await Task.Run(() => _library.NextUnbundle(roots, skip, stop.Token), stop.Token) is not { } next || IsScanning || WorkActivities.Any())
                return false;
            var bundle = next.Plan.Bundles[0];
            activity = BeginActivity($"「{next.Plan.Key}」を 1 巻ずつの zip に分けています（PC を触るとやめます）");
            activity.Percent = 0;
            var shown = activity;
            var progress = new ThrottledProgress<VolumeMergeProgress>(p =>
            {
                shown.Detail = VolumeMergeDetail(p);
                shown.Percent = p.OverallTotal == 0 ? 100 : p.OverallDone * 100.0 / p.OverallTotal;
            });
            var result = await Task.Run(() => _library.MergeVolumes([next], progress, stop.Token), stop.Token);
            if (result.Bundles == 0 || await Task.Run(() => File.Exists(bundle), ct))
                _unbundleFailed.Add(bundle);
            if (result.Bundles == 0 || next.Root.CurrentPath is not { } rootPath)
                return false;
            IReadOnlyCollection<string> scope = [Path.GetRelativePath(rootPath, next.Plan.Target)];
            if (await Task.Run(() => _library.ScanFolders(next.Root, scope), ct) is not null)
                await MergeScannedAsync([(next.Root, scope)]);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false; // 触ったのでやめた
        }
        finally
        {
            if (activity is not null)
                EndActivity(activity);
            await stop.CancelAsync();
            await watching;
        }
    }

    private static async Task StopWhenTouchedAsync(Func<TimeSpan> idle, CancellationTokenSource stop)
    {
        try
        {
            while (idle() >= UnbundleIdle)
                await Task.Delay(TimeSpan.FromMilliseconds(500), stop.Token);
            await stop.CancelAsync();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
