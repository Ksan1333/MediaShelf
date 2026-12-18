using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Collect;

/// <summary>サイトの一覧から読み取った作品 1 つ（<see cref="SiteItemsView"/> に並べる）。画面のスレッドで使う。</summary>
internal sealed class SiteItem(string id, string url, string? title, string? thumb, string? preview = null, string? time = null)
{
    public string Id { get; } = id;

    public string Url { get; } = url;

    public string? Title { get; private set; } = title;

    /// <summary>絵の URL（絵のない投稿なら null）。</summary>
    public string? Thumb { get; private set; } = thumb;

    /// <summary>乗せたときに流す短い動画の URL（Rule34Video）。</summary>
    public string? Preview { get; private set; } = preview;

    /// <summary>再生時間（「3:21」の形。Rule34Video）。</summary>
    public string? Time { get; private set; } = time;

    public string Name => Title ?? $"ID {Id}";

    public bool IsReviewed { get; private set; }

    public bool IsSaved { get; private set; }

    /// <summary>保存の様子（頼んでいなければ null）。</summary>
    public DownloadState? Job { get; private set; }

    /// <summary>保存の進み具合（0〜100。分からなければ -1）。</summary>
    public int Percent { get; private set; } = -1;

    /// <summary>並べたときには、もう見ていた（隠す対象）。</summary>
    public bool IsSeen { get; private set; }

    /// <summary>この一覧で保存に触った（届いても取りやめても、隠さずに残す）。</summary>
    public bool IsTouched { get; set; }

    /// <summary>この一覧で見終わった・確認済みにした（並びが動かないように、隠さずに薄くする）。</summary>
    public bool IsDone { get; set; }

    /// <summary>押した時刻（続けて押した 2 回目で、取りやめにしない）。</summary>
    public long PressedAt { get; set; } = long.MinValue;

    public ImageSource? Picture { get; set; }

    /// <summary>絵がない・読めなかった。</summary>
    public bool HasNoPicture { get; set; }

    /// <summary>絵を読めなかった回数（何回かは、間を置いて取り直す）。</summary>
    public int PictureFailures { get; set; }

    public bool IsBusy => Job is DownloadState.Waiting or DownloadState.Preparing or DownloadState.Downloading;

    public bool IsFailed => !IsSaved && Job is DownloadState.Failed or DownloadState.Unavailable;

    /// <summary>まだ確認も保存もしていない（帯の「未確認」の数）。</summary>
    public bool IsFresh => !IsReviewed && !IsSaved;

    public bool IsHidable => IsSeen && !IsTouched && !IsBusy;

    /// <summary>薄く見せるか。</summary>
    public bool IsDimmed => (IsSeen || IsDone) && !IsTouched && !IsBusy;

    private bool _judged;

    /// <summary>確認・保存の様子を入れる。変わったら true。</summary>
    public bool SetState(bool reviewed, bool saved, DownloadJob? job)
    {
        var percent = job is { State: DownloadState.Downloading, Progress: >= 0 } ? (int)job.Progress : -1;
        var before = (IsReviewed, IsSaved, Job, Percent);
        (IsReviewed, IsSaved, Job, Percent) = (reviewed, saved && job is not { IsActive: true }, job?.State, percent);
        if (!_judged)
        {
            _judged = true;
            IsSeen = (IsReviewed || IsSaved) && !IsBusy;
        }
        return before != (IsReviewed, IsSaved, Job, Percent);
    }

    /// <summary>遅れて分かった題名・絵・短い動画を足す。絵が分かったら true。</summary>
    public bool Learn(string? title, string? thumb, string? preview = null, string? time = null)
    {
        Title ??= title;
        Preview ??= preview;
        Time ??= time;
        if (Thumb is not null || thumb is null)
            return false;
        (Thumb, HasNoPicture, PictureFailures) = (thumb, false, 0);
        return true;
    }

    /// <summary>絵に重ねる様子の言葉（なければ空）。</summary>
    public string StatusText => IsSaved ? "保存済み" : Job switch
    {
        DownloadState.Waiting => "待機中",
        DownloadState.Preparing => "準備中",
        DownloadState.Downloading => Percent >= 0 ? $"保存中 {Percent}%" : "保存中",
        DownloadState.Failed or DownloadState.Unavailable => "取れません",
        _ => IsDimmed && IsReviewed ? "確認済み" : "",
    };
}
