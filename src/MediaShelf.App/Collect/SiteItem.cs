using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>サイトの一覧から読み取った作品 1 つ（<see cref="SiteItemsView"/> に並べる）。画面のスレッドで使う。</summary>
internal sealed class SiteItem(SiteFound found)
{
    public string Id { get; } = found.Id;

    public string Url { get; } = found.Url;

    public string? Title { get; private set; } = found.Title;

    /// <summary>絵の URL（絵のない投稿なら null）。</summary>
    public string? Thumb { get; private set; } = found.Thumb;

    /// <summary>乗せたときに流す短い動画の URL（Rule34Video）。</summary>
    public string? Preview { get; private set; } = found.Preview;

    /// <summary>再生時間（「3:21」の形。Rule34Video）。</summary>
    public string? Time { get; private set; } = found.Time;

    /// <summary>作者（hitomi.la・nhentai・e-hentai・Pawchive）。</summary>
    public string? Author { get; private set; } = found.Author;

    /// <summary>ページ数（hitomi.la。分からなければ 0）。</summary>
    public int Pages { get; private set; } = found.Pages;

    /// <summary>投稿した日時（hitomi.la・Pawchive。分からなければ null）。</summary>
    public DateTimeOffset? Posted { get; private set; } = found.Posted;

    /// <inheritdoc cref="SiteFound.DayText"/>
    public string PostedText => SiteFound.DayText(Posted);

    /// <summary>作品の記録（hitomi.la。ページ数と、乗せたときに見せるページ）。</summary>
    public HitomiGallery? Gallery { get; private set; }

    /// <summary>作品の記録を読めなかった回数。</summary>
    public int GalleryFailures { get; set; }

    /// <summary>絵の幅 ÷ 高さ（まだ分からなければ null。絵を手放しても、並びが動かないように覚えておく）。</summary>
    public double? Aspect { get; set; }

    /// <summary>絵の右下に重ねる、長さの言葉（再生時間・ページ数）。</summary>
    public string LengthText => Time ?? (Pages > 0 ? $"{Pages:N0}ページ" : "");

    public string Name => Title ?? $"ID {Id}";

    public bool IsReviewed { get; private set; }

    public bool IsSaved { get; private set; }

    /// <summary>保存の様子（頼んでいなければ null）。</summary>
    public DownloadState? Job { get; private set; }

    /// <summary>保存の進み具合（0〜100。分からなければ -1）。</summary>
    public int Percent { get; private set; } = -1;

    /// <summary>並べたときには、もう見ていた（隠す対象）。</summary>
    public bool IsSeen { get; private set; }

    /// <summary>この一覧で保存に触った（届いても取りやめても、隠さずに残す。届いたら灰色）。</summary>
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

    /// <summary>整理でよく消す作者の作品なので、保存を止めた。</summary>
    public bool IsStopped => !IsSaved && Job == DownloadState.Stopped;

    /// <summary>止めた理由（止めていなければ null）。</summary>
    public string? StopReason { get; private set; }

    /// <summary>まだ確認も保存もしていない（帯の「未確認」の数）。</summary>
    public bool IsFresh => !IsReviewed && !IsSaved;

    public bool IsHidable => IsSeen && !IsTouched && !IsBusy;

    /// <summary>灰色で薄く見せるか。保存済みは、この一覧で保存したものもすぐ灰色にする。</summary>
    public bool IsDimmed => IsSaved || ((IsSeen || IsDone) && !IsTouched && !IsBusy);

    private bool _judged;

    /// <summary>確認・保存の様子を入れる。変わったら true。</summary>
    public bool SetState(bool reviewed, bool saved, DownloadJob? job)
    {
        var percent = job is { State: DownloadState.Downloading, Progress: >= 0 } ? (int)job.Progress : -1;
        var before = (IsReviewed, IsSaved, Job, Percent);
        (IsReviewed, IsSaved, Job, Percent) = (reviewed, saved && job is not { IsActive: true }, job?.State, percent);
        StopReason = IsStopped ? job!.Error : null;
        if (!_judged)
        {
            _judged = true;
            IsSeen = (IsReviewed || IsSaved) && !IsBusy;
        }
        return before != (IsReviewed, IsSaved, Job, Percent);
    }

    /// <summary>遅れて分かった題名・絵・短い動画を足す。絵が分かったら true。</summary>
    public bool Learn(SiteFound found)
    {
        Title ??= found.Title;
        Preview ??= found.Preview;
        Time ??= found.Time;
        Author ??= found.Author;
        Posted ??= found.Posted;
        if (Thumb is not null || found.Thumb is null)
            return false;
        (Thumb, HasNoPicture, PictureFailures) = (found.Thumb, false, 0);
        return true;
    }

    /// <summary>日本語の題名と作者に替える（nhentai の一覧には英字の題名しか出ない）。</summary>
    public void Rename(string title, string? author) => (Title, Author) = (title, author ?? Author);

    /// <summary>あとから分かった作者の名前を入れる（Pawchive）。</summary>
    public void Learn(string author) => Author ??= author;

    /// <summary>作品の記録から、ページ数・作者・絵の形・投稿した日時を足す（一覧や絵から分かっているものは変えない）。題名は、記録にあればそれにする（e-hentai）。</summary>
    public void Learn(HitomiGallery gallery)
    {
        Gallery = gallery;
        Title = gallery.Title ?? Title;
        Pages = gallery.Pages.Count;
        Author ??= gallery.Author;
        Aspect ??= gallery.Aspect;
        Posted ??= gallery.Posted;
    }

    /// <summary>絵に重ねる様子の言葉（なければ空）。</summary>
    public string StatusText => IsSaved ? "保存済み" : Job switch
    {
        DownloadState.Waiting => "待機中",
        DownloadState.Preparing => "準備中",
        DownloadState.Downloading => Percent >= 0 ? $"保存中 {Percent}%" : "保存中",
        DownloadState.Failed or DownloadState.Unavailable => "取れません",
        DownloadState.Stopped => "止めました",
        _ => IsDimmed && IsReviewed ? "確認済み" : "",
    };
}
