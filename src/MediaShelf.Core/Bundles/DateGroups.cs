using System.Globalization;

namespace MediaShelf.Core.Bundles;

internal enum DateUnit
{
    Year,
    Month,
    Day,
}

/// <param name="Label">「2024年3月」「2024年のほか」「2019〜2022年」。</param>
internal sealed record DateGroup(string Label, IReadOnlyList<BundleItem> Items);

/// <summary>作品を日付で、ほどよい大きさに分ける。多ければ年 → 月 → 日と細かくし、少なすぎるものは年にまとめる。</summary>
internal static class DateGroups
{
    /// <param name="first">はじめに分ける単位。</param>
    /// <param name="last">most より多いときに、どこまで細かくしてよいか。</param>
    /// <param name="least">これより少ないものは、ほかとまとめる（1 ならまとめない）。</param>
    /// <returns>新しい順。年にまとめても少なかったものは、終わりの 1 つに入れる。</returns>
    public static IReadOnlyList<DateGroup> Split(IReadOnlyList<BundleItem> items, DateUnit first, DateUnit last, int most, int least)
    {
        var (found, rest) = (new List<DateGroup>(), new List<BundleItem>());
        foreach (var year in items.GroupBy(i => i.Date.Year).OrderByDescending(g => g.Key))
            Put([.. year], Text(year.Key, "年"), DateUnit.Year);
        if (rest.Count > 0)
        {
            var label = LabelOf(rest, found);
            if (found.FindIndex(g => g.Label == label) is >= 0 and var same)
                found[same] = found[same] with { Items = [.. found[same].Items, .. rest] };
            else
                found.Add(new(label, rest));
        }
        return found;

        void Put(List<BundleItem> part, string label, DateUnit unit)
        {
            if (unit >= first && (unit >= last || part.Count <= most))
            {
                if (part.Count < least)
                    rest.AddRange(part);
                else
                    found.Add(new(label, part));
                return;
            }
            var (small, before) = (new List<BundleItem>(), found.Count);
            foreach (var inner in part.GroupBy(i => unit == DateUnit.Year ? i.Date.Month : i.Date.Day).OrderByDescending(g => g.Key))
            {
                if (inner.Count() < least)
                    small.AddRange(inner);
                else
                    Put([.. inner], label + Text(inner.Key, unit == DateUnit.Year ? "月" : "日"), unit + 1);
            }
            if (small.Count >= least)
                found.Add(new(found.Count == before ? label : label + "のほか", small));
            else
                rest.AddRange(small);
        }
    }

    /// <summary>「2019〜2022年」（その間の年に、ほかのまとまりもあれば「2019〜2022年のほか」）。</summary>
    private static string LabelOf(List<BundleItem> rest, List<DateGroup> others)
    {
        var (from, to) = (rest.Min(i => i.Date.Year), rest.Max(i => i.Date.Year));
        return (from == to ? "" : Text(from, "〜")) + Text(to, "年") + (others.Any(g => g.Items.Any(i => i.Date.Year >= from && i.Date.Year <= to)) ? "のほか" : "");
    }

    private static string Text(int number, string unit) => number.ToString(CultureInfo.InvariantCulture) + unit;
}
