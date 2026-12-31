using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>Misskey のサーバーが返したエラー（{"error": {"code": …}}）。</summary>
public sealed class MisskeyException(string message, bool unavailable = false, bool loginRequired = false) : Exception(message)
{
    /// <summary>削除済みなど、何度やっても取れないもの。</summary>
    public bool Unavailable { get; } = unavailable;

    /// <summary>ログインすれば見られるもの。</summary>
    public bool LoginRequired { get; } = loginRequired;
}

/// <summary>
/// Misskey（misskey.io などの、たくさんのサーバー）のノートの画像と動画。
/// 読むのは、どのサーバーにもある公開の API（users/show・users/notes・notes/show）。アプリの中のそのサーバーのページから読むので、ログインしていれば、ログインした人に見えるものも読める。
/// 作品の ID は「ノートの ID@サーバー」、作者の識別子は「ユーザー名@サーバー」（ほかのサーバーの人は、その人のサーバー）。
/// 保存先は「保存先\作者名\yyyymmdd-ノートの ID_番号.拡張子」。
/// </summary>
public static partial class Misskey
{
    public const string Home = "https://misskey.io/";

    /// <summary>1 度に読むノートの数（API の上限）。</summary>
    public const int BatchSize = 100;

    /// <summary>名前に misskey の入らない、よく使われているサーバー。ほかのサーバーは、URL を開いたときに確かめて足す（<see cref="Know"/>）。</summary>
    static readonly string[] Famous =
    [
        "nijimiss.moe", "sushi.ski", "submarin.online", "voskey.icalo.net", "novelskey.tarbin.net", "oekakiskey.com", "trpger.us", "mi.nakn.jp", "mk.shrimpia.network",
    ];

    static ImmutableHashSet<string> known = Famous.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Misskey だと分かったサーバーを足す（覚えておくのは <see cref="Store.KnowMisskey(string)"/>）。</summary>
    public static void Know(IEnumerable<string> hosts) =>
        ImmutableInterlocked.Update(ref known, (now, more) => now.Union(more), hosts.Where(h => HostName().IsMatch(h)).Select(h => h.ToLowerInvariant()).ToList());

    /// <summary>Misskey のサーバーか（名前に misskey が入るもの・知っているもの）。</summary>
    public static bool IsHost(string? host) => host is { Length: > 0 } && (NamedMisskey().IsMatch(host) || known.Contains(host));

    /// <summary><see cref="IsHost"/> と同じことを調べる正規表現（ページのスクリプトに渡す）。</summary>
    public static string HostPattern => $@"^(?:{Named}|{string.Join('|', known.Order(StringComparer.Ordinal).Select(Regex.Escape))})$";

