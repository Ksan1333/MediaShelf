using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>pixiv の作品（/ajax/illust/{id} を読んだもの）。</summary>
/// <param name="Type">0：イラスト、1：マンガ、2：うごイラ。</param>
public sealed record PixivIllust(string Title, string UserId, string? UserName, DateOnly? Date, int Type, int PageCount, string? ThumbnailUrl)
{
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>うごイラの 1 コマ（zip の中のファイル名と、表示する時間（ミリ秒））。</summary>
public sealed record PixivFrame(string File, int Delay);

/// <summary>うごイラ（コマ画像の zip と、コマの並び）。</summary>
public sealed record PixivUgoira(string ZipUrl, IReadOnlyList<PixivFrame> Frames);

/// <summary>pixiv の作者の作品一覧で集めた作品 1 件（タイトルとサムネイルは分かったものだけ）。</summary>
public sealed record PixivWork(string Id, string? Title, string? ThumbnailUrl);

/// <summary>pixiv のサイトが返したエラー（{"error": true, "message": …}）。</summary>
public sealed class PixivException(string message, bool unavailable) : Exception(message)
{
    /// <summary>削除済み・存在しない作品など、何度やっても取れないもの。</summary>
    public bool Unavailable { get; } = unavailable;
}

/// <summary>
/// pixiv のイラスト・マンガ・うごイラ。作品IDは数字（/artworks/123）。
/// 作品の情報はサイトの画面と同じ /ajax/… を、ログイン状態を共有した見えないブラウザから読む。
/// 画像（i.pximg.net）は Referer に pixiv を付けて取る。
/// 保存先は「保存先\作者名\yyyymmdd-タイトル_p番号.拡張子」（1枚だけなら番号なし。うごイラはコマ画像から ffmpeg で作った GIF）。
/// </summary>
public static partial class Pixiv
{
    public const string Origin = "https://www.pixiv.net";
    /// <summary>画像の配信元が求める Referer。</summary>
    public const string Referer = Origin + "/";
    /// <summary>
    /// /ajax/… を読むために見えないブラウザで開いておく、pixiv の軽いページ（同じオリジンからなら cookie 付きで読める）。
    /// </summary>
    public const string BlankPage = Origin + "/robots.txt";
    /// <summary>作品一覧のタイトル・サムネイルを一度に読む数（サイトの画面と同じ）。</summary>
    public const int BatchSize = 48;

    public static string ArtworkUrl(string id) => $"{Origin}/artworks/{id}";
    public static string IllustApi(string id) => $"/ajax/illust/{id}?lang=ja";
    public static string PagesApi(string id) => $"/ajax/illust/{id}/pages?lang=ja";
    public static string UgoiraApi(string id) => $"/ajax/illust/{id}/ugoira_meta?lang=ja";
    public static string ProfileAllApi(string userId) => $"/ajax/user/{userId}/profile/all?lang=ja";
    public static string UserApi(string userId) => $"/ajax/user/{userId}?full=1&lang=ja";

    /// <summary>作品のタイトル・サムネイルをまとめて読む（作者の作品一覧のページと同じ）。</summary>
    public static string WorksApi(string userId, IEnumerable<string> ids) =>
        $"/ajax/user/{userId}/profile/illusts?" + string.Concat(ids.Select(i => $"ids%5B%5D={i}&")) + "work_category=illustManga&is_first_page=0&lang=ja";

    /// <summary>作品ページのパス（/artworks/123、/en/artworks/123）から作品IDを取り出す。古い member_illust.php?illust_id= も受け付ける。</summary>
    public static string? IdFromUrl(Uri uri)
    {
        var m = ArtworkPath().Match(uri.AbsolutePath);
        if (m.Success) return m.Groups[1].Value;
        if (uri.AbsolutePath.Equals("/member_illust.php", StringComparison.OrdinalIgnoreCase))
            foreach (var pair in uri.Query.TrimStart('?').Split('&'))
                if (pair.StartsWith("illust_id=", StringComparison.OrdinalIgnoreCase) && Digits().IsMatch(pair[10..])) return pair[10..];
        return null;
    }

    public static bool IsHost(string host) => host.Equals("pixiv.net", StringComparison.OrdinalIgnoreCase) || host.Equals("www.pixiv.net", StringComparison.OrdinalIgnoreCase);

