namespace MediaShelf.Collecting;

/// <summary>
/// 机の座標が配られていない即売会の地図を、場所の番号から描く（2026-12-23 ユーザー決定「場所の番号から自動で描く」）。
/// ブロックごとに、机を 2 列の島に並べる。番号は左の列を上から下へ、右の列を下から上へ続ける。会場の中の本当の位置・向きとは違うので、
/// 画面には公式の配置図を開くボタンも出す。
/// </summary>
public static class EventMap
{
    private const double Depth = 20, Length = 40, Aisle = 66, Gap = 96, Edge = 60, LabelSize = 34;

    /// <summary>島を並べる全体の、横と縦の比の目安（画面の形に近づけて、全体を見渡せる大きさにする）。</summary>
    private const double Shape = 1.7;

    /// <summary>場所の分かるサークルがなければ null。</summary>
    public static ComikeMap? Of(IEnumerable<ComikeCircle> circles)
    {
        var blocks = circles.Select(c => ComikePlace.Parse(c.Place)).OfType<ComikePlace>()
            .GroupBy(p => p.Area + p.Block, StringComparer.Ordinal).Select(g => (Block: g.Key, Count: g.Max(p => p.Number)))
            .OrderBy(b => b.Block, StringComparer.Ordinal).ToList();
        if (blocks.Count == 0) return null;
        const double width = Depth * 2 + Aisle;
        var tall = blocks.Max(b => (b.Count + 1) / 2) * Length + Gap;
        var perRow = Math.Clamp((int)Math.Ceiling(Math.Sqrt(blocks.Count * Shape * tall / width)), 1, blocks.Count);
        var desks = new List<ComikeDesk>();
        var labels = new List<ComikeMapLabel>();
        var y = Edge;
        foreach (var row in blocks.Chunk(perRow))
        {
            var half = row.Max(b => (b.Count + 1) / 2);
            for (var i = 0; i < row.Length; i++)
            {
                var (block, count) = row[i];
                var x = Edge + i * width;
                var left = (count + 1) / 2;
                labels.Add(new(new(x + Depth, y + LabelSize * 0.6), block.Length > 2 ? LabelSize * 1.6 / block.Length : LabelSize, block));
                var top = y + LabelSize * 1.5;
                for (var n = 1; n <= count; n++)
                {
                    var isLeft = n <= left;
                    var at = isLeft ? n - 1 : count - n;
                    desks.Add(new(new(x + (isLeft ? 0 : Depth), top + at * Length, Depth, Length), block, n, Stacked: true, Reversed: !isLeft, Wall: false, ""));
                }
            }
            y += half * Length + Gap;
        }
        return new(new(0, 0, Edge * 2 + perRow * width - Aisle, y - Gap + LabelSize * 1.5 + Edge), Depth, desks, labels, [], [], [], []) { HasArea = true };
    }
}
