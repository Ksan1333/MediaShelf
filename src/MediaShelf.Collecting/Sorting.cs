namespace MediaShelf.Collecting;

/// <summary>取り込んだ候補のローカル並べ替え。欠損値はどの並び順でも末尾（0扱いしない）。</summary>
public static class Sorting
{
    public static IReadOnlyList<(SortKey Key, string Label)> OptionsFor(string source) => source switch
    {
        Sources.Hitomi =>
        [
            (SortKey.Newest, "サイト追加日時が新しい順"),
            (SortKey.Title, "タイトル順"),
            (SortKey.Pages, "ページ数が多い順"),
        ],
        _ =>
        [
            (SortKey.Newest, "新しい順（取込分）"),
            (SortKey.MostViewed, "閲覧数順（取込分）"),
            (SortKey.TopRated, "評価順（取込分）"),
            (SortKey.Longest, "長い順（取込分）"),
            (SortKey.Random, "ランダム"),
            (SortKey.OriginalRank, "公式の取得時順位"),
        ],
    };

    public static List<Item> Apply(IEnumerable<Item> items, SortKey key, int seed)
    {
        var list = items as List<Item> ?? items.ToList();
        IOrderedEnumerable<Item> ordered = key switch
        {
            SortKey.Newest => Desc(list, i => i.AddedAt),
            SortKey.MostViewed => Desc(list, i => i.Views),
            SortKey.TopRated => Desc(list, i => i.Rating),
            SortKey.Longest => Desc(list, i => i.DurationSeconds),
            SortKey.Pages => Desc(list, i => i.Pages),
            SortKey.OriginalRank => list.OrderBy(i => i.OriginalRank.HasValue ? 0 : 1).ThenBy(i => i.OriginalRank),
            SortKey.Title => list.OrderBy(i => i.Title is null ? 1 : 0).ThenBy(i => i.Title, StringComparer.CurrentCulture),
            SortKey.Random => list.OrderBy(i => Mix(seed, i)),
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
        // 同順位は「アプリが新しく知った順」→ID で固定する
        return ordered.ThenByDescending(i => i.DiscoveredAt).ThenBy(i => i.ExternalId, StringComparer.Ordinal).ToList();
    }

    static IOrderedEnumerable<Item> Desc<T>(List<Item> list, Func<Item, T?> key) where T : struct =>
        list.OrderBy(i => key(i).HasValue ? 0 : 1).ThenByDescending(key);

    /// <summary>シードとIDから決まる擬似乱数（同じシードなら毎回同じ順）。</summary>
    static ulong Mix(int seed, Item item)
    {
        ulong h = 14695981039346656037UL ^ (uint)seed;
        foreach (var ch in item.Source + "\0" + item.ExternalId)
        {
            h ^= ch;
            h *= 1099511628211UL;
        }
        h ^= h >> 33;
        h *= 0xff51afd7ed558ccdUL;
        return h ^ (h >> 33);
    }
}