    /// <summary>作者のページの URL（/users/123 など）ならユーザーID。</summary>
    public static string? UserIdFromUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && IsHost(u.Host)
        && CreatorAccounts.Parse(url) is { Source: Sources.Pixiv } a ? a.AccountId : null;

    /// <summary>ログイン中か（ログインすると PHPSESSID が「ユーザーID_…」になる）。</summary>
    public static bool IsLoggedIn(IEnumerable<NetscapeCookie> cookies) =>
        cookies.Any(c => c.Name == "PHPSESSID" && LoggedInSession().IsMatch(c.Value));

    /// <summary>/ajax/… の応答から body を取り出す。error が true ならサイトのメッセージで例外にする。</summary>
    static JsonElement Body(JsonDocument doc)
    {
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("pixiv の応答を読めませんでした。");
        if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.True)
        {
            var message = Str(root, "message") is { Length: > 0 } m ? m : "pixiv がエラーを返しました。";
            throw new PixivException(message, IsGoneMessage(message));
        }
        return root.TryGetProperty("body", out var body) ? body : throw new FormatException("pixiv の応答を読めませんでした。");
    }

    /// <summary>
    /// 404 の応答を例外にする（作品の削除・作者の退会など。何度やっても取れない）。
    /// 作品が見つからないとき pixiv はメッセージを空で返すので、こちらで説明を付ける。
    /// </summary>
    public static PixivException NotFound(string text)
    {
        string? message = null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) message = Str(doc.RootElement, "message");
        }
        catch (JsonException) { }
        return new(string.IsNullOrWhiteSpace(message) ? "見つかりませんでした（削除されたか、非公開の作品です）。" : message, unavailable: true);
    }

    /// <summary>削除・非公開など、何度やっても取れないことを表すメッセージか。</summary>
    static bool IsGoneMessage(string message) =>
        message.Contains("削除", StringComparison.Ordinal) || message.Contains("存在しない", StringComparison.Ordinal)
        || message.Contains("非公開", StringComparison.Ordinal) || message.Contains("deleted", StringComparison.OrdinalIgnoreCase)
        || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase);

    public static PixivIllust ParseIllust(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var b = Body(doc);
        if (b.ValueKind != JsonValueKind.Object) throw new FormatException("作品の情報を読めませんでした。");
        var title = Str(b, "illustTitle") ?? Str(b, "title");
        var userId = Str(b, "userId") is { } u && Digits().IsMatch(u) ? u : throw new FormatException("作品の作者が分かりませんでした。");
        var date = ParseDate(Str(b, "createDate")) ?? ParseDate(Str(b, "uploadDate"));
        var type = Int(b, "illustType") ?? 0;
        var pages = Math.Max(1, Int(b, "pageCount") ?? 1);
        string? thumb = null;
        if (b.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Object)
            thumb = Str(urls, "small") ?? Str(urls, "thumb") ?? Str(urls, "regular");
        return new(string.IsNullOrWhiteSpace(title) ? id : title.Trim(), userId, Str(b, "userName")?.Trim(), date, type, pages, thumb)
        {
            Tags = b.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("tags", out var list) && list.ValueKind == JsonValueKind.Array
                ? [.. list.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).Select(t => Str(t, "tag")).OfType<string>()] : [],
        };
    }

    /// <summary>
    /// 作者のプロフィールの、アイコンと載っているリンク（ウェブサイトの欄・X などの欄は全部。自己紹介の文の中は、作者のページと分かるものだけ）。
    /// </summary>
    public static (string? Avatar, List<string> Links) ParseUser(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var b = Body(doc);
        var links = new List<string>();
        if (b.ValueKind != JsonValueKind.Object) return (null, links);
        void Add(string? url)
        {
            if (!string.IsNullOrWhiteSpace(url) && !links.Contains(url.Trim())) links.Add(url.Trim());
        }
        Add(Str(b, "webpage"));
        if (b.TryGetProperty("social", out var social) && social.ValueKind == JsonValueKind.Object) // 何もなければ空の配列
            foreach (var site in social.EnumerateObject())
                if (site.Value.ValueKind == JsonValueKind.Object) Add(Str(site.Value, "url"));
        foreach (Match m in CommentUrl().Matches(Str(b, "comment") ?? ""))
            if (m.Value.TrimEnd('.', ',', ')') is var url && (CreatorLinks.ToAccount(url) is not null || CreatorLinks.IsLinkHub(url))) Add(url);
        var avatar = Str(b, "imageBig") ?? Str(b, "image");
        return (avatar?.Contains("/user-profile/", StringComparison.Ordinal) == true ? avatar : null, links);
    }

    [GeneratedRegex(@"https?://[A-Za-z0-9\-._~:/?#@!$&'()*+,;=%]+")]
    private static partial Regex CommentUrl();

    /// <summary>作品の全ページの原寸画像の URL（ログインしていないと見られない作品は空になる）。</summary>
    public static List<string> ParsePages(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var b = Body(doc);
        var list = new List<string>();
        if (b.ValueKind != JsonValueKind.Array) return list;
        foreach (var p in b.EnumerateArray())
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Object
                && Str(urls, "original") is { } o && IsImageUrl(o))
                list.Add(o);
        return list;
    }

    /// <summary>うごイラのコマ画像（原寸）の zip の URL と、コマごとの表示時間。読めなければ null。</summary>
    public static PixivUgoira? ParseUgoira(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var b = Body(doc);
        if (b.ValueKind != JsonValueKind.Object) return null;
        var src = Str(b, "originalSrc") ?? Str(b, "src");
        if (src is null || !IsImageUrl(src)) return null;
        var frames = new List<PixivFrame>();
        if (b.TryGetProperty("frames", out var fs) && fs.ValueKind == JsonValueKind.Array)
            foreach (var f in fs.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object || Str(f, "file") is not { } file || !FrameName().IsMatch(file)) return null;
                frames.Add(new(file, Math.Clamp(Int(f, "delay") ?? 100, 10, 60000)));
            }
        return frames.Count > 0 ? new(src, frames) : null;
    }

    /// <summary>
    /// ffmpeg の concat に渡すコマの一覧（ffconcat）。コマ画像と同じフォルダに置いて使う。
    /// 画像は既定だと 1/25 秒きざみで読まれ、表示時間が丸められてしまう（60ms が 80ms になる）ので、
    /// コマごとに 1/1000 秒きざみ（framerate 1000）で読ませる。最後のコマの長さも、この指定で保たれる。
    /// </summary>
    public static string ConcatList(IReadOnlyList<PixivFrame> frames)
    {
        var sb = new System.Text.StringBuilder("ffconcat version 1.0\n");
        foreach (var f in frames)
            sb.Append("file '").Append(f.File).Append("'\n")
              .Append("option framerate 1000\n")
              .Append("duration ").Append((f.Delay / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }

    /// <summary>GIF の色（パレット）をコマ全体から作る ffmpeg の引数（1回目）。</summary>
    public static List<string> PaletteArguments(string listFile, string paletteFile) =>
        ["-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listFile,
         "-vf", "palettegen=stats_mode=diff", "-frames:v", "1", paletteFile];

    /// <summary>
    /// コマを GIF にする ffmpeg の引数（2回目）。コマごとの表示時間を保ち（-fps_mode vfr）、繰り返し再生する（-loop 0）。
    /// 出力は拡張子が .part なので、形式（gif）を指定する。
    /// </summary>
    public static List<string> GifArguments(string listFile, string paletteFile, string output) =>
        ["-hide_banner", "-loglevel", "error", "-y", "-f", "concat", "-safe", "0", "-i", listFile, "-i", paletteFile,
         "-lavfi", "paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle", "-fps_mode", "vfr", "-loop", "0", "-f", "gif", output];

    /// <summary>作者のイラスト・マンガの作品ID（新しい順）。作品がないと pixiv は {} ではなく [] を返す。</summary>
    public static List<string> ParseProfileAll(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var b = Body(doc);
        var ids = new List<string>();
        if (b.ValueKind != JsonValueKind.Object) return ids;
        foreach (var key in new[] { "illusts", "manga" })
            if (b.TryGetProperty(key, out var set) && set.ValueKind == JsonValueKind.Object)
                foreach (var p in set.EnumerateObject())
                    if (Digits().IsMatch(p.Name)) ids.Add(p.Name);
        return ids.Distinct().OrderByDescending(i => long.Parse(i, CultureInfo.InvariantCulture)).ToList();
    }

    /// <summary>作品一覧の情報（/profile/illusts）から、作品ごとのタイトルとサムネイル。</summary>
    public static Dictionary<string, PixivWork> ParseWorks(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var b = Body(doc);
        var works = new Dictionary<string, PixivWork>();
        if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("works", out var set) || set.ValueKind != JsonValueKind.Object) return works;
        foreach (var p in set.EnumerateObject())
        {
            if (!Digits().IsMatch(p.Name) || p.Value.ValueKind != JsonValueKind.Object) continue;
            var thumb = Str(p.Value, "url") is { } u && IsImageUrl(u) ? u : null;
            works[p.Name] = new(p.Name, Str(p.Value, "title")?.Trim(), thumb);
        }
        return works;
    }

    /// <summary>作品の説明（HTML）を、行の分かれた文字にする。</summary>
    public static string PlainText(string html) => System.Net.WebUtility.HtmlDecode(Tag().Replace(LineBreak().Replace(html, "\n"), "")).Trim();

    [GeneratedRegex(@"<br\s*/?>|</p>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    /// <summary>ファイル名の元「yyyymmdd-タイトル」（タイトルがなければ作品ID）。</summary>
    public static string BaseName(PixivIllust illust, string id)
    {
        var name = FileNames.Sanitize(illust.Title);
        return (illust.Date is { } d ? $"{d:yyyyMMdd}-" : "") + (name.Length > 0 ? name : id);
    }

    /// <summary>
    /// 保存するファイル名。ファイル名の元（<see cref="BaseName"/>。同じ名前があれば「 (2)」などを付けたもの）に、
    /// 複数ページなら「_p番号」を付ける（pixiv の番号と同じく 0 から）。
    /// </summary>
    public static string FileName(PixivIllust illust, string baseName, int page, int pageCount, string url)
    {
        // うごイラはコマ画像から作った GIF
        if (illust.Type == 2) return baseName + ".gif";
        return baseName + (pageCount > 1 ? $"_p{page}" : "") + (Extension(url) ?? ".jpg");
    }

    /// <summary>保存先のサブフォルダ（作者名。分からなければユーザーID）。</summary>
    public static string CreatorFolder(PixivIllust illust) =>
        FileNames.Sanitize(illust.UserName) is { Length: > 0 } n ? n : illust.UserId;

    /// <summary>
    /// 見えないブラウザ（pixiv のページを開いたもの）の中で /ajax/… を読むスクリプト。
    /// DevTools の Runtime.evaluate（awaitPromise）で動かし、{ status, text } の JSON 文字列を返す。
    /// </summary>
    public static string FetchScript(string path) =>
        "fetch(" + JsonSerializer.Serialize(path) + ", { credentials: 'include', headers: { accept: 'application/json' } })"
        + ".then(async (r) => JSON.stringify({ status: r.status, text: await r.text() }))"
        + ".catch((e) => JSON.stringify({ status: 0, text: String(e) }))";

    /// <summary>画像の配信元（i.pximg.net）の URL か。ほかの場所へは取りに行かない。</summary>
    public static bool IsImageUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https"
        && (u.Host.Equals("pximg.net", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".pximg.net", StringComparison.OrdinalIgnoreCase));

    static string? Extension(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var ext = Path.GetExtension(u.AbsolutePath);
        return ext.Length is > 1 and <= 5 && ext.Skip(1).All(char.IsAsciiLetterOrDigit) ? ext.ToLowerInvariant() : null;
    }

    /// <summary>作品の日付（pixiv は日本時間の時差つき。日本時間の日付にする）。</summary>
    static DateOnly? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
            ? DateOnly.FromDateTime(t.ToOffset(TimeSpan.FromHours(9)).DateTime) : null;

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.Number when v.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(v.GetString(), out var n) => n,
            _ => null,
        } : null;

    [GeneratedRegex(@"^/(?:[a-z]{2}/)?artworks/(\d+)/?$")]
    private static partial Regex ArtworkPath();

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex Digits();

    [GeneratedRegex(@"^\d+_")]
    private static partial Regex LoggedInSession();

    // 000000.jpg など（ffconcat に書くので、引用符やフォルダの区切りを含むものは受け付けない）
    [GeneratedRegex(@"^[A-Za-z0-9_-]+\.[A-Za-z0-9]{1,5}$")]
    private static partial Regex FrameName();
}
