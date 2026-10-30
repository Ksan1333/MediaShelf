using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Core.Catalog;

/// <summary>
/// フォルダーの形式（v0.44.0。2026-10-30 ユーザー決定: フォルダーに「形式」を選ぶ。用意した形式のほかに、名前の型を書いて自分で作れる）。
/// 形式のフォルダー（受け継ぐ）の中では、名前の型に合うファイルを「番号を除いた名前」ごとに束ねて 1 作品にし、
/// 下にフォルダーを持たないフォルダー（投稿ごとのフォルダー）は 1 作品にする。Templates は名前の型（拡張子を除いた名前に当てる）。
/// </summary>
public sealed record FolderFormat(string Id, string Name, IReadOnlyList<string> Templates)
{
    /// <summary>アプリに用意した形式か（消せない）。</summary>
    public bool IsBuiltIn => FolderFormats.BuiltIn.Any(f => f.Id == Id);
}

/// <summary>名前の型に合ったファイル名の読み取り結果。Key は番号を除いた名前（束の名前）。</summary>
public sealed record FormatMatch(string Key, string? Title, string? Date, int? Number);

public static partial class FolderFormats
{
    /// <summary>形式を付けない（親の形式を受け継がず、ふだんの判定にする）ときの値。</summary>
    public const string NoneId = "none";

    public const string FanPostsId = "fan";

    public const string DateToken = "{日付}";
    public const string TitleToken = "{タイトル}";
    public const string NumberToken = "{番号}";

    /// <summary>
    /// ファンサイト（Fantia / FANBOX など）から落とした投稿: 「2024-08-11_タイトル_0」「20230105 タイトル_1」の形
    /// （2026-10-30 ユーザー回答: 投稿はフォルダーに分けるか、ファイル名の最後に番号を付けている）。
    /// v0.48.0: 日付のない「タイトル_1」の形も束ねる（2026-10-30 ユーザー決定「中身で決める」）。
    /// </summary>
    public static readonly FolderFormat FanPosts = new(FanPostsId, "ファンサイト（投稿ごと）",
        [$"{DateToken}_{TitleToken}_{NumberToken}", $"{DateToken} {TitleToken}_{NumberToken}", $"{TitleToken}_{NumberToken}"]);

    public static IReadOnlyList<FolderFormat> BuiltIn { get; } = [FanPosts];

    /// <summary>
    /// 名前の型を確かめる。使えなければ理由を返す。
    /// 決まり: {番号} を最後に 1 つ（番号の前に区切りの文字を置く）、{タイトル} か {日付} を 1 つ以上。ほかの {…} は使えない。
    /// </summary>
    public static string? Validate(string template)
    {
        template = template.Trim();
        if (template.Length == 0)
            return "名前の型を入力してください";
        var unknown = TokenPattern().Matches(template).Select(m => m.Value)
            .FirstOrDefault(t => t is not (DateToken or TitleToken or NumberToken));
        if (unknown is not null)
            return $"「{unknown}」は使えません（使えるのは {DateToken} {TitleToken} {NumberToken}）";
        if (Count(template, NumberToken) != 1 || !template.EndsWith(NumberToken, StringComparison.Ordinal))
            return $"{NumberToken} を最後に 1 つ置いてください（例: {TitleToken}_{NumberToken}）";
        if (Count(template, TitleToken) > 1 || Count(template, DateToken) > 1)
            return $"{TitleToken} と {DateToken} は 1 つずつまでです";
        if (Count(template, TitleToken) + Count(template, DateToken) == 0)
            return $"{TitleToken} か {DateToken} を入れてください";
        var beforeNumber = template[..^NumberToken.Length];
        if (beforeNumber.Length == 0 || beforeNumber.EndsWith('}'))
            return $"{NumberToken} の前に区切りの文字（_ や 空白 など）を置いてください";
        return null;
    }

    /// <summary>名前の型を照合に使う形にする（使えない型は null）。</summary>
    public static Regex? Compile(string template)
    {
        if (Validate(template) is not null)
            return null;
        var pattern = new StringBuilder("^(?<key>");
        var rest = template.Trim()[..^NumberToken.Length];
        // 番号の直前の区切り（最後の {…} のあとの文字）は束の名前に含めない
        var lastToken = TokenPattern().Matches(rest).Cast<Match>().Last();
        var separator = rest[(lastToken.Index + lastToken.Length)..];
        rest = rest[..(lastToken.Index + lastToken.Length)];
        var position = 0;
        foreach (Match token in TokenPattern().Matches(rest))
        {
            pattern.Append(Literal(rest[position..token.Index]));
            pattern.Append(token.Value switch
            {
                DateToken => @"(?<date>\d{4}[-_.]?\d{2}[-_.]?\d{2})",
                _ => @"(?<title>.+?)",
            });
            position = token.Index + token.Length;
        }
        pattern.Append(Literal(rest[position..]));
        // v0.52.0: 番号のあとの枝番の英字 1 文字（「F310a_3a」）と、Windows の複製の印（「_0 (1)」）も同じ束にする
        pattern.Append(')').Append(Literal(separator)).Append(@"(?<number>\d{1,5})[A-Za-z]?(?:[\s　]*\(\d{1,3}\))?$");
        return new Regex(pattern.ToString(), RegexOptions.CultureInvariant);
    }

    /// <summary>拡張子を除いた名前を形式の型に当てる（最初に合った型）。合わなければ null。</summary>
    public static FormatMatch? Match(IReadOnlyList<Regex> templates, string stem)
    {
        foreach (var regex in templates)
        {
            var match = regex.Match(stem);
            if (!match.Success)
                continue;
            var key = match.Groups["key"].Value.TrimEnd();
            if (key.Length == 0)
                continue;
            return new FormatMatch(key,
                match.Groups["title"].Success ? match.Groups["title"].Value.Trim() : null,
                match.Groups["date"].Success ? match.Groups["date"].Value : null,
                int.TryParse(match.Groups["number"].Value, out var number) ? number : null);
        }
        return null;
    }

    /// <summary>束の名前から頭の日付（2024-08-11_ / 20230105 など）を除いた題名。除くと空になるなら束の名前のまま。</summary>
    public static string TitleOf(string key)
    {
        var title = LeadingDatePattern().Replace(key, "").Trim();
        return title.Length == 0 ? key : title;
    }

    [GeneratedRegex(@"^\d{4}[-_.]?\d{2}[-_.]?\d{2}[\s　_\-]+")]
    private static partial Regex LeadingDatePattern();

    private static string Literal(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text)
        {
            // 空白は全角・続けた空白も同じとみなす
            if (char.IsWhiteSpace(c))
            {
                if (!builder.ToString().EndsWith(@"[\s　]+", StringComparison.Ordinal))
                    builder.Append(@"[\s　]+");
            }
            else
            {
                builder.Append(Regex.Escape(c.ToString()));
            }
        }
        return builder.ToString();
    }

    private static int Count(string text, string token)
    {
        var count = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex TokenPattern();
}
