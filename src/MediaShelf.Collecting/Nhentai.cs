using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>nhentai の作品の記録。</summary>
/// <param name="Title">画面とファイルの名前に使う題名（日本語があれば日本語。サークル名などの前後の［ ］は外す）。</param>
/// <param name="Images">ページの順の、絵の場所（「galleries/123/1.webp」）。</param>
/// <param name="Cover">表紙の場所（なければ null）。</param>
/// <param name="Authors">作家とサークルのページの URL と名前。</param>
public sealed record NhentaiGallery(string Title, IReadOnlyList<string> Images, string? Cover, IReadOnlyList<(string Url, string Text)> Authors)
{
    /// <summary>原作（parody）・キャラクター（character）・タグ（tag）。名前は英字。</summary>
    public IReadOnlyList<(string Type, string Name)> Tags { get; init; } = [];

    /// <summary>サイトに投稿した日時。</summary>
    public DateTimeOffset? Posted { get; init; }

    /// <summary>日本語の題名から分かった、作家・サークルの日本語の名前（サイトの名前は英字しかない）。</summary>
    public IReadOnlyList<(string AccountId, string Name)> LocalNames { get; init; } = [];
}

/// <summary>作者の作品の一覧の 1 ページ。</summary>
/// <param name="Pages">一覧のページの数。</param>
/// <param name="OtherLanguages">ほかの言語なので入れなかった数。</param>
public sealed record NhentaiPage(IReadOnlyList<NhentaiWork> Works, int Pages, int OtherLanguages);

public sealed record NhentaiWork(string Id, string Title, string? Thumb, int Pages);

/// <summary>
/// nhentai（2027-01-01 ユーザー希望）。作品と作者の一覧は、公開されている API（/api/v2。説明は nhentai.net/api/v2/docs）から、サイトのページの中で読む。
/// サイトが自動の読み取りを断っている所（robots.txt の /search・/g/番号/ページ など）は、裏では開かない。
/// </summary>
public static partial class Nhentai
{
    public const string Origin = "https://nhentai.net";

    /// <summary>最初に開く一覧（日本語の作品。hitomi.la と同じ「今日の人気」）。</summary>
    public const string Home = Origin + "/language/japanese/?sort=popular-today";

    /// <summary>API を読むために裏で開く、軽いページ。</summary>
    public const string BlankPage = Origin + "/robots.txt";

    /// <summary>絵と表紙の置き場所（どちらも一覧で返る）。</summary>
    public const string ConfigApi = "/api/v2/config";

    /// <summary>作品 1 つずつのあいだに空ける時間（API の目安は、作品が 1 分に 20 回まで）。</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(4);

    /// <summary>作者の一覧のページのあいだに空ける時間（API の目安は 1 分に 15 回まで）。</summary>
    public static readonly TimeSpan ListGap = TimeSpan.FromSeconds(4.5);

    /// <summary>作品の言語（サイトの言葉と、API での番号）。</summary>
    public static readonly IReadOnlyList<(string Value, string Name, int Tag)> Languages = [("japanese", "日本語", 6346), ("english", "英語", 12227), ("chinese", "中国語", 29963)];

    public static bool IsHost(string host) => host is "nhentai.net" or "www.nhentai.net";

    public static string GalleryUrl(string id) => $"{Origin}/g/{id}/";

    public static string GalleryApi(string id) => "/api/v2/galleries/" + id;

    /// <summary>作家・サークルの番号を引く（account は「artist/some-name」）。</summary>
    public static string TagApi(string account) => "/api/v2/tags/" + account;

    public static string WorksApi(long tag, int page) => $"/api/v2/galleries/tagged?tag_id={tag}&sort=date&page={page}";

