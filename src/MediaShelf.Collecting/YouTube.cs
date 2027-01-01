using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

public sealed class YouTubeApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>YouTube Data API v3 playlistItems.list（設計書§3：50件ずつ nextPageToken で末尾まで）。</summary>
public sealed class YouTubeClient(HttpClient http, string apiKey)
{
    const int MaxPages = 400; // 20,000件。トークンが循環した場合の安全弁

    public async Task<IReadOnlyList<PlaylistEntry>> GetPlaylistItemsAsync(string playlistId, IProgress<string>? progress, CancellationToken ct = default)
    {
        var list = new List<PlaylistEntry>();
        var seen = new HashSet<(string, int?)>();
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        string? token = null;
        int pages = 0;
        do
        {
            if (++pages > MaxPages) throw new InvalidOperationException("ページ数が上限を超えました。");
            var url = "https://www.googleapis.com/youtube/v3/playlistItems?part=snippet,status&maxResults=50&playlistId="
                + Uri.EscapeDataString(playlistId) + "&key=" + Uri.EscapeDataString(apiKey);
            if (token != null) url += "&pageToken=" + Uri.EscapeDataString(token);
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new YouTubeApiException((int)response.StatusCode, DescribeError((int)response.StatusCode, body));
            var page = new List<PlaylistEntry>();
            token = ParsePage(body, page);
            var added = AddNew(page, list, seen);
            progress?.Report($"{list.Count}本を読み込み済み");
            // API が同じページや空のページを次々に返し続けることがある（nextPageToken が終わらない）。
            // 新しい動画が1本もないページが来た、または一度使ったトークンが戻ってきたら、そこで末尾とみなす
            if (added == 0 || token != null && !tokens.Add(token)) break;
        } while (token != null);
        return await AddDurationsAsync(list, progress, ct);
    }

