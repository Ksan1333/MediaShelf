using System.Windows;

namespace MediaShelf.App.Create;

/// <summary>並べる点（Layer は流れの順。いちばん大きい Layer の 1 つが「生成結果」）。</summary>
internal sealed record FlowSpot(string Id, int Layer);

/// <summary>決めた置き場所。</summary>
/// <param name="IsWide">左から右へ流すか（そうでなければ上から下へ）。</param>
/// <param name="Groups">流れの順の段（最後が「生成結果」）。</param>
/// <param name="IsSplit">入りきらず、1 つの Layer を 2 段以上に分けたか。</param>
internal sealed record FlowPlan(IReadOnlyDictionary<string, Point> Centers, double Height, bool IsWide, IReadOnlyList<List<string>> Groups, bool IsSplit);

/// <summary>
/// 生成の画面の点の置き場所を、画面の大きさから決める（2027-01-02 ユーザー「そうすればどんな画面サイズでも違和感なく要素を描ける気がする」）。
/// 横に広ければ左から右へ、そうでなければ上から下へ流す。入りきらない段は、互い違いの 2 段・3 段に分ける。重ならず、幅からはみ出さない。
/// </summary>
internal static class FlowLayout
{
    /// <summary>点 1 つの場所（丸と、下の名前・今の値）。</summary>
    public static readonly Size Spot = new(140, 128);
    /// <summary>「生成結果」の場所。</summary>
    public static readonly Size Goal = new(232, 264);

    private const double Edge = 12;

    public static FlowPlan Place(IReadOnlyList<FlowSpot> spots, double width, double height)
    {
        var layers = spots.GroupBy(s => s.Layer).OrderBy(g => g.Key).Select(g => g.Select(s => s.Id).ToList()).ToList();
        if (layers.Count == 0)
            return new FlowPlan(new Dictionary<string, Point>(), 0, true, [], false);
        return Wide(layers, width, Math.Max(height, Goal.Height + Edge * 2)) ?? Tall(layers, width, height);
    }

    private static FlowPlan? Wide(List<List<string>> layers, double width, double height)
    {
        var fits = Math.Max(1, (int)((height - Edge * 2) / Spot.Height));
        var columns = layers.SkipLast(1).SelectMany(l => Split(l, fits)).ToList();
        var spare = width - Edge * 2 - columns.Count * Spot.Width - Goal.Width;
        if (spare < columns.Count * 24)
            return null;
        var centers = new Dictionary<string, Point>();
        var gap = Math.Min(spare / columns.Count, 150);
        var x = Edge + (spare - gap * columns.Count) / 2;
        for (var c = 0; c < columns.Count; c++)
        {
            var column = columns[c];
            var step = (height - Edge * 2) / column.Count;
            var lean = Math.Min(gap / 4, Edge); // きっちり並べず、少しずつずらして浮いて見せる
            for (var i = 0; i < column.Count; i++)
                centers[column[i]] = new Point(x + Spot.Width / 2 + (column.Count == 1 ? 0 : (i + c) % 2 == 0 ? -lean : lean), Edge + step * (i + 0.5));
            x += Spot.Width + gap;
        }
        centers[layers[^1][0]] = new Point(x + Goal.Width / 2, height / 2);
        return new FlowPlan(centers, height, true, [.. columns, layers[^1]], columns.Count >= layers.Count);
    }

    private static FlowPlan Tall(List<List<string>> layers, double width, double height)
    {
        var fits = Math.Max(1, (int)((width - Edge * 2) / Spot.Width));
        var rows = layers.SkipLast(1).SelectMany(l => Split(l, fits)).ToList();
        var least = Edge * 2 + rows.Count * (Spot.Height + 16) + Goal.Height;
        var total = Math.Max(height, least);
        var gap = 16 + Math.Min((total - least) / Math.Max(1, rows.Count), 60);
        var y = Edge + (total - least - (gap - 16) * rows.Count) / 2;
        var centers = new Dictionary<string, Point>();
        foreach (var row in rows)
        {
            var step = (width - Edge * 2) / row.Count;
            for (var i = 0; i < row.Count; i++)
                centers[row[i]] = new Point(Edge + step * (i + 0.5), y + Spot.Height / 2 + (row.Count == 1 ? 0 : (i % 2 == 0 ? -1 : 1) * Math.Min(gap / 4, 12)));
            y += Spot.Height + gap;
        }
        centers[layers[^1][0]] = new Point(width / 2, y + Goal.Height / 2);
        return new FlowPlan(centers, total, false, [.. rows, layers[^1]], rows.Count >= layers.Count);
    }

    /// <summary>1 段に入る数で分ける（4＋1 でなく 3＋2 のように、そろえる）。</summary>
    private static IEnumerable<List<string>> Split(List<string> ids, int fits)
    {
        var rows = (ids.Count + fits - 1) / fits;
        for (int r = 0, at = 0; r < rows; r++)
        {
            var take = (ids.Count - at + rows - r - 1) / (rows - r);
            yield return ids.GetRange(at, take);
            at += take;
        }
    }
}
