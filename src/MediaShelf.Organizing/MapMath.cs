namespace MediaShelf.Organizing;

/// <summary>地図の上の 1 点（Web メルカトル。左上が 0,0、右下が 1,1）。</summary>
public readonly record struct MapPoint(double X, double Y);

/// <summary>近い写真のまとまり。Items は、渡した点の番号。</summary>
public sealed record MapCluster(double X, double Y, IReadOnlyList<int> Items);

/// <summary>写真の地図の計算（緯度経度・拡大率・近い写真をまとめる）。</summary>
public static class MapMath
{
    public const int TileSize = 256;
    public const int MinZoom = 2, MaxZoom = 18;

    /// <summary>この近さ（画面の上の長さ）の写真は 1 つの丸にする。</summary>
    internal const double Cell = 72, Near = 46;

    /// <summary>メルカトルで描ける、いちばん北と南。</summary>
    private const double MaxLatitude = 85.0511;

    public static double WorldSize(int zoom) => TileSize * Math.Pow(2, zoom);

    public static MapPoint ToMap(double latitude, double longitude)
    {
        var sin = Math.Sin(Math.Clamp(latitude, -MaxLatitude, MaxLatitude) * Math.PI / 180);
        return new(Math.Clamp((longitude + 180) / 360, 0, 1), Math.Clamp(0.5 - Math.Log((1 + sin) / (1 - sin)) / (4 * Math.PI), 0, 1));
    }

    /// <summary>どの点も入る、いちばん大きい拡大率と真ん中。点がなければ日本のあたり。</summary>
    public static (MapPoint Center, int Zoom) Fit(IReadOnlyCollection<MapPoint> points, double width, double height)
    {
        if (points.Count == 0)
            return (ToMap(37, 138), 5);
        var (left, right) = (points.Min(p => p.X), points.Max(p => p.X));
        var (top, bottom) = (points.Min(p => p.Y), points.Max(p => p.Y));
        const double margin = 60; // 端の丸が切れないように
        var zoom = 15; // 1 か所だけでも、まわりが分かる近さまで
        while (zoom > MinZoom && ((right - left) * WorldSize(zoom) > Math.Max(width - margin * 2, 1) || (bottom - top) * WorldSize(zoom) > Math.Max(height - margin * 2, 1)))
            zoom--;
        return (new((left + right) / 2, (top + bottom) / 2), zoom);
    }

    /// <summary>
    /// 近い写真をまとめる（多い順）。升目で分けたあと、升目の境で分かれた近い丸どうしをつなぐ。
    /// 升目は地図に付いているので、地図を動かしてもまとまりは変わらない。
    /// </summary>
    public static IReadOnlyList<MapCluster> Cluster(IReadOnlyList<MapPoint> points, int zoom)
    {
        var world = WorldSize(zoom);
        var cells = new Dictionary<(int, int), List<int>>();
        for (var i = 0; i < points.Count; i++)
        {
            var key = ((int)(points[i].X * world / Cell), (int)(points[i].Y * world / Cell));
            if (!cells.TryGetValue(key, out var items))
                cells[key] = items = [];
            items.Add(i);
        }
        var clusters = new List<Draft>();
        var byCell = new Dictionary<(int, int), List<Draft>>();
        foreach (var (_, items) in cells.OrderByDescending(c => c.Value.Count).ThenBy(c => c.Key))
        {
            var (x, y) = (items.Average(i => points[i].X) * world, items.Average(i => points[i].Y) * world);
            var (cx, cy) = ((int)(x / Cell), (int)(y / Cell));
            var near = Around(cx, cy).SelectMany(k => byCell.GetValueOrDefault(k) ?? []).FirstOrDefault(d => Math.Abs(d.X - x) < Near && Math.Abs(d.Y - y) < Near);
            if (near is not null)
            {
                near.Items.AddRange(items); // 場所は多いほうのまま
                continue;
            }
            var draft = new Draft(x, y, [.. items]);
            clusters.Add(draft);
            if (!byCell.TryGetValue((cx, cy), out var list))
                byCell[(cx, cy)] = list = [];
            list.Add(draft);
        }
        return [.. clusters.OrderByDescending(d => d.Items.Count).Select(d => new MapCluster(d.X / world, d.Y / world, d.Items))];
    }

    private static IEnumerable<(int, int)> Around(int x, int y)
    {
        for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
                yield return (x + dx, y + dy);
    }

    private sealed record Draft(double X, double Y, List<int> Items);
}