    /// <summary>
    /// videos.list（contentDetails）で動画の長さを足す（2026-11-15 ユーザー希望「動画の時間も保存して各動画のサムネイル右下においてほしい」）。
    /// 50本で1ユニット。取れなくても再生リストの確認は止めない（長さなしで返す）。
    /// </summary>
    async Task<IReadOnlyList<PlaylistEntry>> AddDurationsAsync(List<PlaylistEntry> list, IProgress<string>? progress, CancellationToken ct)
    {
        var durations = new Dictionary<string, int>(StringComparer.Ordinal);
        var ids = list.Where(e => e.IsAvailable).Select(e => e.VideoId).Distinct().ToList();
        try
        {
            foreach (var chunk in ids.Chunk(50))
            {
                var url = "https://www.googleapis.com/youtube/v3/videos?part=contentDetails&maxResults=50&id="
                    + Uri.EscapeDataString(string.Join(',', chunk)) + "&key=" + Uri.EscapeDataString(apiKey);
                using var response = await http.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode) break;
                ParseDurations(await response.Content.ReadAsStringAsync(ct), durations);
                progress?.Report($"動画の長さを読み込み中 {Math.Min(ids.Count, durations.Count)} / {ids.Count}本");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested)) { } // 時間切れも、長さなしで返す
        return list.Select(e => durations.TryGetValue(e.VideoId, out var d) ? e with { DurationSec = d } : e).ToList();
    }

    /// <summary>videos.list の contentDetails.duration（ISO 8601 の PT1H2M3S）を秒にする。</summary>
    public static void ParseDurations(string json, Dictionary<string, int> into)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items)) return;
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var id) || id.GetString() is not { Length: > 0 } vid) continue;
            if (!item.TryGetProperty("contentDetails", out var cd) || !cd.TryGetProperty("duration", out var du) || du.GetString() is not { } text) continue;
            try
            {
                var seconds = (int)System.Xml.XmlConvert.ToTimeSpan(text).TotalSeconds;
                if (seconds > 0) into[vid] = seconds; // 配信中などは P0D（0秒）
            }
            catch (FormatException) { }
        }
    }

    /// <summary>まだ読んでいない項目（動画IDと位置の組）だけを足す。戻り値は足した数。</summary>
    public static int AddNew(IEnumerable<PlaylistEntry> page, List<PlaylistEntry> into, HashSet<(string, int?)> seen)
    {
        int n = 0;
        foreach (var e in page)
            if (seen.Add((e.VideoId, e.Position))) { into.Add(e); n++; }
        return n;
    }

    /// <summary>playlists.list で、再生リストのタイトル・チャンネル・サムネイル・動画数を取る（50件で1ユニット）。</summary>
    public async Task<IReadOnlyList<PlaylistMeta>> GetPlaylistMetaAsync(IEnumerable<string> playlistIds, CancellationToken ct = default)
    {
        var result = new List<PlaylistMeta>();
        foreach (var chunk in playlistIds.Distinct().Chunk(50))
        {
            var url = "https://www.googleapis.com/youtube/v3/playlists?part=snippet,contentDetails&maxResults=50&id="
                + Uri.EscapeDataString(string.Join(",", chunk)) + "&key=" + Uri.EscapeDataString(apiKey);
            using var response = await http.GetAsync(url, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new YouTubeApiException((int)response.StatusCode, DescribeError((int)response.StatusCode, body));
            result.AddRange(ParsePlaylists(body));
        }
        return result;
    }

    public static IEnumerable<PlaylistMeta> ParsePlaylists(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<PlaylistMeta>();
        if (!doc.RootElement.TryGetProperty("items", out var items)) return list;
        foreach (var item in items.EnumerateArray())
        {
            var id = item.TryGetProperty("id", out var i) ? i.GetString() : null;
            if (string.IsNullOrEmpty(id)) continue;
            string? title = null, channel = null, thumb = null;
            int? count = null;
            if (item.TryGetProperty("snippet", out var sn))
            {
                title = sn.TryGetProperty("title", out var t) ? t.GetString() : null;
                channel = sn.TryGetProperty("channelTitle", out var ch) ? ch.GetString() : null;
                if (sn.TryGetProperty("thumbnails", out var th))
                    foreach (var size in new[] { "medium", "high", "default" })
                        if (th.TryGetProperty(size, out var s) && s.TryGetProperty("url", out var u)) { thumb = u.GetString(); break; }
            }
            if (item.TryGetProperty("contentDetails", out var cd) && cd.TryGetProperty("itemCount", out var n) && n.TryGetInt32(out var c))
                count = c;
            list.Add(new(id, title, channel, thumb, count));
        }
        return list;
    }

    /// <summary>1ページ分を読み、次ページのトークンを返す。</summary>
    public static string? ParsePage(string json, List<PlaylistEntry> into)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("items", out var items))
            foreach (var item in items.EnumerateArray())
            {
                if (!item.TryGetProperty("snippet", out var sn)) continue;
                if (!sn.TryGetProperty("resourceId", out var res) || !res.TryGetProperty("videoId", out var vid)) continue;
                var id = vid.GetString();
                if (string.IsNullOrEmpty(id)) continue;
                var title = sn.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                int? position = sn.TryGetProperty("position", out var p) && p.TryGetInt32(out var pos) ? pos : null;
                string status = item.TryGetProperty("status", out var st) && st.TryGetProperty("privacyStatus", out var ps)
                    ? ps.GetString() ?? "unknown" : "unknown";
                // 削除済みの動画は仮のタイトルになり、公開状態も付かない（同じタイトルの公開動画を取り違えないよう両方を見る）
                if (title == "Deleted video" && status is not ("public" or "unlisted")) status = "deleted";
                into.Add(new(id, title, position, status));
            }
        return root.TryGetProperty("nextPageToken", out var next) ? next.GetString() : null;
    }

    static string DescribeError(int status, string body)
    {
        string? reason = null, message = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var err = doc.RootElement.GetProperty("error");
            message = err.TryGetProperty("message", out var m) ? m.GetString() : null;
            if (err.TryGetProperty("errors", out var es) && es.GetArrayLength() > 0 && es[0].TryGetProperty("reason", out var r))
                reason = r.GetString();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return reason switch
        {
            "playlistNotFound" => "再生リストが見つからないか、非公開です。",
            "quotaExceeded" or "dailyLimitExceeded" => "APIの1日の利用上限に達しました。",
            "keyInvalid" => "APIキーが無効です。",
            "accessNotConfigured" => "このAPIキーで YouTube Data API v3 が有効になっていません。",
            "playlistItemsNotAccessible" => "このリストを読む権限がありません。",
            _ => $"API応答 {status}" + (message is null ? "" : $"：{message}"),
        };
    }
}

