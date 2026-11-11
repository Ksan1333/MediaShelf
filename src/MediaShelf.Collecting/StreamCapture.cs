using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>見つけた動画の通信の種類。HLS（m3u8）を最優先にする。</summary>
public enum StreamKind { None, Mp4, Dash, Hls }

/// <summary>見えないブラウザで拾った動画の通信 1 件。</summary>
/// <param name="Referer">その通信を出したページ（プレーヤーの埋め込み元）。配信元は Referer を確かめることが多い。</param>
public sealed record CapturedStream(string Url, StreamKind Kind, string? Referer);

/// <summary>
/// 見えないブラウザでページを開いてプレーヤーを動かし（音なし・画面外）、プレーヤーが読みに行く動画の URL
/// （HLS の m3u8・DASH の mpd・mp4）を拾って yt-dlp で保存するための部品。「URL から保存」と登録したサイトで使う。
/// </summary>
public static partial class StreamCapture
{
    /// <summary>
    /// 動画の通信か。.ts / .m4s などの断片や字幕は除く。contentType は分かれば渡す（拡張子のない m3u8 を拾うため）。
    /// </summary>
    public static StreamKind Classify(string url, string? contentType = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return StreamKind.None;
        var path = u.AbsolutePath.ToLowerInvariant();
        var type = (contentType ?? "").ToLowerInvariant();
        if (AdPath().IsMatch(path)) return StreamKind.None;
        if (path.EndsWith(".m3u8") || type.Contains("mpegurl")) return StreamKind.Hls;
        if (path.EndsWith(".mpd") || type.Contains("dash+xml")) return StreamKind.Dash;
        if (path.EndsWith(".mp4") || type.StartsWith("video/mp4")) return StreamKind.Mp4;
        return StreamKind.None;
    }

    /// <summary>
    /// 拾った通信から保存に使うものを選ぶ。HLS → DASH → mp4 の順。HLS は画質の一覧（master）を優先し、
    /// なければ最初に拾ったもの（yt-dlp は master なら最高画質を選ぶ）。
    /// </summary>
    public static CapturedStream? PickBest(IReadOnlyList<CapturedStream> captured) => Ranked(captured).FirstOrDefault();

    /// <summary>保存を試す順（HLS → DASH → mp4。同じ種類なら画質の一覧（master）、次に拾った順）。</summary>
    public static List<CapturedStream> Ranked(IReadOnlyList<CapturedStream> captured) =>
        captured.Select((c, i) => (c, i)).Where(x => x.c.Kind != StreamKind.None)
            .OrderByDescending(x => x.c.Kind).ThenByDescending(x => MasterName().IsMatch(x.c.Url)).ThenBy(x => x.i)
            .Select(x => x.c).ToList();

