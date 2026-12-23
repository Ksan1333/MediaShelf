using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>生成結果の並べ替えとグループ（2026-12-23。前は新しい順・日ごとだけだった）。</summary>
internal static class ResultOrder
{
    public static readonly GalleryChoice[] Sorts =
        [new("date", "日付", Down: true), new("rating", "評価（★）", Down: true), new("model", "モデル"), new("pixels", "画像の大きさ", Down: true), new("kind", "種類（生成・参考画像・動画）")];

    public static readonly GalleryChoice[] Groups =
    [
        new("none", "なし（グループに分けない）"), new("year", "日時（年ごと）"), new("month", "日時（月ごと）"), new("day", "日時（日ごと）"),
        new("rating", "評価（★）"), new("model", "モデル"), new("kind", "種類（生成・参考画像・動画）"),
    ];

    /// <summary>並べ替える。同じ値のものは、新しい順のまま。</summary>
    public static List<ResultItem> Sort(IReadOnlyList<ResultItem> items, string sort, bool descending)
    {
        IEnumerable<ResultItem> By<T>(Func<ResultItem, T> key, IComparer<T>? comparer = null) => descending ? items.OrderByDescending(key, comparer) : items.OrderBy(key, comparer);
        return
        [
            .. sort switch
            {
                "rating" => By(i => i.Rating),
                "model" => By(i => i.ModelName, StringComparer.CurrentCultureIgnoreCase),
                "pixels" => By(i => (long)i.Width * i.Height),
                "kind" => By(KindOrder),
                _ => By(i => i.At),
            },
        ];
    }

    /// <summary>見出しごとにまとめる。中の順は変えない。見出しは、日時と★は新しい・高いほうから（それで並べ替えているときは、その向き）。</summary>
    public static List<(string? Heading, List<ResultItem> Items)> Split(IReadOnlyList<ResultItem> items, string group, string sort, bool descending)
    {
        if (group == "none" || items.Count == 0)
            return items.Count == 0 ? [] : [(null, [.. items])];
        var groups = items.GroupBy(i => KeyOf(i, group));
        var up = group switch
        {
            "rating" => sort == "rating" && !descending,
            "model" => sort != "model" || !descending,
            "kind" => sort != "kind" || !descending,
            _ => sort == "date" && !descending,
        };
        var ordered = up ? groups.OrderBy(g => g.Key.Order).ThenBy(g => g.Key.Heading, StringComparer.CurrentCultureIgnoreCase)
            : groups.OrderByDescending(g => g.Key.Order).ThenByDescending(g => g.Key.Heading, StringComparer.CurrentCultureIgnoreCase);
        return [.. ordered.Select(g => ((string?)g.Key.Heading, g.ToList()))];
    }

    private static (int Order, string Heading) KeyOf(ResultItem item, string group) => group switch
    {
        "year" => (item.Day.Year, $"{item.Day.Year}年"),
        "month" => (item.Day.Year * 12 + item.Day.Month, $"{item.Day.Year}年{item.Day.Month}月"),
        "rating" => (item.Rating, item.Rating == 0 ? "★なし" : item.Stars),
        "model" => (0, item.ModelName),
        "kind" => (KindOrder(item), item.KindText),
        _ => (item.Day.DayNumber, ResultItem.DayText(item.Day)),
    };

    private static int KindOrder(ResultItem item) => item.Image is not null ? 0 : item.Ref is not null ? 1 : 2;
}
