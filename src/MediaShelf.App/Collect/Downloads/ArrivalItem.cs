using System.Windows.Media;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// ダウンロードの画面に並べる 1 件（2026-12-16）。届いたもの（履歴）か、この起動のダウンロード（待っている・保存中・届いた・取れなかった）。
/// </summary>
internal sealed class ArrivalItem
{
    private readonly string? _title, _url, _path;
    private readonly DateTimeOffset _at;
    private readonly long? _logId;
    private double _ratio;

    public ArrivalItem(Arrival arrival)
    {
        var log = arrival.Log;
        (Source, Id, _title, _url, _path, _at, _logId) = (log.Source, log.ExternalId ?? "", log.Title, log.Url, log.Path, log.CompletedAt, log.Id);
        (DurationSeconds, Pages) = (arrival.DurationSeconds, arrival.Pages);
        _ratio = TypicalRatio(Source);
    }

    public ArrivalItem(DownloadJob job)
    {
        Job = job;
        (Source, Id) = (job.Source, job.Id);
        _ratio = TypicalRatio(Source);
        HasSitePicture = job.Id.Length > 0; // 保存を頼んだあとから届く
    }

    /// <summary>この起動のダウンロード（前から届いていたものは null）。</summary>
    public DownloadJob? Job { get; }

    public string Source { get; }

    public string Id { get; }

    public string Title => Job?.Title ?? (string.IsNullOrWhiteSpace(_title) ? System.IO.Path.GetFileNameWithoutExtension(_path) is { Length: > 0 } name ? name : "（題名なし）" : _title);

    public string Url => Job?.Url ?? _url ?? "";

    public string? Path => Job?.Path ?? _path;

    public long? LogId => Job?.LogId ?? _logId;

    /// <summary>今の様子。一時停止で止めている最中のものは、もう待っているものとして見せる。</summary>
    public DownloadState State => Job is null ? DownloadState.Completed : Job is { State: DownloadState.Canceled, PauseRequested: true } ? DownloadState.Waiting : Job.State;

    public bool IsDone => State == DownloadState.Completed;

    /// <summary>1 日の中の並びの順。届くまでは頼んだ時刻のまま（届いても位置が動かない）。</summary>
    public DateTimeOffset At => Job?.AddedAt ?? _at;

    /// <summary>どの日に出すか。これから届くものは今日、届いたものは届いた日、取れなかったものは取れなかった日。</summary>
    public DateOnly Day(DateOnly today) => Job is not { } job ? DownloadDay.Of(_at)
        : job.IsActive ? today : DownloadDay.Of(job.CompletedAt ?? job.AddedAt);

    // ───────────── 長さ ─────────────

    public int? DurationSeconds { get; private set; }

    public int? Pages { get; private set; }

    /// <summary>保存したファイルの長さを測ったか（分からなかったものを、何度も測らない）。</summary>
    public bool IsMeasured { get; private set; }

    public void SetLength(int? seconds, int? pages)
    {
        (DurationSeconds, Pages, IsMeasured) = (DurationSeconds ?? seconds, Pages ?? pages, true);
        Changed?.Invoke();
    }

    /// <summary>「3:41」「28p」。分からなければ空。</summary>
    public string LengthText => DurationSeconds is > 0 and var s ? s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}"
        : Pages is > 1 and var p ? $"{p:N0}p" : "";

    // ───────────── 絵 ─────────────

    /// <summary>絵の形（横 ÷ 縦）。絵を読むまでは、そのサイトでよくある形。</summary>
    public double Ratio => _ratio;

    /// <summary>絵の形が分かっているか（分かったら、もう変えない）。</summary>
    public bool HasShape { get; private set; }

    public void SetShape(double ratio)
    {
        _ratio = ArrivalRows.Shape(ratio);
        HasShape = true;
    }

    /// <summary>サイトで見えていた絵の控えがあるか（なければ、保存したファイルから作る）。</summary>
    public bool HasSitePicture { get; set; }

    public ImageSource? Picture { get; private set; }

    /// <summary>届くまで見せる、色のない絵。</summary>
    public ImageSource? Gray { get; private set; }

    /// <summary>絵を探したが、なかった（届いたものは、題名の札にする）。</summary>
    public bool HasNoPicture { get; private set; }

    public void SetPicture(ImageSource? picture, ImageSource? gray)
    {
        (Picture, Gray, HasNoPicture) = (picture, gray, picture is null);
        Changed?.Invoke();
    }

    /// <summary>遠くへ離れたので、絵を手放す（見えたらまた読む）。</summary>
    public void DropPicture() => (Picture, Gray) = (null, null);

    /// <summary>絵・長さが分かった（画面のスレッドで呼ぶ）。</summary>
    public event Action? Changed;

    private static double TypicalRatio(string source) => source switch
    {
        Sources.Hitomi or Sources.Nhentai => 0.71,
        Sources.Pixiv or Sources.Booth => 1,
        Sources.Dlsite or Sources.AsmrOne => 1.33,
        Sources.Pawchive => 1.9,
        _ => 1.78,
    };
}
