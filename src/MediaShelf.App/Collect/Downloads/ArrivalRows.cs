namespace MediaShelf.App.Collect.Downloads;

/// <summary>絵の段（<see cref="First"/> 番目から <see cref="Count"/> 枚を、<see cref="Height"/> の高さで並べる）。</summary>
internal readonly record struct ArrivalRow(int First, int Count, double Height);

/// <summary>
/// 絵の形のまま、どの段も幅いっぱいになるように区切る（2026-12-16。ダウンロードの画面の絵の壁）。段の高さが目安に近くなる区切りを選ぶ。
/// 最後の段は、幅いっぱいに広げると大きくなりすぎるときは、目安の高さのまま左に寄せる。
/// </summary>
internal static class ArrivalRows
{
    /// <summary>絵と絵の間。</summary>
    public const double Gap = 12;

    /// <summary>極端に細長い絵は、この形までにする（はみ出す分は切って見せる）。</summary>
    private const double Narrowest = 0.5, Widest = 2.6;

    /// <summary>最後の段を広げてよい高さ（目安の何倍まで）。</summary>
    private const double LastStretch = 1.2;

    /// <summary>並べるときの形（横 ÷ 縦）。</summary>
    public static double Shape(double ratio) => double.IsFinite(ratio) && ratio > 0 ? Math.Clamp(ratio, Narrowest, Widest) : 1;

    /// <param name="ratios">絵の形（横 ÷ 縦。<see cref="Shape"/> を通したもの）。</param>
    /// <param name="target">段の高さの目安。</param>
    public static List<ArrivalRow> Break(IReadOnlyList<double> ratios, double width, double target)
    {
        var count = ratios.Count;
        var rows = new List<ArrivalRow>();
        if (count == 0 || width <= 0 || target <= 0)
            return rows;
        // best[n] = 先頭の n 枚を並べたときの、目安とのずれの合計がいちばん小さい区切り（最後の段の始まりと高さ）
        var best = new (double Cost, int First, double Height)[count + 1];
        for (var end = 1; end <= count; end++)
        {
            best[end] = (double.MaxValue, end - 1, target);
            var shapes = 0.0;
            for (var first = end - 1; first >= 0; first--)
            {
                shapes += ratios[first];
                var height = (width - Gap * (end - first - 1)) / shapes;
                if (first < end - 1 && height < target * 0.55)
                    break; // これより多く入れても小さくなるだけ
                var off = (height - target) / target;
                var cost = off * off;
                if (end == count && height > target * LastStretch)
                {
                    // 余りは右に空ける。空きが少ないほうがよい
                    height = target;
                    var empty = 1 - (shapes * target + Gap * (end - first - 1)) / width;
                    cost = 0.02 + 0.06 * empty * empty;
                }
                cost += best[first].Cost;
                if (cost < best[end].Cost)
                    best[end] = (cost, first, height);
            }
        }
        for (var end = count; end > 0; end = best[end].First)
            rows.Add(new ArrivalRow(best[end].First, end - best[end].First, best[end].Height));
        rows.Reverse();
        return rows;
    }

    /// <summary>段の絵の、左の端と幅（画素にそろえる。幅いっぱいの段では、右の端が width になる）。</summary>
    public static (double Left, double Width)[] Place(IReadOnlyList<double> ratios, ArrivalRow row, double width)
    {
        var places = new (double, double)[row.Count];
        double at = 0;
        for (var i = 0; i < row.Count; i++)
        {
            var left = Math.Round(at);
            at += ratios[row.First + i] * row.Height;
            var right = Math.Min(Math.Round(at), width);
            places[i] = (left, Math.Max(1, right - left));
            at += Gap;
        }
        return places;
    }
}
