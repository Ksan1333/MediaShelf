using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>店を探す作者。</summary>
/// <param name="Names">探す名前（登録した名前・サークル名・別名義）。</param>
public sealed record ShopSeeker(IReadOnlyList<string> Names, IReadOnlyList<AccountRef> Accounts)
{
    /// <summary>1 つの店で探す名前の数。</summary>
    private const int Most = 4;

    public static ShopSeeker Of(CreatorSummary creator) => new(NamesOf(creator.Name, creator.Circles, creator.Aliases), creator.Accounts);

    /// <summary>「架空の人 (架空の工房)」は「架空の人」と「架空の工房」、「架空の人@仕事募集中」は「架空の人」にして、サークル名・別名義と並べる。</summary>
    public static IReadOnlyList<string> NamesOf(string name, IEnumerable<string> circles, IEnumerable<string> aliases)
    {
        var text = name.Replace('（', '(').Replace('）', ')').Replace('＠', '@').Trim();
        var parts = new List<string>();
        if (text.IndexOf('(') is var open and > 0 && text.EndsWith(')'))
            parts.AddRange([text[..open], text[(open + 1)..^1]]);
        else if (text.IndexOf('@') is var at and > 0)
            parts.Add(text[..at]);
        else
            parts.Add(text);
        return [.. parts.Concat(circles).Concat(aliases).Select(n => n.Trim()).Where(n => CreatorSiteSearch.Key(n).Length > 0).DistinctBy(CreatorSiteSearch.Key).Take(Most)];
    }

    /// <summary>何を探したかの印（名前を直した・R-18 も見るようにしたら変わるので、探し直す）。</summary>
    public string Stamp(bool adult) => string.Join('\n', Names.Select(CreatorSiteSearch.Key)) + (adult ? "#18" : "");
}

public enum ShopVerdict
{
    /// <summary>本人の店と分かった。</summary>
    Found,

    /// <summary>名前の合う店がない。</summary>
    Nothing,

    /// <summary>名前の合う店はあるが、本人のものか決められない（「店を探す」で選んでもらう）。</summary>
    Unsure,

    /// <summary>店のページを読めなかった（次の回に、もう一度探す）。</summary>
    Unread,
}

public sealed record ShopAnswer(ShopVerdict Verdict, IReadOnlyList<ShopCircle> Circles)
{
    internal static ShopAnswer Of(ShopVerdict verdict) => new(verdict, []);
}

/// <summary>1 回りで探した結果（作者 × 店の数）。</summary>
public sealed class ShopFill
{
    public int Added, Nothing, Unsure, Unread;
    public int Searched => Added + Nothing + Unsure;
}

/// <summary>
/// 作者の店を自動で探す（2026-12-23 ユーザー「自動で登録してほしい」「アーティスト登録時にも自動で探すんよね？」）。
/// 同じ名前の別の人を登録しないよう、次のどれかのときだけ本人の店とする:
/// BOOTH の店のページに、登録してある pixiv・X へのリンクがある／店の名前（URL）が X・pixiv の名前と同じ／サークル名と作家名の両方が合う／
/// ありふれた短い名前ではなく、名前が完全に同じサークルがその店に 1 つだけある／作家の名前が同じで、そのサークルの品のほとんどがその人のもの。
/// </summary>
public sealed partial class ShopFinder(Func<ShopPage, CancellationToken, Task<string?>> read)
{
    /// <summary>前に探した作者を、もう一度探すまで（あとから店を出す人もいる）。</summary>
    public static readonly TimeSpan Again = TimeSpan.FromDays(180);

    private const int MostToOpen = 3;
    private const double Mostly = 0.8;

