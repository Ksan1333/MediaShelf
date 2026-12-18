using System.Text.RegularExpressions;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// 名前の形（ADR 0021。2026-12-18 ユーザー希望「メディアを自分で分類しなくても自動で分類とかできるもんなのかね？このフォルダ！って登録してあとは自動で分類みたいな」）。
/// 同じ種類（開き方）のメディアが 2 つ以上あるとき（例: 漫画と同人誌、AV とアニメ）、足したフォルダーをどちらに入れるかを、
/// 今それぞれのメディアに入っている作品の名前の形にいちばん似ているほうで決める。決めきれなければ null（利用者に聞く）。
/// 名前の形は、同人誌のサークル・イベント・販売サイトの番号、品番、話数、巻数、先頭の括弧、末尾の番号、どれもない、の 7 つ。
/// 2026-12-18 に実データで、今あるフォルダーを 1 つずつ「新しく足したもの」として当てさせると、同人誌 58/60・アニメ 44/52 が正しく、残りは決めきれない（間違いは 0）。
/// 名前に手がかりのないもの同士（漫画とタイトルだけの同人誌）は決めきれない。
/// </summary>
public static class NameSignature
{
    private static readonly Regex[] Features =
    [
        // 同人誌: イベント「(C105)」、サークル「[サークル (作者)]」、販売サイトの番号
        new(@"\(C\d{2,3}\)|\((コミティア|COMITIA|COMIC1|例大祭|紅楼夢|サンクリ|コミトレ)|\[[^\]]+\([^)]+\)\]|(RJ|BJ|VJ)\d{6,8}|d_\d{5,7}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // 品番「ABC-123」・FC2
        new(@"(?<![A-Za-z])[A-Za-z]{2,6}-\d{3,5}(?!\d)|fc2", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // 話数
        new(@"第\s*\d+\s*話|#\s*\d+|\bep\.?\s*\d|\bova\b|アニメ|animation", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // 巻数
        new(@"第?\s*\d+\s*巻|\bvol\.?\s*\d+|[上中下]巻", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // 先頭の括弧
        new(@"^\s*[\[【(（]", RegexOptions.CultureInvariant),
        // 末尾の番号
        new(@"\d+\s*$", RegexOptions.CultureInvariant),
    ];

    private static readonly Regex Extension = new(@"\.[A-Za-z0-9]{1,5}$", RegexOptions.CultureInvariant);

    /// <summary>形の数（<see cref="Features"/> と「どれもない」）。</summary>
    public static int Length => Features.Length + 1;

    /// <summary>1 つの名前の形（当てはまる形が 1、ほかは 0。拡張子は見ない）。</summary>
    public static double[] Of(string name)
    {
        var text = Extension.Replace(name, "");
        var vector = new double[Length];
        var any = false;
        for (var i = 0; i < Features.Length; i++)
        {
            if (Features[i].IsMatch(text))
            {
                vector[i] = 1;
                any = true;
            }
        }
        vector[^1] = any ? 0 : 1;
        return vector;
    }

    /// <summary>名前の集まりの形（それぞれの形の割合）。名前がなければ null。</summary>
    public static double[]? Profile(IEnumerable<string> names)
    {
        var sum = new double[Length];
        var count = 0;
        foreach (var name in names)
        {
            var vector = Of(name);
            for (var i = 0; i < Length; i++)
                sum[i] += vector[i];
            count++;
        }
        if (count == 0)
            return null;
        for (var i = 0; i < Length; i++)
            sum[i] /= count;
        return sum;
    }

    /// <summary>2 つの形の違い（割合の差の合計。0 なら同じ、最大 2 より少し大きい）。</summary>
    public static double Distance(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        var total = 0.0;
        for (var i = 0; i < Length; i++)
            total += Math.Abs(a[i] - b[i]);
        return total;
    }

    /// <summary>いちばん近いものと 2 番目の差がこれより小さければ、決めきれない（実データで、間違いが 0 になる幅）。</summary>
    public const double Margin = 0.3;

    /// <summary>
    /// folder にいちばん近い候補（2 番目との差が <see cref="Margin"/> 以上のときだけ。候補が 1 つならそれ）。決めきれなければ null。
    /// </summary>
    public static T? Closest<T>(IReadOnlyList<double> folder, IReadOnlyList<(T Item, double[] Profile)> candidates) where T : class
    {
        if (candidates.Count == 0)
            return null;
        if (candidates.Count == 1)
            return candidates[0].Item;
        var ranked = candidates.Select(c => (c.Item, Distance: Distance(folder, c.Profile))).OrderBy(c => c.Distance).ToList();
        return ranked[1].Distance - ranked[0].Distance >= Margin ? ranked[0].Item : null;
    }
}
