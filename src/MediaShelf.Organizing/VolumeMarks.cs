using System.Text.RegularExpressions;

namespace MediaShelf.Organizing;

/// <summary>
/// 漫画のファイル名の、巻の番号のあとに付く印（「v01s」「v01b」「v01_fix」）の見方。配る人が付けた印で、決まった意味の資料は見つからなかった。
/// 2026-12-19 に手元の漫画を印ごとに最大 8 冊ずつ、中の画像で比べた推測（docs/spec/viewer.md の「巻の印」）。
/// </summary>
public static partial class VolumeMarks
{
    /// <summary>名前（拡張子はあってもなくてもよい）の巻の印の意味。印がない・意味の見当がつかないなら null。</summary>
    public static string? Describe(string name)
    {
        if (Mark().Match(name) is not { Success: true } m)
            return null;
        var letter = (m.Groups["after"].Length > 0 ? m.Groups["after"] : m.Groups["mark"]).Value.ToLowerInvariant();
        var meaning = letter switch
        {
            "s" => "s は、紙をスキャンした版か小さい版（絵が小さめ）",
            "a" or "b" => $"{letter} は、元のデータが違う大きめの版",
            "w" => "w は、別の入手元の版",
            _ => null,
        };
        var parts = new[] { m.Groups["fix"].Success ? "fix は、ページの抜けなどを直した版" : null, meaning }.OfType<string>().ToList();
        return parts.Count > 0 ? $"巻の印：{string.Join("。", parts)}（推測）" : null;
    }

    [GeneratedRegex(@"(?:^|[ _\-.~～v])\d{1,4}(?<mark>[a-z]?)\d?(?:[ _\-]?(?<fix>fix)(?<after>[a-z]?))?(?:[ _]*\(\d+\))?[ _\-]*(?:\.(?:zip|cbz|rar|cbr|7z|cb7|pdf))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Mark();
}
