using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>絵の中の四角（点の数）。</summary>
public readonly record struct WordBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double MiddleY => Y + Height / 2;

    public WordBox With(WordBox other) => Of(Math.Min(X, other.X), Math.Min(Y, other.Y), Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));

    static WordBox Of(double left, double top, double right, double bottom) => new(left, top, right - left, bottom - top);
}

/// <summary>絵から読み取った語（日本語は 1 字ずつのことが多い）。</summary>
public readonly record struct TextWord(string Text, WordBox Box);

/// <summary>お品書きから読んだ品物。</summary>
/// <param name="Box">名前と値段の場所（絵の同じ所を見せて、確かめてもらう）。</param>
public sealed record ComikeMenuItem(string Name, int Price, WordBox Box);

/// <summary>
/// お品書きの読み取り（2026-12-27 ユーザー希望）：絵から読んだ語の場所から、値段と、その値段の付いた名前を組にする。
/// 名前は、同じ行の左 → 左のかたまり → すぐ上のかたまりの順に探す。読み違えることがあるので、買うものに入れる前に必ず確かめてもらう。
/// </summary>
public static partial class ComikeMenuText
{
    /// <summary>値段とみなす幅。印（¥・円）のない数は、50 円きざみのときだけ（年・サイズ・ページ数と間違えないため）。</summary>
    const int Least = 50, LeastBare = 100, Most = 100_000, BareStep = 50;

    /// <summary>行（読み取りの 1 行ごとの語）から、品物を上から順に。</summary>
    public static IReadOnlyList<ComikeMenuItem> Read(IEnumerable<IReadOnlyList<TextWord>> lines)
    {
        var pieces = lines.SelectMany(Pieces).ToList();
        var names = pieces.Where(p => PriceIn(p.Text) is null && IsName(p.Text)).ToList();
        var items = new List<ComikeMenuItem>();
        foreach (var piece in pieces)
        {
            if (PriceIn(piece.Text) is not var (before, price))
                continue;
            if (IsName(before))
                items.Add(new(Tidy(before), price, piece.Box));
            else if ((Left(names, piece) ?? Above(names, piece)) is { } name)
                items.Add(new(Tidy(name.Text), price, piece.Box.With(name.Box)));
        }
        return [.. items.DistinctBy(i => (i.Name, i.Price)).OrderBy(i => i.Box.Y).ThenBy(i => i.Box.X)];
    }

    /// <summary>買うものの 1 行の書き方（「新刊 500」。100 円より安いものは、値段と分かるように「しおり 50円」）。</summary>
    public static string Line(string name, int? price) => price is { } yen ? $"{name.Trim()} {yen.ToString(CultureInfo.InvariantCulture)}{(yen < LeastBare ? "円" : "")}" : name.Trim();

    /// <summary>1 行を、大きくあいた所で分ける（「新刊　　500円　　既刊　　700円」のような並び）。</summary>
    static IEnumerable<TextWord> Pieces(IReadOnlyList<TextWord> line)
    {
        var text = new StringBuilder();
        WordBox box = default;
        foreach (var word in line)
        {
            var gap = text.Length == 0 ? 0 : word.Box.X - box.Right;
            if (text.Length > 0 && gap > Math.Max(box.Height, word.Box.Height) * 1.6)
            {
                yield return new(text.ToString(), box);
                text.Clear();
            }
            if (text.Length > 0 && char.IsAscii(text[^1]) && char.IsAscii(word.Text[0]) && char.IsLetter(text[^1]) && char.IsLetter(word.Text[0]))
                text.Append(' '); // 日本語の字の間には、空きを入れない
            box = text.Length == 0 ? word.Box : box.With(word.Box);
            text.Append(word.Text);
        }
        if (text.Length > 0)
            yield return new(text.ToString(), box);
    }

