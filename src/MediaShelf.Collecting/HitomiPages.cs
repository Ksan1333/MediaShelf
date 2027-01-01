using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>hitomi.la の作品の記録から読んだもの。</summary>
/// <param name="Pages">ページの順の、絵の番号（hash）。</param>
/// <param name="Author">作家（いなければサークル）。何人かいれば「・」でつなぐ。</param>
/// <param name="Aspect">表紙の幅 ÷ 高さ。</param>
/// <param name="Posted">サイトに投稿した日時（分からなければ null）。</param>
/// <param name="Accounts">作家とサークルのアカウント（「artist/名前」「group/名前」）。</param>
/// <param name="Title">hitomi.la の一覧に出る題名（日本語があれば日本語）。</param>
public sealed record HitomiGallery(IReadOnlyList<string> Pages, string? Author, double? Aspect, DateTimeOffset? Posted = null, IReadOnlyList<string>? Accounts = null, string? Title = null)
{
    /// <summary>「japanese」など。</summary>
    public string? Language { get; init; }

    /// <summary>原作（英字）。</summary>
    public IReadOnlyList<string> Parodies { get; init; } = [];

    /// <summary>キャラクター（英字）。</summary>
    public IReadOnlyList<string> Characters { get; init; } = [];

    /// <summary>タグ（英字）。</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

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
    public static IReadOnlyList<string> Parse(string script) => ParseGallery(script)?.Pages ?? [];

    /// <summary>作品の記録から、ページ・作者・表紙の形・投稿した日時を読む。読めなければ null。</summary>
    public static HitomiGallery? ParseGallery(string script)
    {
        var start = script.IndexOf('{');
        var end = script.LastIndexOf('}');
        if (start < 0 || end <= start)
            return null;
        try
        {
            using var json = JsonDocument.Parse(script.AsMemory(start, end - start + 1));
            if (!json.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
                return null;
            IReadOnlyList<string> pages = [.. files.EnumerateArray()
                .Select(f => f.ValueKind == JsonValueKind.Object && f.TryGetProperty("hash", out var h) && h.ValueKind == JsonValueKind.String ? h.GetString()! : "")
                .Where(h => Hash().IsMatch(h))];
            var cover = files.EnumerateArray().FirstOrDefault();
            double? aspect = Side(cover, "width") is { } width && Side(cover, "height") is { } height ? width / height : null;
            return new HitomiGallery(pages, Names(json.RootElement, "artists", "artist") ?? Names(json.RootElement, "groups", "group"), aspect, PostedAt(json.RootElement),
                [.. AccountsIn(json.RootElement, "artists"), .. AccountsIn(json.RootElement, "groups")],
                TextIn(json.RootElement, "japanese_title") ?? TextIn(json.RootElement, "title"))
            {
                Language = TextIn(json.RootElement, "language"),
                Parodies = NamesIn(json.RootElement, "parodys", "parody"),
                Characters = NamesIn(json.RootElement, "characters", "character"),
                Tags = NamesIn(json.RootElement, "tags", "tag"),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static double? Side(JsonElement file, string name) =>
        file.ValueKind == JsonValueKind.Object && file.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var side) && side > 0 ? side : null;

    private static string? TextIn(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>投稿した日時（「2022-01-15 22:28:00-06」の形）。</summary>
    private static DateTimeOffset? PostedAt(JsonElement root) =>
        root.TryGetProperty("date", out var date) && date.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParseExact(date.GetString(), ["yyyy-MM-dd HH:mm:sszz", "yyyy-MM-dd HH:mm:ss.FFFFFFFzz"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

    private static IEnumerable<string> AccountsIn(JsonElement root, string list) =>
        !root.TryGetProperty(list, out var people) || people.ValueKind != JsonValueKind.Array ? []
        : people.EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String ? CreatorAccounts.Parse("https://hitomi.la" + url.GetString()) : null)
            .OfType<AccountRef>().Where(a => a.Source == Sources.Hitomi).Select(a => a.AccountId);

    private static string? Names(JsonElement root, string list, string name) =>
        NamesIn(root, list, name) is { Count: > 0 } names ? string.Join("・", names) : null;

    private static List<string> NamesIn(JsonElement root, string list, string name) =>
        !root.TryGetProperty(list, out var people) || people.ValueKind != JsonValueKind.Array ? []
        : [.. people.EnumerateArray()
            .Select(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()!.Trim() : "")
            .Where(n => n.Length > 0).Distinct()];

    /// <summary>count ページの中から、表紙を除いて均等に most 枚まで選ぶ（0 から数えたページの番号）。</summary>
    public static IReadOnlyList<int> Pick(int count, int most) =>
        count <= 1 ? [] : count - 1 <= most ? [.. Enumerable.Range(1, count - 1)] : [.. Enumerable.Range(1, most).Select(i => i * count / (most + 1)).Distinct().Where(i => i > 0)];

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Hash();
}
