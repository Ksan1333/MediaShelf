using System.Windows;

namespace MediaShelf.App.Collect;

/// <summary>
/// 形の違う絵を、行ごとに高さをそろえて幅いっぱいに並べる（2026-12-18 ユーザー「hitomi.laは…サムネの形に合わせて柔軟に並べてほしい」）。
/// 並びの順は変えない（左から右、上から下）。
/// </summary>
internal static class SiteRows
{
    /// <summary>行の絵の高さの目安と、引き伸ばすときの上限。</summary>
    private const double RowHeight = 262, MostHeight = 330;

    /// <summary>形がまだ分からない絵（縦長の表紙とみる）。</summary>
    private const double Unknown = 0.71;

    /// <summary>極端に細長い絵は、題名が読めて 1 枚で行を埋めない幅にする（はみ出す分は切る）。</summary>
    private const double Narrowest = 0.56, Widest = 2.2;

    /// <param name="aspects">絵の幅 ÷ 高さ（分からなければ null）。</param>
    /// <param name="caption">絵の下の字の高さ。</param>
    /// <returns>字も含めた場所。</returns>
    public static List<Rect> Place(IReadOnlyList<double?> aspects, double width, double gap, double caption)
    {
        var places = new List<Rect>(aspects.Count);
        double top = 0;
        for (var first = 0; first < aspects.Count;)
        {
            double sum = 0;
            var count = 0;
            var height = double.PositiveInfinity;
            while (first + count < aspects.Count)
            {
                var wider = sum + Shape(aspects[first + count]);
                var lower = (width - gap * count) / wider;
                // 足すと目安から遠くなるなら、ここまでで 1 行
                if (count > 0 && lower < RowHeight && height <= MostHeight && height - RowHeight < RowHeight - lower)
                    break;
                (sum, height) = (wider, lower);
                count++;
                if (height <= RowHeight)
                    break;
            }
            // 最後の行は、幅いっぱいに引き伸ばさない
            var full = height <= MostHeight;
            height = Math.Max(1, Math.Round(full ? height : RowHeight));
            double left = 0;
            for (var i = first; i < first + count; i++)
            {
                var last = full && i == first + count - 1;
                var tile = Math.Max(1, last ? width - left : Math.Round(Shape(aspects[i]) * height));
                places.Add(new Rect(left, top, tile, height + caption));
                left += tile + gap;
            }
            top += height + caption + gap;
            first += count;
        }
        return places;
    }

    private static double Shape(double? aspect) =>
        Math.Clamp(aspect is > 0 and < double.PositiveInfinity ? aspect.Value : Unknown, Narrowest, Widest);
}