    /// <summary>
    /// まだ探していない作者の店を探し、見つけたものをアカウントに足す（新しく登録した作者から。店ごとに並べて進める）。
    /// その店をもう登録してある作者は探さない。前に外した店・ほかの作者に登録した店は足さない。
    /// </summary>
    /// <param name="added">足すたびに呼ぶ（作者と、足したアカウント）。</param>
    public async Task<ShopFill> FillAsync(Store store, bool adult, Func<string, bool> isResting, Action<CreatorSummary, IReadOnlyList<AccountRef>>? added, CancellationToken ct,
        Action<string, ShopFill>? progress = null)
    {
        var result = new ShopFill();
        var (creators, searched) = await Task.Run(() => (store.GetCreators().OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id).ToList(),
            store.GetShopSearches(DateTimeOffset.Now - Again)), ct);
        await Task.WhenAll(Shops.All.Select(shop => Task.Run(async () =>
        {
            var unread = 0;
            foreach (var creator in creators)
            {
                ct.ThrowIfCancellationRequested();
                var seeker = ShopSeeker.Of(creator);
                if (seeker.Names.Count == 0 || creator.Accounts.Any(a => Shops.Find(a.Url)?.Shop == shop)
                    || searched.TryGetValue((creator.Id, shop), out var before) && (before == seeker.Stamp(adult) || before == seeker.Stamp(true)))
                    continue;
                if (isResting(shop) || unread >= 3)
                    break;
                var answer = await FindAsync(seeker, shop, adult, ct);
                if (answer.Verdict == ShopVerdict.Unread)
                {
                    unread++;
                    Interlocked.Increment(ref result.Unread);
                    continue;
                }
                unread = 0;
                var accounts = answer.Circles.Select(c => CreatorAccounts.Parse(c.Url)).OfType<AccountRef>().ToList();
                var fresh = accounts.Count > 0 ? store.AddFoundCreatorAccounts(creator.Id, accounts) : [];
                store.SetShopSearch(creator.Id, shop, seeker.Stamp(adult));
                if (fresh.Count > 0)
                    added?.Invoke(creator, fresh);
                Interlocked.Increment(ref fresh.Count > 0 ? ref result.Added : ref answer.Verdict == ShopVerdict.Unsure ? ref result.Unsure : ref result.Nothing);
                progress?.Invoke(shop, result);
            }
        }, ct)));
        return result;
    }

    /// <summary>1 つの店で、作者の店を探す。</summary>
    public async Task<ShopAnswer> FindAsync(ShopSeeker who, string shop, bool adult, CancellationToken ct)
    {
        var names = who.Names;
        if (shop != Shops.Booth && names.Count == 1 && IsCommon(CreatorSiteSearch.Key(names[0])))
            return ShopAnswer.Of(ShopVerdict.Unsure); // 短い名前 1 つだけでは、見つけても決められないので、聞かない
        var pages = new List<(ShopPage, string)>();
        foreach (var page in names.SelectMany(n => Shops.SearchPages(n, adult)).Where(p => p.Shop == shop).DistinctBy(p => p.Url))
        {
            if (await read(page, ct) is not { } html)
                return ShopAnswer.Of(ShopVerdict.Unread);
            if (html.Length > 0 && !Shops.AsksAge(page, html))
                pages.Add((page, html));
        }
        var all = Shops.CandidatesOn(names, pages);
        return shop == Shops.Booth ? await BoothAsync(who, all, adult, ct) : await CircleAsync(all, adult, ct);
    }

    private async Task<ShopAnswer> BoothAsync(ShopSeeker who, IReadOnlyList<ShopCandidate> all, bool adult, CancellationToken ct)
    {
        var handles = who.Accounts.Where(a => a.Source == Sources.X).Select(a => Handle(a.AccountId)).Where(h => h.Length >= 4).ToHashSet(StringComparer.Ordinal);
        var pixiv = who.Accounts.Where(a => a.Source == Sources.Pixiv).Select(a => a.AccountId).ToHashSet(StringComparer.Ordinal);
        var keys = who.Names.Select(CreatorSiteSearch.Key).Where(k => !IsCommon(k)).ToList();
        var near = all.Select(c => (Shop: c, IsHandle: handles.Contains(Handle(Shops.Find(c.Circle.Url)!.Value.Circle)), IsSame: c.AsCircle.Count > 0))
            .Where(c => c.IsHandle || c.IsSame || keys.Any(k => CreatorSiteSearch.Key(c.Shop.Circle.Name).Contains(k, StringComparison.Ordinal)))
            .OrderByDescending(c => c.IsHandle).ThenByDescending(c => c.IsSame).ThenByDescending(c => c.Shop.Circle.Count).Take(MostToOpen).ToList();
        List<ShopCircle> sure = [], same = [];
        var unsure = false;
        foreach (var (candidate, isHandle, isSame) in near)
        {
            var page = Shops.PagesOf(candidate.Circle.Url, adult)[0];
            if (await read(page, ct) is not { } html)
                return ShopAnswer.Of(ShopVerdict.Unread);
            var owner = PixivOwner().Matches(html).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            var links = XOwner().Matches(html).Select(m => Handle(m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
            if (owner.Overlaps(pixiv) || links.Overlaps(handles))
                sure.Add(candidate.Circle);
            else if (owner.Count > 0 && pixiv.Count > 0)
                continue; // 店の持ち主の pixiv が、この作者のものと違う
            else if (isHandle)
                sure.Add(candidate.Circle);
            else if (isSame && candidate.AsCircle.Any(k => !IsCommon(k)))
                same.Add(candidate.Circle);
            else
                unsure |= isSame;
        }
        return sure.Count > 0 ? new(ShopVerdict.Found, sure)
            : same.Count == 1 ? new(ShopVerdict.Found, same)
            : ShopAnswer.Of(same.Count > 1 || unsure ? ShopVerdict.Unsure : ShopVerdict.Nothing);
    }

    private async Task<ShopAnswer> CircleAsync(IReadOnlyList<ShopCandidate> all, bool adult, CancellationToken ct)
    {
        var both = all.Where(c => c.AsCircle.Any(k => c.AsPerson.Any(p => p != k))).ToList();
        if (both.Count == 1)
            return new(ShopVerdict.Found, [both[0].Circle]);
        var circles = all.Where(c => c.AsCircle.Any(k => !IsCommon(k))).ToList();
        var people = all.Except(circles).Where(c => c.AsPerson.Any(k => !IsCommon(k))).OrderByDescending(c => c.Circle.Count).ToList();
        if (circles.Count == 1 && (people.Count == 0 || circles[0].AsPerson.Count > 0 || !circles[0].HasPeople))
            return new(ShopVerdict.Found, [circles[0].Circle]);
        if (circles.Count > 0)
            return ShopAnswer.Of(ShopVerdict.Unsure);
        // 作家の名前だけが同じ: 出版社・合同誌のサークルのことがあるので、そのサークルの品のほとんどが、その人のものか見る
        var own = new List<ShopCircle>();
        foreach (var candidate in people.Take(MostToOpen))
        {
            var pages = new List<(ShopPage, string)>();
            foreach (var page in Shops.PagesOf(candidate.Circle.Url, adult))
            {
                if (await read(page, ct) is not { } html)
                    return ShopAnswer.Of(ShopVerdict.Unread);
                pages.Add((page, html));
            }
            if (Shops.ShareOf(candidate.AsPerson, pages) >= Mostly)
                own.Add(candidate.Circle);
        }
        return own.Count == 1 ? new(ShopVerdict.Found, own)
            : ShopAnswer.Of(all.Any(c => c.AsCircle.Count + c.AsPerson.Count > 0) ? ShopVerdict.Unsure : ShopVerdict.Nothing);
    }

    /// <summary>同じ名前の別の人がいそうな、短い名前か（英数字は 4 文字、かなは 3 文字、漢字の入ったものは 2 文字まで）。</summary>
    internal static bool IsCommon(string key) =>
        key.Length < (key.All(char.IsAscii) ? 5 : key.All(c => c is >= '\u3040' and <= '\u30FF') ? 4 : 3);

    private static string Handle(string text) => text.Trim().TrimStart('@').Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    [GeneratedRegex("href=\"https://www\\.pixiv\\.net/(?:[a-z]{2}/)?users/(\\d+)")]
    private static partial Regex PixivOwner();
    [GeneratedRegex("href=\"https://(?:www\\.)?(?:twitter|x)\\.com/(?!intent/|share|booth_pm|search|hashtag/)@?([A-Za-z0-9_]{1,15})[/?\"]")]
    private static partial Regex XOwner();
}