    /// <summary>Misskey らしいページの URL か（/@ユーザー名・/notes/ID）。知らないサーバーなら、<see cref="NodeInfoUrl"/> で確かめる。</summary>
    public static bool LooksLikePage(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && (UserPath().IsMatch(u.AbsolutePath) || NotePath().IsMatch(u.AbsolutePath));

    /// <summary>サーバーが何で動いているかを書いた、公開のファイル。</summary>
    public static string NodeInfoUrl(string host) => $"https://{host}/nodeinfo/2.0";

    /// <summary><see cref="NodeInfoUrl"/> の中身が Misskey（と、同じ API の仲間）のものか。</summary>
    public static bool IsMisskey(string nodeInfo)
    {
        try
        {
            using var doc = JsonDocument.Parse(nodeInfo);
            return Text(Child(doc.RootElement, "software"), "name")?.ToLowerInvariant() is "misskey" or "sharkey" or "cherrypick" or "firefish" or "calckey" or "foundkey" or "magnetar" or "iceshrimp";
        }
        catch (JsonException) { return false; }
    }

    // ───────────── ID と URL ─────────────

    public static string ItemId(string host, string note) => $"{note}@{host.ToLowerInvariant()}";

    public static bool IsValidId(string id) => ItemIdForm().IsMatch(id);

    /// <summary>ノートのページの URL から、作品の ID を読む。ノートのページでなければ null。</summary>
    public static string? IdFromUrl(Uri uri) => NotePath().Match(uri.AbsolutePath) is { Success: true } m && IsHost(uri.Host) ? ItemId(uri.Host, m.Groups[1].Value) : null;

    public static (string Note, string Host) Split(string id) => id.IndexOf('@') is > 0 and var at ? (id[..at], id[(at + 1)..]) : (id, "");

    public static string NoteUrl(string id) => Split(id) is var (note, host) ? $"https://{host}/notes/{note}" : "";

    /// <summary>作者のページ（ノートの ID を読んだサーバーと、作者のユーザー名・サーバー）。</summary>
    public sealed record UserPage(string Host, string Name, string? RemoteHost)
    {
        public string AccountId => $"{Name}@{RemoteHost ?? Host}".ToLowerInvariant();
        public string Url => $"https://{Host}/@{Name}{(RemoteHost is null ? "" : "@" + RemoteHost)}";
    }

    /// <summary>作者のページの URL（/@名前・/@名前@ほかのサーバー。後ろの /files なども可）を読む。</summary>
    public static UserPage? UserFromUrl(Uri uri)
    {
        if (!IsHost(uri.Host) || UserPath().Match(uri.AbsolutePath) is not { Success: true } m) return null;
        var (host, remote) = (uri.Host.ToLowerInvariant(), m.Groups[2].Success ? m.Groups[2].Value.ToLowerInvariant() : null);
        return new(host, m.Groups[1].Value, remote == host ? null : remote);
    }

    /// <summary>識別子「名前@サーバー」の人のページ。Misskey だと分かっていないサーバーの人（ほかの仕組みのこともある）は、misskey.io から見たページ。</summary>
    public static string UserUrl(string accountId) => accountId.Split('@') is [var name, var host] ? IsHost(host) ? $"https://{host}/@{name}" : $"{Home}@{accountId}" : "";

    // ───────────── API ─────────────

    /// <summary>API を読むために、見えないブラウザで開いておく軽いページ。</summary>
    public static string BlankPage(string host) => $"https://{host}/robots.txt";

    public static (string Path, object Body) UserApi(UserPage user) => ("users/show", new { username = user.Name, host = user.RemoteHost });

    /// <summary>ファイルの付いたノートを、新しい順に 100 件ずつ（untilId より前）。リノートは入れない。</summary>
    public static (string Path, object Body) NotesApi(string userId, string? untilId) => ("users/notes",
        untilId is null ? new { userId, withFiles = true, withRenotes = false, withReplies = false, withChannelNotes = false, limit = BatchSize }
        : new { userId, withFiles = true, withRenotes = false, withReplies = false, withChannelNotes = false, limit = BatchSize, untilId });

    public static (string Path, object Body) NoteApi(string noteId) => ("notes/show", new { noteId });

    /// <summary>
    /// ページの中から API を読むスクリプト（Promise。{ status, text } の JSON）。画面のスクリプトと同じく、ログインの印があれば付ける。
    /// 印はサーバーのページの中だけで使い、アプリには渡さない。
    /// </summary>
    public static string FetchScript(string path, object body) => """
        (async () => {
          let i;
          try { i = JSON.parse(localStorage.getItem('account') ?? 'null')?.token; } catch { }
          try {
            const r = await fetch('/api/' + __PATH__, { method: 'POST', credentials: 'omit', headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify({ ...__BODY__, ...(i ? { i } : {}) }) });
            return JSON.stringify({ status: r.status, text: await r.text(), signedIn: !!i });
          } catch (e) { return JSON.stringify({ status: 0, text: String(e), signedIn: !!i }); }
        })()
        """.Replace("__PATH__", JsonSerializer.Serialize(path)).Replace("__BODY__", JsonSerializer.Serialize(body));

    /// <summary>エラーの返事を、利用者に見せる文にする。</summary>
    public static MisskeyException Failure(int status, string text, bool signedIn)
    {
        var code = "";
        try { using var doc = JsonDocument.Parse(text); code = Text(Child(doc.RootElement, "error"), "code") ?? ""; }
        catch (JsonException) { }
        var login = signedIn ? "ログイン中のアカウントでは見られません。" : "ログインしないと見られません。Misskey の画面でログインしてから再試行してください。";
        return code switch
        {
            "NO_SUCH_NOTE" => new("ノートが見つかりません（削除されたか、見る権限がありません）。", unavailable: signedIn, loginRequired: !signedIn),
            "NO_SUCH_USER" => new("ユーザーが見つかりません。"),
            "FAILED_TO_RESOLVE_REMOTE_USER" => new("ほかのサーバーのユーザーを読めませんでした。そのユーザーのサーバーのページから試してください。"),
            "CONTENT_RESTRICTED_BY_USER" or "CONTENT_RESTRICTED_BY_SERVER" or "SIGNIN_REQUIRED" or "CREDENTIAL_REQUIRED" => new(login, loginRequired: true),
            _ when status == 0 => new("サーバーに接続できませんでした。"),
            _ when status is 401 or 403 => new(login, loginRequired: true),
            _ when status == 404 => new("このサーバーは Misskey ではないか、対応していない版です。"),
            _ when status >= 500 => new($"サーバー側のエラーです（{status}）。しばらく待ってから再試行してください。"),
            _ => new($"サーバーから読めませんでした（{status}{(code.Length > 0 ? " " + code : "")}）。"),
        };
    }

    /// <summary>users/show の返事の、ユーザーの ID と表示名。</summary>
    public static (string Id, string Name) ParseUser(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var id = Text(doc.RootElement, "id") ?? throw new MisskeyException("ユーザーの情報を読めませんでした。");
        return (id, Text(doc.RootElement, "name") is { Length: > 0 } name ? name : Text(doc.RootElement, "username") ?? id);
    }

    /// <summary>
    /// ノートの一覧（配列）か 1 つを読む。画像・動画のあるものだけを Posts に、続きを読むための最後のノートの ID を Last に入れる（ノートがなければ null）。
    /// Hidden は、ログインしていないために中身を見られなかったノートの数。
    /// </summary>
    public static (IReadOnlyList<SitePost> Posts, string? Last, int Hidden) ParseNotes(string json, string host)
    {
        using var doc = JsonDocument.Parse(json);
        var posts = new List<SitePost>();
        string? last = null;
        var hidden = 0;
        foreach (var note in doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [doc.RootElement])
        {
            if (Text(note, "id") is not { } id) continue;
            last = id;
            if (note.TryGetProperty("isHidden", out var h) && h.ValueKind == JsonValueKind.True) hidden++;
            if (ReadNote(note, id, host) is { } post) posts.Add(post);
        }
        return (posts, last, hidden);
    }

    static SitePost? ReadNote(JsonElement note, string id, string host)
    {
        if (!note.TryGetProperty("files", out var list) || list.ValueKind != JsonValueKind.Array) return null;
        var files = list.EnumerateArray().Select(FileOf).OfType<PostFile>().ToList();
        var user = Child(note, "user");
        if (files.Count == 0 || Text(user, "username") is not { } name || !ItemIdForm().IsMatch(ItemId(host, id))) return null;
        return new(Sources.Misskey, ItemId(host, id), $"https://{host}/notes/{id}", $"{name}@{Text(user, "host") ?? host}".ToLowerInvariant(),
            Text(user, "name") is { Length: > 0 } shown ? shown : name, string.Join(' ', new[] { Text(note, "cw"), Text(note, "text") }.Where(t => !string.IsNullOrWhiteSpace(t))),
            DateTimeOffset.TryParse(Text(note, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.UnixEpoch, files,
            list.EnumerateArray().Select(f => Text(f, "thumbnailUrl")).FirstOrDefault(t => t is not null));
    }

    static PostFile? FileOf(JsonElement file)
    {
        if (Text(file, "url") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != "https") return null;
        var type = Text(file, "type") ?? "";
        var isVideo = type.StartsWith("video/", StringComparison.Ordinal);
        if (!isVideo && !type.StartsWith("image/", StringComparison.Ordinal)) return null; // 音声・書類は取らない
        // サーバーが軽い形に変えて渡すことがあるので、種類より URL の拡張子を先に見る
        var path = Path.GetExtension(u.AbsolutePath).ToLowerInvariant();
        return new(url, Extensions.Contains(path) ? path == ".jpeg" ? ".jpg" : path : type switch
        {
            "image/png" or "image/apng" => ".png",
            "image/gif" => ".gif",
            "image/webp" => ".webp",
            "image/avif" => ".avif",
            "video/webm" => ".webm",
            "video/quicktime" => ".mov",
            _ => isVideo ? ".mp4" : ".jpg",
        }, isVideo);
    }

    static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp", ".mp4", ".webm", ".mov", ".m4v"];

    static JsonElement? Child(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    static string? Text(JsonElement? e, string name) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    const string Named = @"(?:[a-z0-9-]+\.)*[a-z0-9-]*misskey[a-z0-9-]*(?:\.[a-z0-9-]+)+";

    [GeneratedRegex("^" + Named + "$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedMisskey();

    [GeneratedRegex(@"^[a-z0-9-]+(?:\.[a-z0-9-]+)+$", RegexOptions.IgnoreCase)]
    private static partial Regex HostName();

    [GeneratedRegex(@"^/@([A-Za-z0-9_](?:[A-Za-z0-9_.-]*[A-Za-z0-9_])?)(?:@([A-Za-z0-9.-]+\.[A-Za-z0-9-]+))?(?:/[a-z-]*)?/?$")]
    private static partial Regex UserPath();

    [GeneratedRegex(@"^/notes/([0-9A-Za-z]{8,32})(?:/[a-z-]*)?/?$")]
    private static partial Regex NotePath();

    [GeneratedRegex(@"^[0-9A-Za-z]{8,32}@[a-z0-9-]+(?:\.[a-z0-9-]+)+$")]
    private static partial Regex ItemIdForm();
}
