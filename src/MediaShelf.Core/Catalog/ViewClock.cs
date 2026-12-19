namespace MediaShelf.Core.Catalog;

/// <summary>
/// 1 つの作品を見ていた長さを数える（docs/design/features/stats.md）。操作と操作の間が <see cref="Away"/> より長ければ、
/// その間は席を外していたとみなして数えない。
/// </summary>
public sealed class ViewClock(string workId, ViewKind kind, DateTime startedUtc, bool phone = false)
{
    public static readonly TimeSpan Away = TimeSpan.FromMinutes(5);

    private readonly HashSet<int> _pages = [];
    private readonly DateTime _startedUtc = startedUtc;
    private TimeSpan _counted;
    private bool _finished;

    public string WorkId { get; } = workId;

    public DateTime LastUtc { get; private set; } = startedUtc;

    /// <summary>操作があった（ページを送った・拡大した・再生が進んだ）。longest より長い間は数えない。</summary>
    public void Touch(DateTime now, TimeSpan? longest = null)
    {
        var gap = now - LastUtc;
        if (gap > TimeSpan.Zero && gap <= (longest ?? Away))
            _counted += gap;
        LastUtc = now;
    }

    /// <summary>数えずに時計だけ進める（止めている間）。</summary>
    public void Skip(DateTime now) => LastUtc = now;

    public void Page(int page, bool isLast)
    {
        _pages.Add(page);
        _finished |= isLast;
    }

    /// <summary>書く記録。1 秒も見ていなければ null。</summary>
    public ViewEvent? ToEvent() => _counted < TimeSpan.FromSeconds(1) ? null
        : new(WorkId, _startedUtc, (int)Math.Round(_counted.TotalSeconds), kind, _pages.Count, _finished, phone);
}