    /// <summary>
    /// 動画のプレーヤーらしいページか（拾えなかったとき yt-dlp に直接渡してみる候補）。広告・Google の部品（reCAPTCHA など）は除く。
    /// </summary>
    public static bool IsPlayerCandidate(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && !IsLikelyAd(url)
        && !NotPlayerHost().IsMatch(u.Host);

    /// <summary>
    /// 広告の枠から出た通信か。埋め込み元のページが広告の大きさ（300x250 など）や、広告・計測のサイトなら広告とみなす。
    /// （広告の生配信を本編と間違えて、終わらない録画になったことがあるため）
    /// </summary>
    public static bool IsLikelyAd(string? referer)
    {
        if (!Uri.TryCreate(referer, UriKind.Absolute, out var u)) return false;
        return AdHost().IsMatch(u.Host) || AdSize().IsMatch(u.AbsolutePath) || AdPath().IsMatch(u.AbsolutePath.ToLowerInvariant());
    }

    /// <summary>
    /// 拾った動画を yt-dlp で保存する引数。target は保存するファイルのパス（拡張子は yt-dlp が決める。HLS は mp4 にまとめる）。
    /// HLS の結合には ffmpeg が要る。
    /// </summary>
    public static List<string> BuildArguments(CapturedStream stream, string target, string ffmpegPath, string? userAgent, string? cookiesFile)
    {
        var folder = Path.GetDirectoryName(target) ?? ".";
        // 出力名の % は yt-dlp のテンプレートとして読まれるので %% にする
        var name = Path.GetFileNameWithoutExtension(target).Replace("%", "%%");
        var args = new List<string>
        {
            "--newline", "--no-warnings", "--encoding", "utf-8", "--progress",
            "--progress-template", $"download:{YtDlpDownload.ProgressPrefix} %(progress._percent_str)s|%(progress._total_bytes_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
            "--print", $"after_move:{YtDlpDownload.FilePrefix} %(filepath)s",
            "--no-playlist", "--concurrent-fragments", "4",
            // 生配信（ライブ配信の広告など）は終わらないので保存しない。飛ばしたときはファイルが出ない
            "--match-filter", "!is_live",
            "--ffmpeg-location", ffmpegPath, "--merge-output-format", "mp4", "--remux-video", "mp4",
            "--postprocessor-args", YtDlpDownload.NoFastStartArgs,
        };
        if (stream.Referer is { } referer && Uri.TryCreate(referer, UriKind.Absolute, out var r))
        {
            args.AddRange(["--referer", referer, "--add-header", $"Origin:{r.Scheme}://{r.Authority}"]);
        }
        if (!string.IsNullOrEmpty(userAgent)) args.AddRange(["--user-agent", userAgent]);
        if (!string.IsNullOrEmpty(cookiesFile)) args.AddRange(["--cookies", cookiesFile]);
        args.AddRange(["-P", folder, "-o", name + ".%(ext)s", stream.Url]);
        return args;
    }

    /// <summary>
    /// 見えないブラウザのすべての枠（プレーヤーの iframe を含む）に入れるスクリプト。
    /// 画面に出していなくても「表示中」として振る舞わせ、音を消してプレーヤーを動かす（動画の URL を読みに行かせるため）。
    /// includeTop が false なら、ページそのもの（一番外の枠）では再生しない。
    /// </summary>
    public static string AutoPlayScript(bool includeTop) => """
        (() => {
          try {
            Object.defineProperty(document, 'hidden', { get: () => false });
            Object.defineProperty(document, 'visibilityState', { get: () => 'visible' });
          } catch { }
          // 広告の大きさの小さな枠（300x250 など）は読み込みを止める。広告の動画を本編と間違えないため
          if (window.top !== window && innerWidth > 0 && innerHeight > 0 && innerWidth < 480 && innerHeight < 400) {
            try { window.stop(); HTMLMediaElement.prototype.play = () => Promise.reject(new Error('blocked')); } catch { }
            return;
          }
          if (window.top === window && !__INCLUDE_TOP__) return;
          const buttons = ['.jw-icon-display', '.jw-display-icon-container', '.vjs-big-play-button', '.plyr__control--overlaid',
            '.fp-play', '.play-button', '.playbtn', '#play', 'button[aria-label="Play"]', 'button[title="Play"]'];
          let n = 0;
          const timer = setInterval(() => {
            if (++n > 90) { clearInterval(timer); return; }
            const videos = [...document.querySelectorAll('video')];
            for (const v of videos) { v.muted = true; if (v.paused) v.play().catch(() => { }); }
            if (videos.some((v) => !v.paused)) return;
            try { if (window.jwplayer) window.jwplayer().setMute(true).play(); } catch { }
            for (const s of buttons) { const e = document.querySelector(s); if (e) { e.click(); break; } }
          }, 1000);
        })();
        """.Replace("__INCLUDE_TOP__", includeTop ? "true" : "false");

    /// <summary>
    /// 同じサイトか（ページ全体の移動を広告と見分けるため）。ホスト名の末尾 2 つ（example.com）で比べる。
    /// </summary>
    public static bool IsSameSite(string url, string pageUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var a) || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var b)) return false;
        static string Site(string host) { var p = host.ToLowerInvariant().Split('.'); return p.Length <= 2 ? host.ToLowerInvariant() : string.Join('.', p[^2..]); }
        return Site(a.Host) == Site(b.Host);
    }

    [GeneratedRegex(@"(?:^|\.)(?:google\.com|googleapis\.com|gstatic\.com|youtube\.com|cloudflare\.com|recaptcha\.net|adtrafficquality\.google)$", RegexOptions.IgnoreCase)]
    private static partial Regex NotPlayerHost();

    [GeneratedRegex(@"(?:^|/)master[^/?]*\.m3u8|/master\b", RegexOptions.IgnoreCase)]
    private static partial Regex MasterName();

    // 広告・計測のサイト（ホスト名の一部）
    [GeneratedRegex(@"(?:^|[.-])(?:ads?|adserv\w*|adsrv|track\w*|trk|click\w*|banner\w*|popunder\w*|popads|syndication|tsyndicate|exoclick|juicyads|traffic\w*|\w*trafs\w*|magsrv|imasdk|doubleclick|googlesyndication|adtrafficquality|sabtpledge)(?:[.-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex AdHost();

    // 広告の枠の大きさ（/300x250.html など）
    [GeneratedRegex(@"(?:^|[/_.-])(?:300x250|300x100|320x50|728x90|160x600|300x600|468x60|970x90|250x250|336x280)(?:[/_.-]|$)")]
    private static partial Regex AdSize();

    // 広告の動画（VAST・プレロール）
    [GeneratedRegex(@"/(?:ads?|vast|preroll|advert\w*|smartpop|widgets)(?:/|$)|[_-](?:preroll|ad)\.mp4$")]
    private static partial Regex AdPath();
}
