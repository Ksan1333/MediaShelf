using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// hitomi.la の作品の、ページごとの小さい絵の場所。作品の記録（galleries/ID.js）にある絵の番号（hash）から、サイトと同じ決まりで URL を作る。
/// </summary>
public static partial class HitomiPages
{
    private const string Domain = "gold-usergeneratedcontent.net";

    /// <summary>作品の記録の URL。絵の置き場所のドメインは、一覧に出ている絵の URL に合わせる（サイトが変えることがあるため）。</summary>
    public static string GalleryUrl(string id, string? thumb) => $"https://ltn.{DomainOf(thumb)}/galleries/{id}.js";

    public static string ThumbUrl(string hash, string? thumb) => $"https://tn.{DomainOf(thumb)}/webpsmalltn/{hash[^1]}/{hash[^3..^1]}/{hash}.webp";

    private static string DomainOf(string? thumb) =>
        Uri.TryCreate(thumb, UriKind.Absolute, out var uri) && uri.Host.StartsWith("tn.", StringComparison.Ordinal) && uri.Host.Count(c => c == '.') >= 2 ? uri.Host[3..] : Domain;

    /// <summary>作品の記録（var galleryinfo = {…}）から、ページの順の hash を読む。読めなければ空。</summary>
    public static IReadOnlyList<string> Parse(string script)
    {
        var start = script.IndexOf('{');
        var end = script.LastIndexOf('}');
        if (start < 0 || end <= start)
            return [];
        try
        {
            using var json = JsonDocument.Parse(script.AsMemory(start, end - start + 1));
            if (!json.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                return [];
            return [.. files.EnumerateArray()
                .Select(f => f.ValueKind == JsonValueKind.Object && f.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString()! : "")
                .Where(h => Hash().IsMatch(h))];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>count ページの中から、表紙を除いて均等に most 枚まで選ぶ（0 から数えたページの番号）。</summary>
    public static IReadOnlyList<int> Pick(int count, int most) =>
        count <= 1 ? [] : count - 1 <= most ? [.. Enumerable.Range(1, count - 1)] : [.. Enumerable.Range(1, most).Select(i => i * count / (most + 1)).Distinct().Where(i => i > 0)];

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Hash();
}
