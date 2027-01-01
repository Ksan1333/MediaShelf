using System.IO;
using System.Net.Http;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect;

/// <summary>
/// 手元の同人誌・CG 集を DLsite で、なければ hitomi.la で調べて、データのフォルダーの book-info.json に覚える（docs/design/features/doujin-info.md）。
/// DLsite へ送るのは <see cref="DlsiteBookSubject"/> の番号か題名だけ。hitomi.la へは題名を送らない。決まったものは調べ直さない。
/// </summary>
internal sealed class BookInfoWatcher(string dataDirectory, DlsiteInfoWatcher dlsite, ShopNewsWatcher shops, HitomiReader hitomi, Func<DateTimeOffset>? now = null)
{
    public const string FileName = "book-info.json";

    /// <summary>成人向けの売り場。</summary>
    private const string AdultFloor = "maniax";

    private const int MostCandidates = 6;

    private readonly BookInfoStore _store = new(Path.Combine(dataDirectory, FileName));
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);

    /// <summary>登録した作者（hitomi.la の作者と、手元の名前をつなぐ）。</summary>
    public HitomiCreators Creators { get; set; } = HitomiCreators.None;

    public BookInfo? Get(string key) => _store.Get(key);

    public bool IsEmpty => _store.IsEmpty;

    public bool IsResting => dlsite.IsResting;

    public bool IsHitomiResting => hitomi.IsResting;

    /// <summary>その本を、今 hitomi.la で調べてよいか。一般向けの本と、R-18 の売り場を見ない設定のときは調べない。</summary>
    private bool AsksHitomi(DlsiteBookSubject subject, bool onHitomi) => onHitomi && subject is { Title: not null, Floor: AdultFloor } && !hitomi.IsResting && !hitomi.IsBroken;

    /// <summary>選んでもらうのを待っている本のうち、前の決め方で残り、今の決め方なら決まる品（検索し直さずに決め直す）。</summary>
    private static DlsiteCandidate? SettledIn(DlsiteBookSubject subject, BookInfo? info) =>
        info is { State: DlsiteInfoState.Undecided, AskedHitomi: false, Rules: < DlsiteBooks.Rules } && subject.Title is { } title ? subject.Choose(title, info.Choices).Sure?.Work : null;

    /// <summary>
    /// これから調べる本（決め直せるもの、作者もサークルも分からないもの、ほかの順。その中では新しく入ったものから。同じ本は 1 回だけ）。
    /// </summary>
    /// <param name="onHitomi">「DLsite にない本は hitomi.la で調べる」がオンか。</param>
    public IReadOnlyList<DlsiteBookSubject> Due(IEnumerable<DlsiteBookSubject> subjects, bool onHitomi) =>
        [.. subjects.Where(s => s.Key is not null).Select(s => (Subject: s, Info: Get(s.Key!))).Select(s => (s.Subject, s.Info, IsSettled: SettledIn(s.Subject, s.Info) is not null))
            .Where(s => s.IsSettled || BookInfos.IsDue(s.Info, s.Subject.Title is not null, s.Subject.Floor == AdultFloor, AsksHitomi(s.Subject, onHitomi), _now()))
            .OrderByDescending(s => s.IsSettled).ThenBy(s => s.Subject.People.Count > 0).ThenByDescending(s => s.Subject.Work.CreatedAt)
            .Select(s => s.Subject).DistinctBy(s => s.Key)];

    // ---- 調べる ----

    /// <summary>1 冊調べて、覚える。持ち主が決めたものは変えない。DLsite につながらない・混んでいるときは null（覚えない）。</summary>
    public async Task<BookInfo?> LookUpAsync(DlsiteBookSubject subject, bool onHitomi, CancellationToken ct)
    {
        if (subject.Key is not { } key)
            return null;
        var found = Get(key);
        if (BookInfos.AsksDlsite(found, subject.Title is not null, subject.Floor == AdultFloor, _now()))
            found = await AskDlsiteAsync(subject, key, ct);
        else if (SettledIn(subject, found) is { } settled)
            found = await dlsite.ReadWorkAsync(settled.Id, ct) is (true, var work)
                ? found! with { CheckedAt = _now(), Rules = DlsiteBooks.Rules, State = work is null ? DlsiteInfoState.Undecided : DlsiteInfoState.Sure, Work = work, Candidates = work is null ? found.Candidates : null }
                : null;
        if (found is null)
            return null;
        if (found.State == DlsiteInfoState.NotFound && !found.AskedHitomi && AsksHitomi(subject, onHitomi))
            found = await AskHitomiAsync(subject, found, ct);
        if (Get(key) is { State: DlsiteInfoState.Chosen or DlsiteInfoState.Declined } decided)
            return decided; // 調べている間に、持ち主が決めた
        _store.Put(found);
        return found;
    }

    private async Task<BookInfo?> AskDlsiteAsync(DlsiteBookSubject subject, string key, CancellationToken ct)
    {
        BookInfo Result(DlsiteInfoState state, DlsiteWork? work = null, IReadOnlyList<DlsiteCandidate>? candidates = null) =>
            new(key, subject.Name, _now(), state, work, null, candidates is { Count: > 0 } ? candidates : null, subject.Floor == AdultFloor) { AskedTitle = subject.Title is not null, Rules = DlsiteBooks.Rules };

        if (subject.Id is { } id)
        {
            var (isRead, work) = await dlsite.ReadWorkAsync(id, ct);
            if (!isRead)
                return null;
            if (work is not null)
                return Result(DlsiteInfoState.Sure, work);
        }
        if (subject is not { Title: { } title, Floor: { } floor })
            return Result(DlsiteInfoState.NotFound);
        var page = DlsiteBooks.SearchPage(title, floor);
        var answer = await shops.Reader.AskAsync(page, ct);
        if (answer.IsRefused)
            return Result(DlsiteInfoState.NotFound); // 覚えないと、次の日も同じ本から始まり、残りが進まない
        if (answer.Text is not { } html)
            return null;
        var choice = subject.Choose(title, Shops.AsksAge(page, html) ? [] : Shops.DlsiteWorksOn(html));
        if (choice.Sure is { } sure)
        {
            var (isRead, work) = await dlsite.ReadWorkAsync(sure.Work.Id, ct);
            if (!isRead)
                return null;
            return work is not null ? Result(DlsiteInfoState.Sure, work) : Result(DlsiteInfoState.Undecided, null, [sure.Work]);
        }
        var others = choice.Others.Select(o => o.Work).ToList();
        return Result(others.Count > 0 ? DlsiteInfoState.Undecided : DlsiteInfoState.NotFound, null, others);
    }

    /// <summary>DLsite になかった本を hitomi.la で探す。つながらなければ、DLsite の結果だけを残す（あとで続きから探す）。</summary>
    private async Task<BookInfo> AskHitomiAsync(DlsiteBookSubject subject, BookInfo info, CancellationToken ct)
    {
        try
        {
            var choice = await HitomiBooks.FindAsync(subject.Title!, hitomi.Index, hitomi.GalleryAsync, ct);
            var asked = info with { CheckedAt = _now(), AskedHitomi = true };
            if (HitomiBooks.IsSure(subject.Title!, choice, Creators.AccountsOf(subject.People)))
                return WithHitomi(asked with { State = DlsiteInfoState.Sure }, HitomiBookInfo.From(choice.Found[0].Id, choice.Found[0].Gallery));
            return choice.Found.Count == 0 ? asked : asked with
            {
                State = DlsiteInfoState.Undecided,
                Candidates = [.. choice.Found.Take(MostCandidates).Select(f => new DlsiteCandidate(BookInfos.HitomiId(f.Id), f.Gallery.Title!, f.Gallery.Author))],
            };
        }
        catch (HttpRequestException) when (hitomi.IsResting)
        {
            return info;
        }
        catch (Exception ex) when (ex is FormatException or HttpRequestException)
        {
            hitomi.IsBroken = true;
            CrashLog.Write($"hitomi.la の索引を読めない形になっている（次に開くまで使わない）: {ex.Message}");
            return info;
        }
    }

    private BookInfo WithHitomi(BookInfo info, HitomiBookInfo book)
    {
        var (authors, circle) = Creators.NamesOf(book);
        return info with { Work = null, Cover = null, Hitomi = book, Authors = authors, Circle = circle };
    }

    // ---- 持ち主が決める ----

    /// <summary>候補の番号（DLsite の作品番号か <see cref="BookInfos.HitomiId"/>）の作品に決める。つながらなければ IsRead が false、その番号の作品がなければ Info が null。</summary>
    public async Task<(bool IsRead, BookInfo? Info)> ChooseAsync(BookInfo info, string id, CancellationToken ct)
    {
        BookInfo? decided;
        if (BookInfos.HitomiIdIn(id) is { } number)
        {
            try
            {
                decided = await hitomi.GalleryAsync(number, ct) is { } gallery ? WithHitomi(info, HitomiBookInfo.From(number, gallery)) : null;
            }
            catch (HttpRequestException)
            {
                return (false, null);
            }
        }
        else
        {
            var (isRead, work) = await dlsite.ReadWorkAsync(id, ct);
            if (!isRead)
                return (false, null);
            decided = work is null ? null : info with { Work = work, Hitomi = null, Authors = null, Circle = null, Cover = work.Id == info.Work?.Id ? info.Cover : null };
        }
        if (decided is null)
            return (true, null);
        _store.Put(decided = decided with { State = DlsiteInfoState.Chosen });
        return (true, decided);
    }

    /// <summary>「どれでもない」。</summary>
    public void Decline(BookInfo info) => _store.Put(info with { State = DlsiteInfoState.Declined, Work = null, Hitomi = null, Authors = null, Circle = null, Cover = null });

    // ---- 作品に入れる ----

    /// <summary>その場所の本に入れる値（見つけていなければ null）。走査と、名前の変更のたびに使う。</summary>
    public SiteNaming? NamingOf(string path, WorkUnit unit)
    {
        if (_store.IsEmpty || DlsiteBookShelf.KeyOf(path, unit) is not { } key || Get(key) is not { IsUsed: true } info)
            return null;
        if (info.Work is { } work)
            return DlsiteInfoWatcher.NamingOf(work, dlsite.CoverAt(info.Cover)) with { Authors = work.Authors is { Count: > 0 } authors ? [.. authors.Take(3)] : work.MakerName is { Length: > 0 } maker ? [maker] : [] };
        var book = info.Hitomi!;
        return new(null, info.Circle, null, null, null, // 載せた日は発売日ではないので、日付は入れない
           
            [.. HitomiWords.TagsOf(book.Parodies, book.Characters, book.Tags).Select(ViewModels.ShellViewModel.PageTagName)]) { Authors = info.Authors ?? [] };
    }

    /// <summary>その場所の本の、まだ取っていない表紙の鍵（DLsite の作品だけ。情報か絵がない・もう取ってあるなら null）。</summary>
    public string? CoverKeyOf(string path, WorkUnit unit) =>
        !_store.IsEmpty && DlsiteBookShelf.KeyOf(path, unit) is { } key && Get(key) is { IsUsed: true, Work.CoverUrl: not null } info && dlsite.CoverAt(info.Cover) is null ? key : null;

    /// <summary>表紙を取っておく（もうあれば何もしない）。取れたら true。</summary>
    public async Task<bool> SaveCoverAsync(string key, CancellationToken ct)
    {
        if (Get(key) is not { IsUsed: true, Work: { CoverUrl: not null } work } info || dlsite.CoverAt(info.Cover) is not null || await dlsite.DownloadCoverAsync(work, ct) is not { } file)
            return false;
        // 取っている間に、持ち主がほかの作品に決め直していたら、そちらを残す
        if (Get(key) is not { IsUsed: true, Work: { } now } latest || now.Id != work.Id)
            return false;
        _store.Put(latest with { Cover = file });
        return true;
    }

    /// <summary>本の名前を変えた: 見つけてある作品を、新しい名前にも付ける（新しい名前に作品番号を入れたときは、その番号で調べ直す）。</summary>
    public void Carry(string from, string to, WorkUnit unit)
    {
        if (!_store.IsEmpty && DlsiteBookShelf.KeyOf(from, unit) is { } old && DlsiteBookShelf.KeyOf(to, unit) is { } key && key != old
            && Get(old) is { IsUsed: true } info && Get(key) is not { IsUsed: true } && !Dlsite.IsValidId(key))
            _store.Put(info with { Key = key, Name = Path.GetFileNameWithoutExtension(to) });
    }
}
