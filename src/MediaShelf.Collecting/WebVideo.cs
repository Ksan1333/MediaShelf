using System.Security.Cryptography;
using System.Text;

namespace MediaShelf.Collecting;

/// <summary>
/// 「URL から保存」：任意のサイトの動画ページを保存する。まず yt-dlp に URL をそのまま渡し（多くのサイトに対応）、
/// 対応していなければ見えないブラウザでページを開いて動画の通信を拾う（<see cref="StreamCapture"/>）。
/// 保存先は「保存先\web\タイトル [web-ID].mp4」。ID は URL から作る。
/// </summary>
public static class WebVideo
{
    /// <summary>保存できる URL か（http / https）。前後の空白は除いてから渡す。</summary>
    public static bool IsValidUrl(string? text, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return false;
        url = u.ToString();
        return true;
    }

    /// <summary>URL ごとの作品ID（16 桁の16進数）。末尾の # 以降は同じページとして扱う。</summary>
    public static string IdFor(string url)
    {
        var key = url.Split('#')[0].Trim();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16].ToLowerInvariant();
    }

    public static bool IsValidId(string id) => id.Length == 16 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>yt-dlp に URL をそのまま渡して保存する引数。</summary>
    public static List<string> BuildArguments(string url, string id, string folder, string? ffmpegPath, string? cookiesFile) =>
    [
        "--newline", "--no-warnings", "--encoding", "utf-8", "--progress",
        "--progress-template", $"download:{YtDlpDownload.ProgressPrefix} %(progress._percent_str)s|%(progress._total_bytes_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
        "--print", $"after_move:{YtDlpDownload.FilePrefix} %(filepath)s",
        "--print", $"before_dl:{YtDlpDownload.TitlePrefix} %(title)s",
        "--no-playlist", "-f", "bv*+ba/b", "--merge-output-format", "mp4",
        .. string.IsNullOrEmpty(ffmpegPath) ? Array.Empty<string>()
            : ["--ffmpeg-location", ffmpegPath, "--postprocessor-args", YtDlpDownload.NoFastStartArgs],
        .. string.IsNullOrEmpty(cookiesFile) ? Array.Empty<string>() : ["--cookies", cookiesFile],
        "-P", folder,
        // タイトルは長すぎるとファイル名にできないので 150 バイトで切る。Windows で使えない文字は yt-dlp が置き換える
        "-o", $"%(title).150B [web-{id}].%(ext)s",
        url,
    ];
}
