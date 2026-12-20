using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>
/// APIキーを使わずに、yt-dlp（--flat-playlist -J）で再生リストの中身と情報を読む。
/// 動画そのものはダウンロードしない。
/// </summary>
public sealed class YtDlpPlaylistClient(string exePath)
{
    static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);
    const string PrintFormat = "%(id)s\t%(availability)s\t%(duration)s\t%(title)s";

    /// <summary>
    /// 再生リストの全動画を読む。1本ごとに1行出力させ、<paramref name="progress"/> に読み込んだ本数を流す。
    /// </summary>
    public async Task<IReadOnlyList<PlaylistEntry>> GetPlaylistItemsAsync(string playlistId, IProgress<string>? progress, CancellationToken ct = default)
    {
        var entries = new List<PlaylistEntry>();
        await RunAsync(["--flat-playlist", "--print", PrintFormat], playlistId, line =>
        {
            if (ParsePrintLine(line, entries.Count) is { } e)
            {
                entries.Add(e);
                if (entries.Count == 1 || entries.Count % 10 == 0) progress?.Report($"{entries.Count}本を読み込み済み");
            }
        }, ct);
        progress?.Report($"{entries.Count}本を読み込み済み");
        return entries;
    }

    /// <summary>タイトル・チャンネル・サムネイル・動画数だけを読む（先頭1件だけ取得するので速い）。</summary>
    public async Task<IReadOnlyList<PlaylistMeta>> GetPlaylistMetaAsync(IEnumerable<string> playlistIds, CancellationToken ct = default)
    {
        var list = new List<PlaylistMeta>();
        foreach (var id in playlistIds.Distinct())
        {
            var json = new StringBuilder();
            try
            {
                await RunAsync(["--flat-playlist", "-J", "--playlist-items", "1"], id, line => json.AppendLine(line), ct);
                list.Add(ParseFlatPlaylist(json.ToString(), id).Meta);
            }
            catch (Exception ex) when (ex is YtDlpException or JsonException) { /* 見つからない・非公開のリストは情報なしとして扱う */ }
        }
        return list;
    }

    /// <summary>"ID\t公開状態\t長さ（秒）\tタイトル" の1行を読む（長さのない "ID\t公開状態\tタイトル" も読む）。</summary>
    public static PlaylistEntry? ParsePrintLine(string line, int position)
    {
        var parts = line.Split('\t', 4);
        if (parts.Length < 3 || !System.Text.RegularExpressions.Regex.IsMatch(parts[0], "^[A-Za-z0-9_-]{11}$")) return null;
        int? duration = null;
        if (parts.Length == 4)
        {
            if (double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0)
                duration = (int)Math.Round(d);
            else if (parts[2] != "NA") parts = [parts[0], parts[1], parts[2] + "\t" + parts[3]]; // 長さのない形（タイトルにタブ）
        }
        var title = parts[^1];
        var status = title switch
        {
            "[Private video]" => "private",
            "[Deleted video]" => "deleted",
            _ => parts[1] switch
            {
                "unlisted" => "unlisted",
                "private" or "needs_auth" or "subscriber_only" or "premium_only" => "private",
                _ => "public",
            },
        };
        return new(parts[0], title, position, status, duration);
    }

    async Task RunAsync(string[] args, string playlistId, Action<string> onLine, CancellationToken ct)
    {
        if (!File.Exists(exePath)) throw new YtDlpException("yt-dlp が見つかりません：" + exePath);
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true, // コマンドプロンプトの窓を出さない
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var a in args.Concat(["--no-warnings", "--encoding", "utf-8"])) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("https://www.youtube.com/playlist?list=" + Uri.EscapeDataString(playlistId));

        using var process = Process.Start(psi) ?? throw new YtDlpException("yt-dlp を起動できませんでした。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var kill = timeout.Token.Register(() => { try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException) { } });

        var lastError = "";
        var stderr = Task.Run(async () =>
        {
            string? l;
            while ((l = await process.StandardError.ReadLineAsync()) != null)
                if (l.StartsWith("ERROR:", StringComparison.Ordinal)) lastError = l[6..].Trim();
        });
        string? line;
        while ((line = await process.StandardOutput.ReadLineAsync()) != null)
        {
            if (line.Length == 0) continue;
            onLine(line);
        }
        await stderr;
        await process.WaitForExitAsync(CancellationToken.None);
        ct.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested) throw new YtDlpException("yt-dlp が時間内に終わりませんでした。");
        // 失敗時は終了コードが 0 以外になる（-J のときは "null" だけが出る）
        if (process.ExitCode != 0) throw new YtDlpException(Describe(lastError));
    }

    static string Describe(string error) =>
        error.Contains("not exist", StringComparison.OrdinalIgnoreCase) || error.Contains("HTTP Error 400", StringComparison.OrdinalIgnoreCase)
            || error.Contains("HTTP Error 404", StringComparison.OrdinalIgnoreCase)
            ? "再生リストが見つからないか、非公開です。"
        : error.Contains("private", StringComparison.OrdinalIgnoreCase) ? "非公開の再生リストです。"
        : error.Length > 0 ? "yt-dlp：" + error
        : "yt-dlp で再生リストを読めませんでした。";

    /// <summary>yt-dlp -J --flat-playlist の出力を読む。</summary>
    public static (PlaylistMeta Meta, IReadOnlyList<PlaylistEntry> Entries) ParseFlatPlaylist(string json, string playlistId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var entries = new List<PlaylistEntry>();
        if (root.TryGetProperty("entries", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            int position = 0;
            foreach (var e in items.EnumerateArray())
            {
                var id = Str(e, "id");
                if (string.IsNullOrEmpty(id)) { position++; continue; }
                var title = Str(e, "title") ?? "";
                var status = title switch
                {
                    "[Private video]" => "private",
                    "[Deleted video]" => "deleted",
                    _ => Str(e, "availability") switch
                    {
                        "unlisted" => "unlisted",
                        "private" or "needs_auth" or "subscriber_only" or "premium_only" => "private",
                        _ => "public",
                    },
                };
                entries.Add(new(id, title, position++, status));
            }
        }

        string? thumb = null;
        if (root.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
        {
            // 幅 320〜480 程度のものを優先し、なければ最後（最大）のもの
            foreach (var t in thumbs.EnumerateArray())
            {
                var url = Str(t, "url");
                if (url is null) continue;
                if (t.TryGetProperty("width", out var w) && w.TryGetInt32(out var width) && width is >= 320 and <= 480) { thumb = url; break; }
                thumb = url;
            }
        }
        int? count = root.TryGetProperty("playlist_count", out var c) && c.TryGetInt32(out var n) ? n : null;
        var meta = new PlaylistMeta(Str(root, "id") ?? playlistId, Str(root, "title"),
            Str(root, "channel") ?? Str(root, "uploader"), thumb, count);
        return (meta, entries);
    }
}

public sealed class YtDlpException(string message) : Exception(message);
