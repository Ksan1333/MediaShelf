using System.Text.Json.Serialization;

namespace MediaShelf.Collecting;

/// <summary>hitomi.la の記録から使う、本の情報（名前はどれも英字）。</summary>
/// <param name="Accounts">作家とサークルのアカウント（「artist/名前」「group/名前」。登録と同じ形で、空白は %20）。</param>
public sealed record HitomiBookInfo(int Id, string Title, IReadOnlyList<string> Accounts, IReadOnlyList<string> Parodies, IReadOnlyList<string> Characters, IReadOnlyList<string> Tags)
{
    public static HitomiBookInfo From(int id, HitomiGallery gallery) =>
        new(id, gallery.Title ?? "", gallery.Accounts ?? [], gallery.Parodies, gallery.Characters, gallery.Tags);

    /// <summary>「artist」か「group」のアカウントと、その英字の名前。</summary>
    public IEnumerable<(string Account, string Name)> PeopleIn(string kind) => Accounts.Where(a => a.StartsWith(kind + "/", StringComparison.Ordinal)).Select(a => (a, Uri.UnescapeDataString(a[(kind.Length + 1)..])));
}

/// <summary>手元の同人誌・CG 集（本）と、見つけた作品（docs/design/features/doujin-info.md）。</summary>
/// <param name="Key"><see cref="BookInfos.KeyOf"/>。</param>
/// <param name="Name">探した名前。</param>
/// <param name="Work">DLsite の作品。</param>
/// <param name="Hitomi">DLsite になく、hitomi.la で見つけた作品。</param>
/// <param name="Candidates">選んでもらう候補。hitomi.la のものは、番号が <see cref="BookInfos.HitomiId"/>。</param>
/// <param name="Adult">R-18 の売り場も探したか。</param>
/// <param name="Cover">保存した表紙のファイルの名前。</param>
public sealed record BookInfo(string Key, string Name, DateTimeOffset CheckedAt, DlsiteInfoState State, DlsiteWork? Work = null, HitomiBookInfo? Hitomi = null,
    IReadOnlyList<DlsiteCandidate>? Candidates = null, bool Adult = false, string? Cover = null)
{
    /// <summary>題名で探したか（番号だけで調べた本は、あとで題名を送ってよくなったら探す）。</summary>
    public bool AskedTitle { get; init; }

    /// <summary>どの版の決め方で決めたか（<see cref="DlsiteBooks.Rules"/>。書いていない前の記録は 0）。</summary>
    public int Rules { get; init; }

    /// <summary>hitomi.la も探したか。</summary>
    public bool AskedHitomi { get; init; }

    /// <summary>hitomi.la の作家とサークルの名前（登録してある人なら、登録の名前）。</summary>
    public IReadOnlyList<string>? Authors { get; init; }

    public string? Circle { get; init; }

    [JsonIgnore]
    public bool IsUsed => State is DlsiteInfoState.Sure or DlsiteInfoState.Chosen && (Work is not null || Hitomi is not null);

    [JsonIgnore]
    public IReadOnlyList<DlsiteCandidate> Choices => Candidates ?? [];
}

/// <summary>覚えておくファイル（データのフォルダーの book-info.json）。</summary>
public sealed class BookInfoStore(string path) : InfoStore<BookInfo>(path, "Books", i => i.Key);

public static class BookInfos
{
    private const string HitomiMark = "hitomi:";

    /// <summary>候補の番号に使う、hitomi.la の作品の番号。</summary>
    public static string HitomiId(int id) => HitomiMark + id;

    public static int? HitomiIdIn(string id) => id.StartsWith(HitomiMark, StringComparison.Ordinal) && int.TryParse(id.AsSpan(HitomiMark.Length), out var number) ? number : null;

