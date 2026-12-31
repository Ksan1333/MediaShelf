using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// X の投稿の画像と動画。アプリの中の X のページ（ログインはサイトの画面と同じ）が自分で読んだ返事を、横から見て読む。
/// アプリから X へ、別に頼むことはしない。返事の形は変わりやすいので、決まった場所ではなく「投稿らしいもの」を全体から探す。
/// </summary>
public static partial class XPosts
{
    /// <summary>作者の「メディア」のページ（本人の、画像か動画のある投稿だけが並ぶ）。</summary>
    public static string MediaPage(string account) => $"https://x.com/{account}/media";

    /// <summary>画像のある投稿として保存を頼まれた URL か（overlay.js が /photo/1 を付ける）。</summary>
    public static bool IsPhotoUrl(string? url) => url is not null && PhotoPath().IsMatch(url);

    /// <summary>ページが投稿を読んだ返事か。投稿を読むものなら、その名前（UserMedia・TweetDetail など）。</summary>
    public static string? Operation(string url) =>
        GraphQl().Match(url) is { Success: true } m && (m.Groups[1].Value.Contains("Tweet", StringComparison.Ordinal) || m.Groups[1].Value.Contains("Media", StringComparison.Ordinal))
            ? m.Groups[1].Value : null;

    /// <summary>返事の中の投稿（画像か動画のあるもの。リポストは除く）。読めなければ空。</summary>
    public static IReadOnlyList<SitePost> Parse(string json)
    {
        var found = new Dictionary<string, SitePost>();
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
            Walk(doc.RootElement, found);
        }
        catch (JsonException) { }
        return [.. found.Values];
    }

    static void Walk(JsonElement e, Dictionary<string, SitePost> found)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray()) Walk(item, found);
            return;
        }
        if (e.ValueKind != JsonValueKind.Object) return;
        if (Read(e) is { } post) found.TryAdd(post.Id, post);
        foreach (var property in e.EnumerateObject()) Walk(property.Value, found);
    }

    static SitePost? Read(JsonElement e)
    {
        if (Text(e, "rest_id") is not { } id || !Sources.IsValidId(Sources.X, id) || Child(e, "legacy") is not { } legacy) return null;
        if (Child(legacy, "retweeted_status_result") is not null || Text(legacy, "retweeted_status_id_str") is not null) return null;
        if ((Child(legacy, "extended_entities") ?? Child(legacy, "entities")) is not { } entities
            || !entities.TryGetProperty("media", out var media) || media.ValueKind != JsonValueKind.Array) return null;
        var user = Child(Child(Child(e, "core"), "user_results"), "result");
        var account = Text(Child(user, "core"), "screen_name") ?? Text(Child(user, "legacy"), "screen_name");
        if (account is null || !Handle().IsMatch(account)) return null;
        var files = media.EnumerateArray().Select(FileOf).OfType<PostFile>().ToList();
        if (files.Count == 0) return null;
        var text = Text(Child(Child(Child(e, "note_tweet"), "note_tweet_results"), "result"), "text") ?? Text(legacy, "full_text") ?? "";
        return new(Sources.X, id, $"https://x.com/{account}/status/{id}", account.ToLowerInvariant(),
            Text(Child(user, "core"), "name") ?? Text(Child(user, "legacy"), "name") ?? account,
            WebUtility.HtmlDecode(ShortLinks().Replace(text, "")).Trim(), TimeOf(id), files,
            media.EnumerateArray().Select(m => Text(m, "media_url_https")).OfType<string>().Select(Small).FirstOrDefault());
    }

    static PostFile? FileOf(JsonElement media)
    {
        if (Text(media, "type") == "photo")
            return Text(media, "media_url_https") is { } url ? Original(url) : null;
        if (Child(media, "video_info") is not { } info || !info.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Array) return null;
        var best = variants.EnumerateArray().Where(v => Text(v, "content_type") == "video/mp4" && Text(v, "url") is { } u && u.StartsWith("https://", StringComparison.Ordinal))
            .OrderByDescending(v => Number(v, "bitrate")).Select(v => Text(v, "url")).FirstOrDefault();
        if (best is null) return null;
        // 動画の大きさは URL に入っている（…/vid/avc1/1280x720/…）。元がそれより大きければ、mp4 では小さいものしか置いていない
        var original = Child(media, "original_info") is { } size ? Math.Max(Number(size, "width"), Number(size, "height")) : 0;
        var here = VideoSize().Match(best) is { Success: true } m ? Math.Max(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)) : 0;
        return new(best, ".mp4", IsVideo: true, IsReduced: here > 0 && original > here * 1.1);
    }

    /// <summary>X の画像の URL を、元の大きさのものにする（「…/media/ID.jpg」「…/media/ID?format=webp&amp;name=small」のどちらも）。画像の URL でなければ null。</summary>
    public static PostFile? Original(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https" || u.Host != "pbs.twimg.com") return null;
        var dot = u.AbsolutePath.LastIndexOf('.');
        var inPath = dot > u.AbsolutePath.LastIndexOf('/') ? u.AbsolutePath[(dot + 1)..].Split(':')[0] : null;
        var format = inPath ?? (Format().Match(u.Query) is { Success: true } m ? m.Groups[1].Value : "jpg");
        if (format == "webp") format = "jpg"; // webp は、ページに出すために変換したもの
        var path = inPath is null ? u.AbsolutePath : u.AbsolutePath[..dot];
        return new($"https://pbs.twimg.com{path}?format={format}&name=orig", "." + (format == "jpeg" ? "jpg" : format));
    }

    /// <summary>元の大きさで取れなかったときに、次に試す URL（なければ null）。</summary>
    public static string? Smaller(string url) =>
        url.EndsWith("&name=orig", StringComparison.Ordinal) ? url[..^4] + "4096x4096"
        : url.EndsWith("&name=4096x4096", StringComparison.Ordinal) ? url[..^9] + "large" : null;

    static string Small(string url) => Original(url) is { } file ? file.Url[..^4] + "small" : url;

    /// <summary>投稿した時刻（ID に入っている）。</summary>
    public static DateTimeOffset TimeOf(string id) =>
        DateTimeOffset.FromUnixTimeMilliseconds(long.TryParse(id, out var n) && n >> 22 is > 0 and < 10_000_000_000_000 and var ms ? ms + 1288834974657 : 1288834974657);

    static JsonElement? Child(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    static string? Text(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static long Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    [GeneratedRegex(@"^https://(?:[a-z0-9-]+\.)*(?:x|twitter)\.com/(?:i/api/)?graphql/[^/]+/(\w+)")]
    private static partial Regex GraphQl();

    [GeneratedRegex(@"/status/\d+/photo/\d+/?$")]
    private static partial Regex PhotoPath();

    [GeneratedRegex(@"^[A-Za-z0-9_]{1,15}$")]
    private static partial Regex Handle();

    // 画像・動画の投稿の文の終わりに付く、その投稿へのリンク
    [GeneratedRegex(@"\s*https://t\.co/\w+\s*$")]
    private static partial Regex ShortLinks();

    [GeneratedRegex(@"/(\d{2,5})x(\d{2,5})/")]
    private static partial Regex VideoSize();

    [GeneratedRegex(@"[?&]format=([a-z]+)")]
    private static partial Regex Format();
}
