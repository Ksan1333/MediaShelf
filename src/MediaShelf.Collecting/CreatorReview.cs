using System.Text;

namespace MediaShelf.Collecting;

/// <summary>作者の一覧の並べ方。</summary>
public enum CreatorSort
{
    /// <summary>名前順（お気に入りが先）。</summary>
    Name,
    /// <summary>登録が新しい順。</summary>
    Newest,
    /// <summary>保存した作品が多い順。</summary>
    MostSaved,
    /// <summary>最近保存した順（まだ保存していない作者は後ろ）。</summary>
    RecentlySaved,
}

/// <summary>作者の一覧の絞り込み（確かめる作業のためのもの）。</summary>
public enum CreatorReviewFilter
{
    All,
    /// <summary>アイコンが取れていない作者。</summary>
    NoAvatar,
    /// <summary>アカウントが1つ以下の作者。</summary>
    FewAccounts,
    /// <summary>名前やアカウント名が似ていて、同じ人かもしれない作者。</summary>
    MaybeSame,
}

/// <summary>
/// 作者が増えたときに確かめやすくするための並べ替えと、直したほうがよさそうな作者（同じ人かもしれない作者など）の判定。
/// </summary>
public static class CreatorReview
{
    public static IEnumerable<CreatorSummary> Sort(IEnumerable<CreatorSummary> creators, CreatorSort sort) => sort switch
    {
        CreatorSort.Newest => creators.OrderByDescending(c => c.CreatedAt ?? c.UpdatedAt).ThenByDescending(c => c.Id),
        CreatorSort.MostSaved => creators.OrderByDescending(c => c.SavedCount).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase),
        CreatorSort.RecentlySaved => creators.OrderBy(c => c.LastSavedAt is null).ThenByDescending(c => c.LastSavedAt)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase),
        _ => creators.OrderByDescending(c => c.Favorite).ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Id),
    };

    /// <summary>
    /// 同じ人かもしれない作者の組。名前（かっこ・@ の前）を全角半角・大文字小文字・記号をそろえて比べ、同じか一方が他方を含む（短いほうが4文字以上）とき、
    /// またはアカウント名（X の ID・FANBOX のサブドメインなど、4文字以上）が同じとき、プロフィールに相手のアカウントが載っているときに同じ組にする。
    /// 返すのは作者の ID から組の番号（組の中で一番小さい ID）への対応で、組にならない作者は入らない。
    /// </summary>
    public static Dictionary<long, long> SameGroups(IReadOnlyList<CreatorSummary> creators)
    {
        var parent = creators.ToDictionary(c => c.Id, c => c.Id);
        long Find(long x) { while (parent[x] != x) x = parent[x] = parent[parent[x]]; return x; }
        void Union(long a, long b) { var (ra, rb) = (Find(a), Find(b)); if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb); }

        var names = creators.Select(c => (c.Id, Key: Normalize(BaseName(c.Name)))).Where(t => t.Key.Length >= 2).ToList();
        for (var i = 0; i < names.Count; i++)
            for (var j = i + 1; j < names.Count; j++)
            {
                var (a, b) = (names[i].Key, names[j].Key);
                if (a == b || (Math.Min(a.Length, b.Length) >= 4 && (a.Contains(b) || b.Contains(a)))) Union(names[i].Id, names[j].Id);
            }
        var handles = new Dictionary<string, long>();
        foreach (var c in creators)
            foreach (var h in c.Accounts.Select(Handle).OfType<string>().Distinct())
            {
                if (handles.TryGetValue(h, out var other)) { if (other != c.Id) Union(other, c.Id); }
                else handles[h] = c.Id;
            }

        foreach (var c in creators)
            foreach (var other in c.Elsewhere)
                if (parent.ContainsKey(other.OwnerId)) Union(c.Id, other.OwnerId);

        var groups = creators.GroupBy(c => Find(c.Id)).Where(g => g.Count() > 1);
        return groups.SelectMany(g => g.Select(c => (c.Id, Group: g.Key))).ToDictionary(t => t.Id, t => t.Group);
    }

    /// <summary>名前のかっこ（サークル名など）と @ 以降（イベントの告知など）を除いたもの。</summary>
    static string BaseName(string name)
    {
        var i = name.IndexOfAny(['(', '（', '@', '＠', '[', '【']);
        var head = (i > 0 ? name[..i] : name).Trim();
        return head.Length > 0 ? head : name;
    }

    /// <summary>全角半角・大文字小文字をそろえ、文字と数字だけにする。</summary>
    public static string Normalize(string text)
    {
        var s = text.Nfkc().ToLowerInvariant();
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    /// <summary>アカウントの名前らしい部分（X の ID・FANBOX や Fantia のサブドメインなど）。数字だけの ID や短いものは比べない。</summary>
    static string? Handle(AccountRef a)
    {
        string? raw = a.Source switch
        {
            Sources.X or Sources.Booth => a.AccountId,
            Sources.Web when Uri.TryCreate(a.Url, UriKind.Absolute, out var u) =>
                u.Host.EndsWith(".fanbox.cc", StringComparison.OrdinalIgnoreCase) ? u.Host[..^".fanbox.cc".Length]
                : u.Host.Contains("skeb.jp", StringComparison.OrdinalIgnoreCase) || u.Host.Contains("lit.link", StringComparison.OrdinalIgnoreCase)
                    ? u.AbsolutePath.Trim('/').TrimStart('@') : null,
            _ => null,
        };
        if (raw is null) return null;
        var key = Normalize(raw.Replace("www.", ""));
        return key.Length >= 4 && !key.All(char.IsDigit) ? key : null;
    }
}
