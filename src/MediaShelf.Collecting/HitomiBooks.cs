namespace MediaShelf.Collecting;

/// <summary>手元の本を hitomi.la で探した結果の種類。</summary>
public enum HitomiBookFind
{
    /// <summary>見つからない。</summary>
    None,
    /// <summary>似た題名だけ。</summary>
    Similar,
    /// <summary>同じ題名が、別々の作者にある。</summary>
    Several,
    /// <summary>同じ題名の作者（かサークル）が 1 組（言語違いや載せ直しで何件あってもよい）。</summary>
    One,
}

/// <summary>見つけた作品 1 つ。</summary>
public sealed record HitomiBook(int Id, HitomiGallery Gallery, double Score);

/// <summary>探した結果（<paramref name="Found"/> は、同じ題名か似た題名。日本語版を先に）。</summary>
public sealed record HitomiBookChoice(HitomiBookFind Kind, IReadOnlyList<HitomiBook> Found);

/// <summary>
/// DLsite になかった同人誌・CG 集を、hitomi.la の題名の索引で探す（2027-01-01 ユーザー希望。docs/design/features/doujin-info.md）。
/// 使うのは作品の情報（作者・サークル・原作・キャラクター・タグ）だけで、絵は取らない。
/// </summary>
public static class HitomiBooks
{
    private const int Gram = 4, MostWords = 5, Enough = 5, MostBooks = 12, TooVague = 60;

    /// <summary>索引で引く言葉。索引には、空白で区切った言葉のほか、その中の 3〜4 文字がある。題名のあちこちから、重ならないように選ぶ。</summary>
    public static IReadOnlyList<string> Words(string title)
    {
        var parts = new List<string>();
        foreach (var part in Split(title.Normalize().ToLowerInvariant()))
            if (part.Length <= Gram || part.All(char.IsAscii))
                parts.Add(part);
            else
                for (var at = 0; at < part.Length; at += Gram)
                    parts.Add(part.Substring(Math.Min(at, part.Length - Gram), Gram));
        // 長い言葉ほどよく絞れる。「の」のような 1 文字は使わない
        return [.. parts.Where(p => p.Length > 1).Distinct().OrderByDescending(p => Math.Min(p.Length, Gram)).Take(MostWords)];
    }

    private static IEnumerable<string> Split(string text)
    {
        var from = -1;
        for (var i = 0; i <= text.Length; i++)
            if (i < text.Length && char.IsLetterOrDigit(text[i]))
                from = from < 0 ? i : from;
            else if (from >= 0)
            {
                yield return text[from..i];
                from = -1;
            }
    }

    /// <param name="gallery">作品の記録を読む（消えていれば null）。</param>
    public static async Task<HitomiBookChoice> FindAsync(string title, HitomiIndex index, Func<int, CancellationToken, Task<HitomiGallery?>> gallery, CancellationToken ct = default)
    {
        HashSet<int>? ids = null;
        foreach (var word in Words(title))
        {
            if (await index.FindAsync(word, ct) is not { } found)
                continue;
            // 区切り方の違いで引けない言葉もあるので、1 つもなくなる言葉は使わない（題名が同じかは、あとで見る）
            if ((ids is null ? found : ids.Intersect(found)).ToHashSet() is { Count: > 0 } left)
                ids = left;
            if (ids?.Count <= Enough)
                break;
        }
        var books = new List<HitomiBook>();
        foreach (var id in ids is { Count: <= TooVague } ? ids.OrderDescending().Take(MostBooks) : [])
            if (await gallery(id, ct) is { Title: { } name } read)
                books.Add(new(id, read, DlsiteLookup.Score(title, name)));
        return Choose(title, books);
    }

    /// <summary>
    /// 1 つに決めて入れてよいか。手元の作者が登録してあって hitomi.la のアカウントもあれば、同じ人のときだけ。なければ、題名が短くないとき。
    /// </summary>
    /// <param name="known">手元の名前の作者を登録から引いた、hitomi.la のアカウント。</param>
    public static bool IsSure(string title, HitomiBookChoice choice, IReadOnlyCollection<string> known) =>
        choice.Kind == HitomiBookFind.One && (known.Count > 0
            ? choice.Found.Any(f => (f.Gallery.Accounts ?? []).Any(a => known.Contains(a, StringComparer.OrdinalIgnoreCase)))
            : NewReleases.FoldTitle(title).Length >= DlsiteBooks.LongTitle);

    public static HitomiBookChoice Choose(string title, IReadOnlyList<HitomiBook> books)
    {
        var fold = NewReleases.FoldTitle(title);
        var sorted = books.OrderByDescending(b => b.Score).ThenByDescending(b => b.Gallery.Language == "japanese").ThenBy(b => b.Id).ToList();
        var same = sorted.Where(b => fold.Length > 0 && NewReleases.FoldTitle(b.Gallery.Title!) == fold).OrderByDescending(b => b.Gallery.Language == "japanese").ToList();
        if (same.Count == 0)
            return sorted.Where(b => b.Score >= DlsiteBooks.Similar).ToList() is { Count: > 0 } near ? new(HitomiBookFind.Similar, near) : new(HitomiBookFind.None, []);
        // 作者もサークルも書いていないものは、決め手にも妨げにもしない
        var people = same.Select(b => b.Gallery.Accounts ?? []).Where(a => a.Count > 0).ToList();
        return new(people.Count > 0 && people.Skip(1).Aggregate(people[0].AsEnumerable(), (a, b) => a.Intersect(b)).Any() ? HitomiBookFind.One : HitomiBookFind.Several, same);
    }
}
