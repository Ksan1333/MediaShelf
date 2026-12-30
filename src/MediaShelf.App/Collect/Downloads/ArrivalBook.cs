using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// ダウンロードの画面に並べるもの全部（2026-12-16）: 履歴（DB に残る、届いたもの）と、この起動のダウンロード。
/// 同じものには、いつも同じ <see cref="ArrivalItem"/> を返す（並べ直しても絵を読み直さない）。
/// </summary>
internal sealed class ArrivalBook
{
    private readonly Dictionary<long, ArrivalItem> _log = [];
    private Dictionary<DownloadJob, ArrivalItem> _live = [];

    /// <summary>届いたものの履歴を入れる（前のものは捨てる）。</summary>
    /// <param name="hasPicture">サイトで見えていた絵の控えがあるか。</param>
    public void SetLog(IEnumerable<Arrival> arrivals, Func<ArrivalItem, bool> hasPicture)
    {
        _log.Clear();
        foreach (var arrival in arrivals)
        {
            var item = _log[arrival.Log.Id] = new ArrivalItem(arrival);
            item.HasSitePicture = item.Id.Length > 0 && hasPicture(item);
        }
    }

    public void Clear() => _log.Clear();

    public void Remove(long logId) => _log.Remove(logId);

    /// <param name="jobs">
    /// ダウンロードの一覧（新しい順。<see cref="DownloadService.Jobs"/>）。保存するファイルがなくて飛ばしたものは入れない。
    /// サイトから取れないもの（削除・非公開など）は、頼んだ日のうちだけ出す（あとは「取れなかったもの」の一覧だけ）。
    /// </param>
    public List<ArrivalItem> Items(IEnumerable<DownloadJob> jobs, DateOnly today)
    {
        var live = new Dictionary<DownloadJob, ArrivalItem>();
        foreach (var job in jobs.Reverse())
        {
            if (job.Withdrawn || job.State == DownloadState.Stopped // 止めたものは、「取れなかったもの」の一覧だけ
                || job.State == DownloadState.Unavailable && DownloadDay.Of(job.CompletedAt ?? job.AddedAt) != today
                || job.State == DownloadState.Completed && (job.Path is null || job.LogId is { } id && _log.ContainsKey(id)))
                continue;
            live[job] = _live.TryGetValue(job, out var item) ? item : Renewed(job);
        }
        _live = live;
        return [.. _log.Values, .. live.Values];
    }

    /// <summary>新しい仕事の 1 件。「もう一度」で作り直したものは、前の絵を引き継ぐ（絵が一瞬消えない）。</summary>
    private ArrivalItem Renewed(DownloadJob job)
    {
        var item = new ArrivalItem(job);
        if (_live.Values.FirstOrDefault(i => i.Id == job.Id && i.Source == job.Source && i.Id.Length > 0 && !i.IsDone) is { } before)
        {
            if (before.HasShape)
                item.SetShape(before.Ratio);
            if (before.Picture is not null)
                item.SetPicture(before.Picture, before.Gray);
        }
        return item;
    }
}
