using System.Diagnostics;
using MediaShelf.App.Collect;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 新刊の検知（2026-12-18 ユーザー「新刊はそちらで」。中身は <see cref="NewReleaseWatcher"/>）。起動して 1 分たったら、持っている漫画のシリーズを
/// 裏で調べ、6 時間ごとにくり返す。新刊があればホームに 5 枚目のカードを出し、押すと巻の一覧を出す。設定の「集める」で止められる。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string NewReleasesLabel = "新刊";

    private NewReleaseWatcher? _releaseWatcher;
    private Task? _releaseLoop;
    private CancellationTokenSource? _releaseStop;
    private IReadOnlyList<OwnedSeries> _ownedSeries = [];
    private bool _checkNewReleases = true;

    /// <summary>今わかっている新刊（新しく出た順）。</summary>
    public IReadOnlyList<NewVolume> NewVolumes { get; private set; } = [];

    /// <summary>持っている漫画の新刊を調べる（設定）。外すと、調べるのをやめてカードも消す。</summary>
    public bool CheckNewReleases
    {
        get => _checkNewReleases;
        set
        {
            if (!SetProperty(ref _checkNewReleases, value)) return;
            SaveSettings();
            if (value) StartNewReleaseWatch();
            else
            {
                _releaseStop?.Cancel();
                ShowNewVolumes([]);
            }
        }
    }

    /// <summary>新刊を調べ始める（ライブラリを読み終えたあと。調べている途中なら何もしない）。</summary>
    internal void StartNewReleaseWatch(TimeSpan? firstDelay = null, NewReleaseWatcher? watcher = null)
    {
        if (!CheckNewReleases || IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory) || _releaseLoop is { IsCompleted: false } && _releaseStop is { IsCancellationRequested: false })
            return;
        _releaseWatcher = watcher ?? _releaseWatcher ?? new NewReleaseWatcher(_dataDirectory, LookupWeb);
        _releaseStop = new CancellationTokenSource();
        _releaseLoop = WatchReleasesAsync(firstDelay ?? TimeSpan.FromMinutes(1), _releaseStop.Token);
    }

    /// <summary>調べ終えるまで（テスト用）。</summary>
    internal Task NewReleaseLoop => _releaseLoop ?? Task.CompletedTask;

    private async Task WatchReleasesAsync(TimeSpan firstDelay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(firstDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                var rest = TimeSpan.FromHours(6);
                try
                {
                    _ownedSeries = await Task.Run(OwnedSeriesReader(), ct);
                    ShowNewVolumes(_releaseWatcher!.Newer(_ownedSeries));
                    using var shown = new LookupActivity(this, "持っている漫画の新刊を調べています");
                    shown.Left(_releaseWatcher.CountDue(_ownedSeries));
                    await _releaseWatcher.CheckAsync(_ownedSeries, _ =>
                    {
                        shown.Left(_releaseWatcher.CountDue(_ownedSeries));
                        if (!ct.IsCancellationRequested)
                            ShowNewVolumes(_releaseWatcher.Newer(_ownedSeries));
                    }, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    CrashLog.Write($"新刊を調べられなかった: {ex.Message}"); // 1 回の失敗で、次に起動するまで止めない
                    rest = TimeSpan.FromMinutes(30);
                }
                await Task.Delay(rest, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 設定で止めた・アプリを閉じる
        }
    }

    /// <summary>持っている漫画から、シリーズを作る処理（今の一覧を受け取っておき、裏で呼ぶ）。</summary>
    private Func<IReadOnlyList<OwnedSeries>> OwnedSeriesReader()
    {
        var works = LookupWorks();
        var roots = _roots;
        return () => NewReleaseWatcher.OwnedSeriesOf(works.Select(w => (w.Title, _library.FullPathOf(w, roots))));
    }

    internal void ShowNewVolumes(IReadOnlyList<NewVolume> volumes)
    {
        if (volumes.SequenceEqual(NewVolumes)) return;
        NewVolumes = volumes;
        OnPropertyChanged(nameof(NewVolumes));
        if (IsHomePage) Home.Show();
        RefreshRecommend();
    }

    /// <summary>ホームの新刊のカード：巻の一覧を出し、選んだ巻の国立国会図書館サーチのページを開く。</summary>
    private void ShowNewVolumes()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var lines = NewVolumes.Select(v => $"{v.Title} {NewReleaseWatcher.Number(v.Volume)} 巻（{NewReleaseWatcher.DescribeIssued(v.Issued, today)}。持っているのは {NewReleaseWatcher.Number(v.Owned)} 巻まで）").ToList();
        if (lines.Count == 0) return;
        var picked = _dialogs.Choose("新刊", "持っている漫画のシリーズの、持っている最後の巻より新しい巻です（国立国会図書館サーチで調べました）。選ぶと、その本のページを開きます。",
            lines, lines[0], "ページを開く");
        if (picked is null || NewVolumes.ElementAtOrDefault(lines.IndexOf(picked)) is not { } volume) return;
        try
        {
            Process.Start(new ProcessStartInfo(volume.Link) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusText = $"ページを開けませんでした: {e.Message}";
        }
    }
}