    /// <summary>
    /// 画面の一覧と同じ作品を返す API。一覧のページには英字の題名しか出ないので、日本語の題名を引くのに使う。言葉で探す一覧と、作家・タグなどの一覧。ほかは null。
    /// Account があれば、先に <see cref="TagApi"/> で番号を引いて、Path の {0} に入れる。
    /// </summary>
    public static (string? Account, string Path)? ListApi(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsHost(uri.Host))
            return null;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(q => q.Split('=', 2)).Where(q => q.Length == 2)
            .DistinctBy(q => q[0]).ToDictionary(q => q[0], q => Uri.UnescapeDataString(q[1].Replace('+', ' ')));
        var page = int.TryParse(query.GetValueOrDefault("page"), out var n) && n > 0 ? n : 1;
        if (uri.AbsolutePath.TrimEnd('/') == "/search")
            return query.GetValueOrDefault("q") is { Length: > 0 } words ? (null, $"/api/v2/search?query={Uri.EscapeDataString(words)}&sort={Sort(null)}&page={page}") : null;
        if (ListPath().Match(uri.AbsolutePath) is not { Success: true } m)
            return null;
        var (area, name) = (m.Groups[1].Value, m.Groups[2].Value);
        var known = area == "language" ? Languages.FirstOrDefault(l => l.Value == name).Tag : 0;
        return (known > 0 ? null : $"{area}/{name}", $"/api/v2/galleries/tagged?tag_id={(known > 0 ? known.ToString() : "{0}")}&sort={Sort(m.Groups[3].Value)}&page={page}");

