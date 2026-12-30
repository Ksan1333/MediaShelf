using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Core.Model;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

// ---- 動画カードのスクラブ（2026-11-22 ユーザー希望「閲覧の 3: 動画カードのスクラブ」）----
// ギャラリーの動画のカードの上でマウスを左右に動かすと、その位置のコマを出す（左端が始め、右端が終わり近く）。
// コマは初めてマウスを乗せたときに裏で 10 枚取り出し、データの場所の scrub に置く（ファイルの大きさ・更新日時が変わったら取り直す）。
// 取り出すのは 1 本ずつ（ほかのカードへ移ったら、前の取り出しは次のコマから止める）。ぼかす作品は、マウスを乗せて外す設定のときだけ。
public sealed partial class ShellViewModel
{
    /// <summary>取り出すコマの数（カードの横幅をこの数に分ける）。</summary>
    public const int ScrubFrameCount = 10;

    /// <summary>動画のカードでスクラブするか（アプリでだけ true。テスト・見本の画面では、決めたときだけ）。</summary>
    public bool ScrubVideoCards { get; init; }

    /// <summary>コマを取り出す関数（テストで差し替える）。</summary>
    public Func<string, IReadOnlyList<double>, IReadOnlyList<string>, CancellationToken, int> FrameExtractor { get; init; } =
        (video, positions, outputs, cancel) => VideoFrames.Extract(video, positions, outputs, 320, cancel);

    /// <summary>コマを取り出し始めるまで、マウスをカードに乗せておく長さ（通り過ぎただけ・これから押すカードでは、動画を読まない）。</summary>
    public TimeSpan ScrubPatience { get; init; } = TimeSpan.FromMilliseconds(300);

    private WorkRow? _scrubRow;
    private CancellationTokenSource? _scrubCancel;
    private readonly Dictionary<string, (Task<string?> Job, CancellationToken Cancel)> _scrubJobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _scrubGate = new(1, 1);
    private Task _scrubTask = Task.CompletedTask;

    /// <summary>今のスクラブのコマを出し終わるまで待つ（テスト用）。</summary>
    public Task WhenScrubLoaded() => _scrubTask;

    private string ScrubCacheDirectory => Path.Combine(_dataDirectory is { Length: > 0 } dir ? dir : Path.Combine(Path.GetTempPath(), "MediaShelf"), "scrub");

    /// <summary>カードの上のマウスの位置（0〜1）が変わった。</summary>
    public void ScrubCard(WorkRow row, double fraction)
    {
        if (!ReferenceEquals(_scrubRow, row))
            EndScrub(); // ほかのカードへ移った: 前のカードはサムネイルに戻す
        if (!ScrubVideoCards || row.Kind != MediaKind.Video || row.Work.Unit != WorkUnit.File || (row.IsBlurred && !RevealOnHover))
            return;
        if (!ReferenceEquals(_scrubRow, row))
        {
            _scrubRow = row;
            _scrubCancel = new CancellationTokenSource();
        }
        var index = Math.Clamp((int)(fraction * ScrubFrameCount), 0, ScrubFrameCount - 1);
        row.ScrubPosition = Math.Clamp(fraction, 0, 1);
        if (row.ScrubIndex == index && row.ScrubFrame is not null)
            return;
        row.ScrubIndex = index;
        _scrubTask = ShowScrubFrameAsync(row, index, _scrubCancel!.Token);
    }

    /// <summary>カードからマウスが離れた: サムネイルに戻す。</summary>
    public void EndScrub()
    {
        _scrubCancel?.Cancel();
        _scrubCancel = null;
        if (_scrubRow is { } row)
        {
            row.ScrubFrame = null;
            row.ScrubIndex = -1;
        }
        _scrubRow = null;
    }

    /// <summary>動画を開く: カードのコマの取り出しを途中でやめる（始まるまで、同じ HDD を取り合わない）。</summary>
    private void StopCardFrames() => EndScrub();

    private async Task ShowScrubFrameAsync(WorkRow row, int index, CancellationToken cancel)
    {
        var video = FullPathOf(row);
        if (video is null)
            return;
        var folder = await FramesOfAsync(video, cancel);
        if (folder is null || cancel.IsCancellationRequested || !ReferenceEquals(_scrubRow, row) || row.ScrubIndex != index)
            return;
        var frame = await Task.Run(() => LoadFrame(Path.Combine(folder, index + ".jpg")));
        if (frame is not null && !cancel.IsCancellationRequested && ReferenceEquals(_scrubRow, row) && row.ScrubIndex == index)
            row.ScrubFrame = frame;
    }

    /// <summary>動画のコマのフォルダー（まだなければ取り出す。取り出せなければ null）。</summary>
    /// <param name="only">要るコマの番号（null なら全部）。</param>
    private Task<string?> FramesOfAsync(string video, CancellationToken cancel, int[]? only = null)
    {
        var jobKey = only is null ? video : video + "|strip";
        if (_scrubJobs.TryGetValue(jobKey, out var known) && (known.Job.IsCompleted ? known.Job is { IsCompletedSuccessfully: true, Result: not null } : !known.Cancel.IsCancellationRequested))
            return known.Job;
        var job = Task.Run(async () =>
        {
            FileInfo info;
            try
            {
                info = new FileInfo(video);
                if (!info.Exists)
                    return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{video.ToUpperInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..24];
            var folder = Path.Combine(ScrubCacheDirectory, key);
            var wanted = only ?? [.. Enumerable.Range(0, ScrubFrameCount)];
            var outputs = wanted.Select(i => Path.Combine(folder, i + ".jpg")).ToArray();
            if (outputs.All(File.Exists))
                return folder;
            if (only is null)
            {
                // カードの上を通っただけ・これから開くところ・動画を見ている間は、動画と HDD を取り合わない
                await Task.Delay(ScrubPatience, CancellationToken.None);
                if (cancel.IsCancellationRequested || _playerOpening is not null || IsAnyVideoWatched)
                    return null;
            }
            await _scrubGate.WaitAsync(CancellationToken.None);
            try
            {
                if (cancel.IsCancellationRequested)
                    return null;
                Directory.CreateDirectory(folder);
                // 始めと終わりの真っ黒なコマを避けて、2%〜92% を等しく分ける
                var positions = wanted.Select(i => 0.02 + 0.9 * i / (ScrubFrameCount - 1)).ToArray();
                FrameExtractor(video, positions, outputs, cancel);
                return outputs.All(File.Exists) ? folder : null;
            }
            catch (Exception e) when (e is PlaybackException or IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
            {
                return null;
            }
            finally
            {
                _scrubGate.Release();
            }
        }, CancellationToken.None);
        _scrubJobs[jobKey] = (job, cancel);
        return job;
    }

    private static ImageSource? LoadFrame(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // ファイルを開いたままにしない
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