    /// <summary>値段と、その前の文字（値段がなければ null）。</summary>
    internal static (string Before, int Price)? PriceIn(string text)
    {
        var line = Lookalike().Replace(text.Normalize(NormalizationForm.FormKC).Trim(), m => m.Value.Replace('I', '1').Replace('l', '1').Replace('|', '1').Replace('O', '0').Replace('o', '0'));
        if (Price().Match(line) is not { Success: true } m || !int.TryParse(Separator().Replace(m.Groups["price"].Value, ""), CultureInfo.InvariantCulture, out var price))
            return null;
        var marked = m.Groups["mark"].Success || m.Groups["yen"].Success;
        return price > Most || price < (marked ? Least : LeastBare) || !marked && price % BareStep != 0 ? null : (m.Groups["name"].Value, price);
    }

    /// <summary>名前になる文字か（記号や 1 字だけのもの、数だけのもの、「B5/28P」は違う）。</summary>
    static bool IsName(string text) => Spec().Replace(text.Normalize(NormalizationForm.FormKC), "").Count(char.IsLetter) >= 2;

    static string Tidy(string text) => Edges().Replace(text.Normalize(NormalizationForm.FormKC), "").Trim();

    static TextWord? Left(List<TextWord> names, TextWord price)
    {
        var near = names.Where(n => n.Box.Right <= price.Box.X + price.Box.Height && Math.Abs(n.Box.MiddleY - price.Box.MiddleY) < Math.Max(n.Box.Height, price.Box.Height) * 0.7).ToList();
        return near.Count == 0 ? null : near.MaxBy(n => n.Box.Right);
    }

    static TextWord? Above(List<TextWord> names, TextWord price)
    {
        var near = names.Where(n => n.Box.Bottom <= price.Box.Y + price.Box.Height * 0.4 && price.Box.Y - n.Box.Bottom < price.Box.Height * 4
            && n.Box.X < price.Box.Right && price.Box.X < n.Box.Right).ToList();
        return near.Count == 0 ? null : near.MaxBy(n => n.Box.Bottom);
    }

    /// <summary>
    /// 「新刊 ¥1,000」「1000円」「500yen」。読み取りは ¥ を \ や % や Y と、「,」を . や ′ と読むことがある。
    /// 「1′500」の 500 だけを値段と読まないよう、数と記号のすぐ後ろからは始めない。
    /// </summary>
    [GeneratedRegex(@"^(?<name>.*?)(?<mark>[¥\\%]|(?<![A-Za-z])Y(?=\s*[0-9]))?\s*(?<![0-9]|[0-9][^\s\w/・:|¥\\%])(?<price>[0-9]{1,3}(?:\s?[,.、'’′`´]\s?[0-9]{3})+|[0-9]{2,6})\s*(?<yen>円|yen|えん)?\s*[-ー~)）\]】」]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Price();

    /// <summary>「I,OOO」「5OO円」のように、1 や 0 を字と読んだ値段。</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:[0-9IlO|]{1,3}(?:[,.、'’′`´][0-9IlOo|]{3})+|[0-9][0-9IlOo|]+(?=\s*円))(?![A-Za-z0-9])")]
    private static partial Regex Lookalike();

    /// <summary>名前ではないもの：本の大きさ・ページ数・「各」など。</summary>
    [GeneratedRegex(@"(?<![A-Za-z])[AB][4-6](?![0-9])(?:判|サイズ)?|[0-9]+\s?(?:P|ページ|頁)(?![A-Za-z])|フルカラー|モノクロ|全年齢|頒布価格|頒布|価格|値段|各|税込", RegexOptions.IgnoreCase)]
    private static partial Regex Spec();

    [GeneratedRegex(@"[\s,.、'’′`´]")]
    private static partial Regex Separator();

    /// <summary>名前の前後の、点線・記号・かっこ。</summary>
    [GeneratedRegex(@"^[\s・●○◎■□◆◇★☆▶▼※:：.…_\-―ー~|/]+|[\s・:：.…_\-―~|/%(（\[【「]+$")]
    private static partial Regex Edges();
}