        string Sort(string? inPath) => new[] { query.GetValueOrDefault("sort"), inPath }.FirstOrDefault(s => s is "popular" or "popular-today" or "popular-week" or "popular-month") ?? "date";
    }

    [GeneratedRegex(@"^/(artist|group|tag|character|parody|category|language)/([a-z0-9-]+)(?:/([a-z-]+))?/?$")]
    private static partial Regex ListPath();

    /// <summary>作品の番号（/g/123/ と、ページを見ている /g/123/4/）。</summary>
    [GeneratedRegex(@"^/g/(\d+)(?:/\d+)?/?$")]
    public static partial Regex GalleryPath();

    /// <summary>題名の前の「(C99) [サークル (作者)]」と、後ろの「[日本語] [DL版]」を外す。何も残らなければ、そのまま。</summary>
    public static string CleanTitle(string title)
    {
        var name = Trailing().Replace(Leading().Replace(title, ""), "").Trim();
        return name.Length > 0 ? name : title.Trim();
    }

    [GeneratedRegex(@"^(?:\s*(?:\([^()]*\)|\[[^\[\]]*\]|【[^【】]*】))+")]
    private static partial Regex Leading();

    [GeneratedRegex(@"(?:\s*(?:\[[^\[\]]*\]|\{[^{}]*\}))+\s*$")]
    private static partial Regex Trailing();

    /// <summary>
    /// 日本語の題名の頭の「[サークル (作者)]」から、サークルと作者の名前。かっこが 1 つだけなら、どちらか分からないので Only に入れる。
    /// 何人もいるとき（「、」などで並ぶ）と、名前でないもの（アンソロジーなど）は null。
    /// </summary>
    public static (string? Circle, string? Author, string? Only) MakersIn(string title)
    {
        if (Makers().Match(title) is not { Success: true } m)
            return default;
        var text = m.Groups[1].Value.Trim();
        return CircleAndAuthor().Match(text) is { Success: true } both ? (Single(both.Groups[1].Value), Single(both.Groups[2].Value), null) : (null, null, Single(text));

        static string? Single(string name) => name.Trim() is { Length: > 0 and <= 60 } one && !NotOneName().IsMatch(one) ? one : null;
    }

    [GeneratedRegex(@"^(?:\s*\([^()]*\))*\s*\[([^\[\]]+)\]")]
    private static partial Regex Makers();

    [GeneratedRegex(@"^(.*?)\s*[(（]([^()（）]+)[)）]$")]
    private static partial Regex CircleAndAuthor();

    [GeneratedRegex(@"[、,，&＆/／]|\s[x×+]\s|^(?:アンソロジー|よろず|オムニバス|雑誌|pixiv|fanbox|fantia|patreon|twitter|artist ?cg)$|翻訳|無修正", RegexOptions.IgnoreCase)]
    private static partial Regex NotOneName();

    /// <summary>作品の記録を読む。作りが違えば <see cref="FormatException"/>。</summary>
    public static NhentaiGallery ParseGallery(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("pages", out var pages) || pages.ValueKind != JsonValueKind.Array)
            throw new FormatException("nhentai の作品の記録を読めませんでした（サイトの作りが変わった可能性があります）。");
        List<string> images = [.. pages.EnumerateArray().Select(PathOf).OfType<string>()];
        if (images.Count == 0 || images.Count != pages.GetArrayLength())
            throw new FormatException("nhentai の作品の絵の場所を読めませんでした（サイトの作りが変わった可能性があります）。");
        var title = root.TryGetProperty("title", out var names) && names.ValueKind == JsonValueKind.Object ? Text(names, "japanese") ?? Text(names, "english") ?? Text(names, "pretty") : null;
        List<(string, string)> authors = [];
        List<(string, string)> kinds = [];
        if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
            foreach (var tag in tags.EnumerateArray())
                if (Text(tag, "type") is "parody" or "character" or "tag" && Text(tag, "name") is { } kind)
                    kinds.Add((Text(tag, "type")!, kind));
                else if (Text(tag, "type") is "artist" or "group" && Text(tag, "url") is { } url && Text(tag, "name") is { } name && url.StartsWith('/'))
                    authors.Add((Origin + url, name));
        return new(CleanTitle(title ?? "ID " + id), images, root.TryGetProperty("cover", out var cover) ? PathOf(cover) : null, authors)
        {
            Tags = kinds,
            Posted = root.TryGetProperty("upload_date", out var at) && at.ValueKind == JsonValueKind.Number && at.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null,
            LocalNames = names.ValueKind == JsonValueKind.Object && Text(names, "japanese") is { } japanese ? LocalNamesOf(japanese, [.. authors.Select(a => CreatorAccounts.Parse(a.Item1)?.AccountId).OfType<string>()]) : [],
        };
    }

    /// <summary>作家もサークルも 1 人（1 つ）ずつのときだけ、題名の名前と結び付ける。</summary>
    private static IReadOnlyList<(string, string)> LocalNamesOf(string title, IReadOnlyList<string> accounts)
    {
        string? One(string kind) => accounts.Where(a => a.StartsWith(kind, StringComparison.Ordinal)).ToList() is [var only] ? only : null;
        var (artist, group, makers) = (One("artist/"), One("group/"), MakersIn(title));
        var hasArtist = accounts.Any(a => a.StartsWith("artist/", StringComparison.Ordinal));
        List<(string, string)> names = [];
        if (artist is not null && (makers.Author ?? (accounts.Count == 1 ? makers.Only : null)) is { } author)
            names.Add((artist, author));
        // 「[名前]」だけで作家もサークルもいるときは、サークルの名前とみなす
        if (group is not null && (makers.Circle ?? (!hasArtist || accounts.Count > 1 ? makers.Only : null)) is { } circle)
            names.Add((group, circle));
        return names;
    }

    /// <summary>一覧の作品の、日本語の題名と作者（日本語の題名がある作品だけ）。</summary>
    public static IReadOnlyDictionary<string, (string Title, string? Author)> ParseTitles(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var titles = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Array)
            foreach (var item in result.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && Number(item, "id") is { } id && Text(item, "japanese_title") is { } title)
                    titles[id.ToString()] = (CleanTitle(title), MakersIn(title) is var (circle, author, only) ? author ?? only ?? circle : null);
        return titles;
    }

    /// <summary>作家・サークルの番号（<see cref="TagApi"/> の答え）。</summary>
    public static long? ParseTag(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object ? Number(doc.RootElement, "id") : null;
    }

    /// <summary>作者の作品の一覧を読む。language があれば、その言語の作品だけにする（言語の分からない作品は残す）。</summary>
    public static NhentaiPage ParseWorks(string json, string? language)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Array)
            throw new FormatException("nhentai の作品の一覧を読めませんでした（サイトの作りが変わった可能性があります）。");
        var (works, others) = (new List<NhentaiWork>(), 0);
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || Number(item, "id") is not { } id)
                continue;
            if (IsOtherLanguage(item, language)) { others++; continue; }
            works.Add(new(id.ToString(), CleanTitle(Text(item, "japanese_title") ?? Text(item, "english_title") ?? "ID " + id),
                item.TryGetProperty("thumbnail", out var thumb) && PathOf(thumb) is { } path ? path : null, (int)Math.Clamp(Number(item, "num_pages") ?? 0, 0, 100_000)));
        }
        return new(works, (int)Math.Clamp(Number(doc.RootElement, "num_pages") ?? 1, 1, 100_000), others);
    }

    private static bool IsOtherLanguage(JsonElement item, string? language)
    {
        if (Languages.FirstOrDefault(l => l.Value == language) is not { Tag: > 0 } wanted || !item.TryGetProperty("tag_ids", out var ids) || ids.ValueKind != JsonValueKind.Array)
            return false;
        var tags = ids.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out _)).Select(t => t.GetInt32()).ToHashSet();
        return !tags.Contains(wanted.Tag) && Languages.Any(l => tags.Contains(l.Tag));
    }

    /// <summary>絵と表紙のサーバー（<see cref="ConfigApi"/> の答え）。nhentai.net の下でないものは使わない。</summary>
    public static (IReadOnlyList<string> Images, IReadOnlyList<string> Thumbs) ParseServers(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return (Servers("image_servers"), Servers("thumb_servers"));

        IReadOnlyList<string> Servers(string name) => doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array ? []
            : [.. list.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!.TrimEnd('/')).Where(s => IsImageUrl(s + "/"))];
    }

    /// <summary>サイトの設定を読めなかったときのサーバー。</summary>
    public static readonly (IReadOnlyList<string> Images, IReadOnlyList<string> Thumbs) UsualServers = (["https://i1.nhentai.net", "https://i2.nhentai.net"], ["https://t1.nhentai.net", "https://t2.nhentai.net"]);

    /// <summary>絵の配信元（〇〇.nhentai.net）の URL か。ほかの場所へは取りに行かない。</summary>
    public static bool IsImageUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.EndsWith(".nhentai.net", StringComparison.OrdinalIgnoreCase);

    /// <summary>zip に入れる、ページの絵の名前（「001.webp」）。</summary>
    public static string PageName(int index, int count, string path) =>
        (index + 1).ToString().PadLeft(Math.Max(3, count.ToString().Length), '0') + Path.GetExtension(path).ToLowerInvariant();

    /// <summary>絵の場所。文字のままか、path の入った記録。サイトの絵の形でなければ null。</summary>
    private static string? PathOf(JsonElement value)
    {
        var path = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Object ? Text(value, "path") : null;
        return path?.TrimStart('/') is { } p && ImagePath().IsMatch(p) ? p : null;
    }

    [GeneratedRegex(@"^galleries/\d+/[a-z0-9]+(?:\.(?:jpe?g|png|gif|webp))+$", RegexOptions.IgnoreCase)]
    private static partial Regex ImagePath();

    private static string? Text(JsonElement owner, string name) =>
        owner.ValueKind == JsonValueKind.Object && owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>数（文字で書いてあることもある）。</summary>
    private static long? Number(JsonElement owner, string name) => !owner.TryGetProperty(name, out var v) ? null
        : v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var t) ? t : null;
}
