using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>Netscape 形式の cookies.txt の1行分。</summary>
/// <param name="Expires">有効期限（UNIX 秒）。セッション cookie は 0。</param>
public sealed record NetscapeCookie(string Domain, string Path, bool Secure, bool HttpOnly, long Expires, string Name, string Value);

/// <summary>
/// X（Twitter）の投稿の動画を yt-dlp で保存するときの引数・cookie・エラーの扱い。
/// 保存先は「保存先\x\ユーザー名\yyyymmdd-投稿ID_番号.拡張子」（動画が1本なら番号なし）。
/// </summary>
public static partial class XDownload
{
    /// <summary>投稿の URL（x.com / twitter.com）。</summary>
    public static string StatusUrl(string tweetId) => $"https://x.com/i/status/{tweetId}";

    /// <summary>
    /// ファイル名のテンプレート。投稿者の表示名（なければユーザーID）のフォルダを作り、日付と投稿IDで名前を付ける。
    /// 動画が複数ある投稿は yt-dlp が再生リストとして扱うので、playlist_index を番号にする。
    /// （動画ごとの id はメディアのIDで投稿IDとは違うので、投稿IDはそのまま書き込む）
    /// 登録した作者の投稿は作者のフォルダに入れるので、ユーザー名のフォルダは作らない（userFolder: false）。
    /// </summary>
    public static string Template(string tweetId, bool userFolder = true) =>
        (userFolder ? "%(uploader,uploader_id|unknown)s/" : "") + $"%(upload_date|00000000)s-{tweetId}%(playlist_index&_{{}}|)s.%(ext)s";

    public static List<string> BuildArguments(string tweetId, string folder, string? ffmpegPath, string? cookiesFile, bool userFolder = true) =>
    [
        "--newline", "--no-warnings", "--encoding", "utf-8", "--progress",
        "--progress-template", $"download:{YtDlpDownload.ProgressPrefix} %(progress._percent_str)s|%(progress._total_bytes_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
        "--print", $"after_move:{YtDlpDownload.FilePrefix} %(filepath)s",
        "--print", $"before_dl:{YtDlpDownload.TitlePrefix} %(title)s",
        "-f", "bv*+ba/b", "--merge-output-format", "mp4",
        "--sleep-requests", "1",
        .. string.IsNullOrEmpty(ffmpegPath) ? Array.Empty<string>()
            : ["--ffmpeg-location", ffmpegPath, "--embed-thumbnail", "--convert-thumbnails", "jpg",
               "--postprocessor-args", YtDlpDownload.NoFastStartArgs],
        .. string.IsNullOrEmpty(cookiesFile) ? Array.Empty<string>() : ["--cookies", cookiesFile],
        "-P", folder,
        "-o", Template(tweetId, userFolder),
        StatusUrl(tweetId),
    ];

    /// <summary>ログイン済みか（X は auth_token cookie があればログイン中）。</summary>
    public static bool IsLoggedIn(IEnumerable<NetscapeCookie> cookies) =>
        cookies.Any(c => c.Name == "auth_token" && c.Value.Length > 0);

    /// <summary>
    /// yt-dlp に渡す cookies.txt の中身。タブ・改行を含む cookie は形式が壊れるので入れない。
    /// HttpOnly の cookie は「#HttpOnly_」を付ける（yt-dlp はこれを読める）。
    /// </summary>
    public static string ToNetscape(IEnumerable<NetscapeCookie> cookies)
    {
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
        foreach (var c in cookies)
        {
            if (new[] { c.Domain, c.Path, c.Name, c.Value }.Any(s => s.IndexOfAny(['\t', '\r', '\n']) >= 0) || c.Domain.Length == 0 || c.Name.Length == 0)
                continue;
            sb.Append(c.HttpOnly ? "#HttpOnly_" : "").Append(c.Domain).Append('\t')
              .Append(c.Domain.StartsWith('.') ? "TRUE" : "FALSE").Append('\t')
              .Append(c.Path.Length > 0 ? c.Path : "/").Append('\t')
              .Append(c.Secure ? "TRUE" : "FALSE").Append('\t')
              .Append(Math.Max(0, c.Expires).ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(c.Name).Append('\t').Append(c.Value).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>yt-dlp の X のエラーを、種類の判定と日本語の説明に置き換える。</summary>
    public static YtDlpFailure Classify(string error, bool loggedIn)
    {
        var text = Prefix().Replace(error.Trim(), "");
        bool Has(string s) => text.Contains(s, StringComparison.OrdinalIgnoreCase);

        if (DiskSpace.IsDiskFullMessage(text))
            return new(YtDlpFailureKind.Other, "保存先の空き容量が足りません。空きを作ってから再試行してください");
        if (Has("No video could be found") || Has("no video formats") || Has("No video formats found"))
            return new(YtDlpFailureKind.Unavailable, "この投稿には保存できる動画がありません（画像だけ・外部リンクだけの投稿など）");
        if (Has("suspended"))
            return new(YtDlpFailureKind.Unavailable, "投稿者のアカウントが凍結されています", Deleted: true);
        if (Has("does not exist") || Has("has been deleted") || Has("was deleted") || Has("Tweet unavailable") || Has("is unavailable"))
            return loggedIn
                ? new(YtDlpFailureKind.Unavailable, "投稿が見つかりません（削除されたか、見る権限がありません）")
                : new(YtDlpFailureKind.LoginRequired, "投稿が見つかりません。削除されたか、ログインが必要です（X タブでログインしてから再試行してください）");
        if (Has("NSFW") || Has("sensitive") || Has("age-restricted") || Has("authentication") || Has("log in") || Has("login") || Has("protected"))
            return new(YtDlpFailureKind.LoginRequired, loggedIn
                ? "ログイン中のアカウントでは見られない投稿です（鍵アカウント・センシティブ表示の設定など）"
                : "ログインが必要な投稿です。X タブでログインしてから再試行してください");
        if (Has("429") || Has("Too Many Requests") || Has("rate limit") || Has("Rate limit"))
            return new(YtDlpFailureKind.Blocked, "X から一時的に制限されています（アクセスが多すぎます）。しばらくおいてから「再開」してください");
        if (Has("Unable to download") || Has("getaddrinfo") || Has("timed out") || Has("Connection") || Has("network"))
            return new(YtDlpFailureKind.Other, "通信エラーです。接続を確認して再試行してください（" + text + "）");
        if (Has("ffmpeg") || Has("ffprobe"))
            return new(YtDlpFailureKind.Other, "ffmpeg が見つからないか、処理に失敗しました。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」を試してください（" + text + "）");
        return new(YtDlpFailureKind.Other, text);
    }

    /// <summary>先頭の「[twitter] 123: 」を取り除く。</summary>
    [GeneratedRegex(@"^\[[^\]]+\]\s*[\w-]+:\s*")]
    private static partial Regex Prefix();
}
