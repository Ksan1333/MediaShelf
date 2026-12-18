using System.Diagnostics;
using MediaShelf.App.Collect;
using MediaShelf.Core.Model;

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
        if (!CheckNewReleases || IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory) || _releaseLoop is { IsCompleted: false })
            return;
        _releaseWatcher = watcher ?? _releaseWatcher ?? new NewReleaseWatcher(_dataDirectory);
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
                _ownedSeries = await Task.Run(OwnedSeriesReader(), ct);
                ShowNewVolumes(_releaseWatcher!.Newer(_ownedSeries));
                await _releaseWatcher.CheckAsync(_ownedSeries, _ => ShowNewVolumes(_releaseWatcher.Newer(_ownedSeries)), ct);
                await Task.Delay(TimeSpan.FromHours(6), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 設定で止めた・アプリを閉じる
        }
    }

    /// <summary>
    /// 持っている漫画から、シリーズを作る処理（今の一覧を受け取っておき、裏で呼ぶ）。見るのは、基本のメディア（漫画・書類）と「巻をまとめる」メディアに
    /// 入っている作品だけ（同人誌などの自分で足したメディアの名前は外へ送らない）。R18 とつながっていないドライブの作品も除く。
    /// </summary>
    private Func<IReadOnlyList<OwnedSeries>> OwnedSeriesReader()
    {
        var shelves = _matchers.Where(m => !m.Media.Hidden && (m.Media.BuiltinKey == BuiltinMedia.Document || m.Media.MergeVolumes)).ToList();
        var works = _allWorks.Where(w => w.Kind == MediaKind.Manga && w.Availability == Availability.Online && w.AgeRating != AgeRating.R18 && shelves.Any(m => m.Contains(w))).ToList();
        var roots = _roots;
        return () => NewReleaseWatcher.OwnedSeriesOf(works.Select(w => (w.Title, _library.FullPathOf(w, roots))));
    }

    internal void ShowNewVolumes(IReadOnlyList<NewVolume> volumes)
    {
        if (volumes.SequenceEqual(NewVolumes)) return;
        NewVolumes = volumes;
        OnPropertyChanged(nameof(NewVolumes));
        if (IsHomePage) Home.Show();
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