public static class PlaylistInput
{
    /// <summary>再生リストのIDまたは list= を含むURL。</summary>
    public static bool TryParse(string text, out string id, out string? error)
    {
        id = "";
        error = null;
        text = text.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&'))
                if (pair.StartsWith("list=", StringComparison.Ordinal))
                {
                    id = Uri.UnescapeDataString(pair[5..]);
                    if (Sources.IsValidId(Sources.YouTube, id)) return true;
                }
            error = "URLに再生リストの list パラメータがありません：" + text;
            return false;
        }
        if (Sources.IsValidId(Sources.YouTube, text)) { id = text; return true; }
        error = "再生リストのIDまたはURLとして認識できません：" + text;
        return false;
    }
}

/// <summary>1本の動画の URL（watch?v= / youtu.be / shorts / live / embed）か、11文字の動画ID。</summary>
public static partial class VideoInput
{
    /// <summary>
    /// 動画として読めれば true。list= を含む URL は再生リストとして扱うので false（<see cref="PlaylistInput"/> に任せる）。
    /// </summary>
    public static bool TryParse(string text, out string id)
    {
        id = "";
        text = text.Trim();
        if (VideoId().IsMatch(text)) { id = text; return true; }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return false;
        var host = uri.Host.ToLowerInvariant();
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        if (query.Any(p => p.StartsWith("list=", StringComparison.Ordinal))) return false;

        string? candidate = null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (host is "youtu.be" or "www.youtu.be")
            candidate = segments.FirstOrDefault();
        else if (host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal) || host == "youtube-nocookie.com" || host.EndsWith(".youtube-nocookie.com", StringComparison.Ordinal))
        {
            if (segments is ["watch"])
                candidate = query.Where(p => p.StartsWith("v=", StringComparison.Ordinal)).Select(p => Uri.UnescapeDataString(p[2..])).FirstOrDefault();
            else if (segments is [var kind, var v, ..] && kind is "shorts" or "live" or "embed" or "v")
                candidate = v;
        }
        if (candidate is null || !VideoId().IsMatch(candidate)) return false;
        id = candidate;
        return true;
    }

    /// <summary>
    /// 探す言葉ではなく、動画か再生リストの ID だけが並んでいるか。英語の単語も ID と同じ字なので、動画は数字・記号・途中の大文字の混じるもの、
    /// 再生リストは「PL」などで始まる長いものだけを ID とみなす。
    /// </summary>
    public static bool IsIds(string text) =>
        text.Split([' ', '\t', '\r', '\n', '　'], StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } parts && parts.All(p => VideoId().IsMatch(p) && Mixed().IsMatch(p) || ListId().IsMatch(p));

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoId();

    [GeneratedRegex("[0-9_-]|[a-z][A-Z]")]
    private static partial Regex Mixed();

    [GeneratedRegex("^(?:PL|UU|LL|FL|OL|RD)[A-Za-z0-9_-]{14,}$")]
    private static partial Regex ListId();
}