    /// <summary>
    /// 覚えておくときの鍵：名前に番号があれば番号、なければ題名とサークル・作者（同じ題名で、サークルの違う本がある）。題名が読めなければ null。
    /// </summary>
    public static string? KeyOf(string? id, string? title, IEnumerable<string> people) =>
        id ?? (title is not null && NewReleases.FoldTitle(title) is { Length: > 0 } fold
            ? $"本:{fold}|{string.Join(',', people.Select(CreatorSiteSearch.Key).Where(k => k.Length > 0).Distinct().Order(StringComparer.Ordinal))}" : null);

    /// <summary>もう一度調べるころか（決まったもの・選んでもらうのを待つものは調べ直さない）。</summary>
    /// <param name="hasTitle">題名で探してよいか。</param>
    /// <param name="adult">今なら R-18 の売り場を探すか。</param>
    /// <param name="hitomi">今なら hitomi.la も探すか。</param>
    public static bool IsDue(BookInfo? info, bool hasTitle, bool adult, bool hitomi, DateTimeOffset now) =>
        AsksDlsite(info, hasTitle, adult, now) || info is { State: DlsiteInfoState.NotFound, AskedHitomi: false } && hitomi;

    /// <summary>DLsite から聞き直すか（hitomi.la だけがまだなら、そこから続ける）。</summary>
    public static bool AsksDlsite(BookInfo? info, bool hasTitle, bool adult, DateTimeOffset now) =>
        info is null
        || info.State is DlsiteInfoState.NotFound or DlsiteInfoState.Undecided && hasTitle && (!info.AskedTitle || adult && !info.Adult)
        || info.State == DlsiteInfoState.NotFound && now - info.CheckedAt >= TimeSpan.FromDays(180);
}

/// <summary>登録した作者と、その hitomi.la のアカウント。</summary>
public sealed class HitomiCreators
{
    public static HitomiCreators None { get; } = new([]);

    private readonly Dictionary<string, CreatorSummary> _byAccount = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILookup<string, CreatorSummary> _byName;

    public HitomiCreators(IReadOnlyList<CreatorSummary> creators)
    {
        var known = creators.Where(c => AccountsIn(c).Any()).ToList();
        foreach (var creator in known)
            foreach (var account in AccountsIn(creator))
                _byAccount.TryAdd(account, creator);
        _byName = known.SelectMany(c => c.Aliases.Concat(c.Circles).Append(c.Name).Append(ComikeCreators.NameOnly(c.Name)).Select(CreatorSiteSearch.Key).Where(k => k.Length > 0).Distinct().Select(k => (Key: k, Creator: c)))
            .ToLookup(c => c.Key, c => c.Creator, StringComparer.Ordinal);
    }

    private static IEnumerable<string> AccountsIn(CreatorSummary creator) => creator.Accounts.Where(a => a.Source == Sources.Hitomi).Select(a => a.AccountId);

    /// <summary>手元の名前の作者（サークル）の、hitomi.la のアカウント。登録していないか、hitomi.la のアカウントがなければ空。</summary>
    public IReadOnlyCollection<string> AccountsOf(IEnumerable<string> people) =>
        people.SelectMany(p => _byName[CreatorSiteSearch.Key(p)]).SelectMany(AccountsIn).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>作家とサークルの名前。登録してある人なら、登録の名前。サークルだけなら、作家にもサークルの名前を使う。</summary>
    public (IReadOnlyList<string> Authors, string? Circle) NamesOf(HitomiBookInfo book)
    {
        var circles = book.PeopleIn("group").Select(g => _byAccount.GetValueOrDefault(g.Account) is { } c ? c.Circles is [var one, ..] ? one : c.Name : g.Name).ToList();
        var authors = book.PeopleIn("artist").Select(a => _byAccount.GetValueOrDefault(a.Account)?.Name ?? a.Name).Distinct().Take(3).ToList();
        if (authors.Count == 0)
            authors = [.. book.PeopleIn("group").Select(g => _byAccount.GetValueOrDefault(g.Account)?.Name ?? g.Name).Take(1)];
        return (authors, circles.FirstOrDefault());
    }
}