public static class ArchiveFile
{
    /// <summary>yt-dlp の --download-archive 形式（"youtube 動画ID"）から YouTube の動画IDを読む。ファイルは書き換えない。</summary>
    public static HashSet<string> ReadYouTubeIds(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("archive.txt が見つかりません：" + path, path);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path))
        {
            var f = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 2 && f[0].Equals(Sources.YouTube, StringComparison.OrdinalIgnoreCase)) ids.Add(f[1]);
        }
        return ids;
    }

    /// <summary>MediaPick の保存履歴（yt-dlp の --download-archive 形式）に動画IDを書き足す。既にあるIDは書かない。戻り値は書いた数。</summary>
    public static int AppendYouTubeIds(string path, IEnumerable<string> ids)
    {
        var known = File.Exists(path) ? ReadYouTubeIds(path) : new HashSet<string>(StringComparer.Ordinal);
        var add = ids.Where(id => Sources.IsValidId(Sources.YouTube, id) && known.Add(id)).ToList();
        if (add.Count == 0) return 0;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sb = new System.Text.StringBuilder();
        // 最後の行が改行で終わっていなければ、つなげて書かないよう改行を足す
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            using var fs = File.OpenRead(path);
            fs.Seek(-1, SeekOrigin.End);
            if (fs.ReadByte() != '\n') sb.Append('\n');
        }
        foreach (var id in add) sb.Append(Sources.YouTube).Append(' ').Append(id).Append('\n');
        File.AppendAllText(path, sb.ToString(), new System.Text.UTF8Encoding(false));
        return add.Count;
    }
}

public sealed record PlaylistOutcome(string PlaylistId, bool Success, int NewCount, int SavableCount, string? Error);

/// <summary>差分確認の進み具合。Done 件が終わり、いま PlaylistId（null なら全部終わった）を取得中。</summary>
public sealed record SyncProgress(int Done, int Total, string? PlaylistId, int Failed);

public sealed record PlaylistSyncReport(IReadOnlyList<PlaylistOutcome> Lists, IReadOnlyList<YouTubeCandidate> Candidates, string Result);

public static class PlaylistSync
{
    /// <summary>登録したリストを順に同期する。1リストの失敗でほかのリストは止めない。</summary>
    /// <param name="only">指定すれば、このIDのリストだけを同期する（ほかのリストの記録はそのまま）。</param>
    public static async Task<PlaylistSyncReport> RunAsync(
        Store store, Func<string, CancellationToken, Task<IReadOnlyList<PlaylistEntry>>> fetch,
        IReadOnlySet<string> archive, CancellationToken ct = default, IProgress<SyncProgress>? progress = null,
        IReadOnlyCollection<string>? only = null)
    {
        var run = store.StartSyncRun(Sources.YouTube);
        var outcomes = new List<PlaylistOutcome>();
        var lists = store.GetPlaylists().Where(l => only is null || only.Contains(l.Id)).ToList();
        int index = 0;
        foreach (var list in lists)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                progress?.Report(new(index, lists.Count, list.Id, outcomes.Count(o => !o.Success)));
                var entries = await fetch(list.Id, ct);
                var (fresh, savable) = store.ApplyPlaylistSnapshot(list.Id, entries, archive);
                outcomes.Add(new(list.Id, true, fresh, savable, null));
            }
            catch (Exception ex) when (ex is HttpRequestException or YouTubeApiException or YtDlpException or JsonException
                                           or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                var message = ex is TaskCanceledException ? "通信がタイムアウトしました。"
                    : ex is HttpRequestException ? "通信に失敗しました：" + ex.Message : ex.Message;
                store.RecordPlaylistFailure(list.Id, message);
                outcomes.Add(new(list.Id, false, 0, 0, message));
            }
            finally
            {
                index++;
            }
        }
        progress?.Report(new(lists.Count, lists.Count, null, outcomes.Count(o => !o.Success)));
        int failed = outcomes.Count(o => !o.Success);
        var result = failed == 0 ? "complete" : failed == outcomes.Count ? "failed" : "partial";
        store.FinishSyncRun(run, result, failed == 0 ? null : $"{failed}件のリストで失敗");
        return new(outcomes, store.GetYouTubeCandidates(archive), result);
    }
}
