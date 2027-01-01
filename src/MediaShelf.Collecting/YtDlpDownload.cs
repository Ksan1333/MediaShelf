using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>yt-dlp で YouTube の動画を保存するときの、ファイル名・引数・進捗の扱い。</summary>
public static partial class YtDlpDownload
{
    /// <summary>ファイル名の候補（yt-dlp の出力テンプレート）。先頭が既定。</summary>
    public static readonly IReadOnlyList<(string Template, string Label)> Templates =
    [
        ("%(title)s [%(id)s].%(ext)s", "タイトル [動画ID]（yt-dlp の既定）"),
        ("%(title)s.%(ext)s", "タイトルだけ"),
        ("%(upload_date>%Y-%m-%d)s %(title)s.%(ext)s", "投稿日 タイトル"),
        ("%(uploader)s - %(title)s.%(ext)s", "投稿者 - タイトル"),
        ("%(title)s - %(uploader)s [%(id)s].%(ext)s", "タイトル - 投稿者 [動画ID]"),
        ("%(upload_date>%Y-%m-%d)s %(uploader)s - %(title)s [%(id)s].%(ext)s", "投稿日 投稿者 - タイトル [動画ID]"),
        ("%(id)s.%(ext)s", "動画IDだけ"),
    ];

    public static string DefaultTemplate => Templates[0].Template;

    /// <summary>「番号を付けて保存」のとき、いったん保存する作業フォルダ（保存先の中。移動を一瞬で済ませるため同じドライブに置く）。</summary>
    public static string StagingFolder(string folder, string videoId) => Path.Combine(folder, ".mediadesk-tmp", videoId);

    /// <summary>MediaPick が yt-dlp に書かせる保存履歴。利用者の archive.txt は読むだけで書き換えない。</summary>
    public static string OwnArchive(string dataFolder) => Path.Combine(dataFolder, "youtube-archive.txt");

    /// <summary>テンプレートとして使えるか。フォルダの区切りや上の階層への移動は許さない（保存先は再生リスト名のフォルダに固定）。</summary>
    public static bool IsValidTemplate(string? template, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(template)) { error = "ファイル名が空です。"; return false; }
        if (!template.Contains("%(", StringComparison.Ordinal)) { error = "yt-dlp のテンプレート（%(title)s など）を含めてください。"; return false; }
        if (!template.EndsWith(".%(ext)s", StringComparison.Ordinal)) { error = "最後は .%(ext)s（拡張子）にしてください。"; return false; }
        if (template.Contains('/') || template.Contains('\\') || template.Contains("..", StringComparison.Ordinal))
        { error = "ファイル名にフォルダの区切り（/ \\）や .. は使えません。"; return false; }
        if (template.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) is var i && i >= 0 && !InsideField(template, i))
        { error = "ファイル名に使えない文字（< > : \" | ? *）が含まれています。"; return false; }
        return true;
    }

    // %(upload_date>%Y-%m-%d)s の ">" のように、%(...) の中の記号は許す
    static bool InsideField(string template, int index)
    {
        var open = template.LastIndexOf("%(", index, StringComparison.Ordinal);
        if (open < 0) return false;
        var close = template.IndexOf(')', open);
        return close > index;
    }

    /// <summary>保存先の再生リスト名フォルダ（使えない文字は置き換える）。</summary>
    public static string PlaylistFolder(string baseFolder, string? playlistTitle) =>
        string.IsNullOrWhiteSpace(playlistTitle) ? baseFolder : Path.Combine(baseFolder, FileNames.Sanitize(playlistTitle));

    public const string ProgressPrefix = "MDPROG";
    public const string FilePrefix = "MDFILE";
    public const string TitlePrefix = "MDTITLE";

    /// <summary>投稿した日とチャンネルの行（「日|名前」）。</summary>
    public const string InfoPrefix = "MDINFO";

    /// <summary>cookie を読み込めるブラウザ（yt-dlp の --cookies-from-browser に渡す名前, 表示名）。</summary>
    public static readonly IReadOnlyList<(string Name, string Label)> CookieBrowsers =
    [
        ("firefox", "Firefox（おすすめ）"),
        ("chrome", "Chrome"),
        ("edge", "Edge"),
        ("brave", "Brave"),
        ("vivaldi", "Vivaldi"),
        ("opera", "Opera"),
    ];

    /// <summary>
    /// cookie を MediaShelf のブラウザ（サイトの画面と同じログイン）から渡す設定の値。
    /// 2026-12-06: 友人の PC で「Sign in to confirm you're not a bot」が出て保存できなかった。ログインの cookie を渡すと通るが、
    /// Chrome・Edge の cookie は暗号化（App-Bound Encryption）で yt-dlp が読めず、Firefox もない人が多いので、アプリの中でログインできるようにした。
    /// </summary>
    public const string AppBrowserCookies = "app";

    /// <summary>MediaShelf のブラウザで開く YouTube（Google）のログインのページ。ログインすると YouTube に戻る。</summary>
    public const string LoginUrl = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F";

    /// <summary>cookie を取り出す YouTube のページ（.youtube.com の cookie だけを yt-dlp に渡す。Google の cookie は渡さない）。</summary>
    public const string CookieSite = "https://www.youtube.com";

    /// <summary>YouTube にログインしているか（yt-dlp がログインに使う SAPISID があるか）。</summary>
    public static bool IsLoggedIn(IEnumerable<NetscapeCookie> cookies) =>
        cookies.Any(c => c.Name is "SAPISID" or "__Secure-3PAPISID" && c.Value.Length > 0
            && c.Domain.TrimStart('.').EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>設定の値が cookie を使うものか（使わない・知らない値なら false）。</summary>
    public static bool UsesCookies(string? mode) =>
        mode is "file" or AppBrowserCookies || CookieBrowsers.Any(b => b.Name == mode);

    /// <summary>
    /// 1本の動画を保存する yt-dlp の引数。ffmpeg があれば、サムネイルを jpg にして動画ファイルに埋め込む。
    /// </summary>
    /// <param name="cookiesFile">cookies.txt（Netscape 形式）。yt-dlp は終了時に書き戻すので、利用者のファイルの写しを渡す。</param>
    /// <param name="cookiesBrowser">cookie を読むブラウザ（<see cref="CookieBrowsers"/> の名前）。cookiesFile があればそちらを優先。</param>
    /// <param name="alsoJapanese">
    /// 日本語の吹き替え音声があれば、元の音声の版と日本語の版の2本を保存する。ファイル名の末尾に音声の言語（_en, _jp など）を付ける。
    /// </param>
    /// <param name="archivePath">保存履歴。null なら履歴を見ずにダウンロードする（保存済みの動画の再ダウンロード）。</param>
    /// <param name="audioOnly">
    /// 音声だけを保存する。YouTube が出している一番よい音声（ふつうは Opus 約 130〜160kbps、Premium の cookie なら 256kbps があればそれ）を選び、
    /// ffmpeg があれば再エンコードせずに音声のファイル（.opus・.m4a）に取り出す（2026-11-15）。
    /// </param>
    public static List<string> BuildArguments(string videoId, string folder, string template, string? ffmpegPath, string? archivePath,
        string? cookiesFile = null, string? cookiesBrowser = null, bool alsoJapanese = false, bool audioOnly = false) =>
    [
        "--no-playlist", "--newline", "--no-warnings", "--encoding", "utf-8", "--progress",
        "--progress-template", $"download:{ProgressPrefix} %(progress._percent_str)s|%(progress._total_bytes_str)s|%(progress._speed_str)s|%(progress._eta_str)s",
        "--print", $"after_move:{FilePrefix} %(filepath)s",
        // URL を直接入力した動画はタイトルがわからないので、yt-dlp から受け取る
        "--print", $"before_dl:{TitlePrefix} %(title)s",
        // チャンネルと投稿した日（作品の作者と日付にする）
        "--print", $"before_dl:{InfoPrefix} %(upload_date|)s|%(channel,uploader|)s",
        .. audioOnly
            ? (string[])["-f", alsoJapanese ? BothLanguagesAudioFormat : AudioFormat,
                // 音声を取り出すだけで、変換はしない（形式を変えても音質は上がらず、劣化するだけ）
                .. string.IsNullOrEmpty(ffmpegPath) ? Array.Empty<string>() : ["-x", "--audio-format", "best"]]
            : ["-f", alsoJapanese ? BothLanguagesFormat : DefaultFormat, "--merge-output-format", "mp4"],
        .. alsoJapanese ? LanguageSuffixArgs : [],
        // YouTube の暗号を解くための JavaScript ランタイム。既定は Deno だけなので、入っていれば Node.js も使う
        // （どちらもないと取れる画質が限られ、「Requested format is not available」になる）
        "--js-runtimes", "node",
        // 1本の中の通信（ページ・API）の間を1秒あけ、ボット判定されにくくする
        "--sleep-requests", "1",
        .. string.IsNullOrEmpty(ffmpegPath) ? Array.Empty<string>()
            : ["--ffmpeg-location", ffmpegPath, "--embed-thumbnail", "--convert-thumbnails", "jpg",
               // yt-dlp は結合時に faststart（目次を先頭へ移す）を付けるが、これは結合後にファイル全体をもう一度書き直すので
               // 大きい動画だと何時間もかかる。ネット配信向けの設定で、手元で再生するだけなら要らないので外す
               // （目次が末尾に残るので、サムネイル埋め込み（mutagen）も末尾を書き換えるだけで済む）
               "--postprocessor-args", NoFastStartArgs],
        .. !string.IsNullOrEmpty(cookiesFile) ? ["--cookies", cookiesFile]
            : CookieBrowsers.Any(b => b.Name == cookiesBrowser) ? ["--cookies-from-browser", cookiesBrowser!]
            : Array.Empty<string>(),
        .. archivePath is null ? Array.Empty<string>() : ["--download-archive", archivePath],
        "-P", folder,
        "-o", alsoJapanese ? WithLanguageSuffix(template) : template,
        "https://www.youtube.com/watch?v=" + videoId,
    ];

    /// <summary>
    /// 日本語の吹き替え（元の音声ではない ja の音声）と、元の音声（既定の選び方）の2つ。コンマ区切りなので両方を保存する。
    /// 吹き替えがなければ元の音声の1本だけになる。
    /// </summary>
    public const string BothLanguagesFormat = "bv*+ba[language^=ja][format_note!*=original],bv*+ba/b";

    /// <summary>
    /// 選んだ形式ごとの音声の言語から、ファイル名に付ける md_lang を作る（ja → jp、en-US → en、言語がなければ付けない）。
    /// "video" の段階で動かすので、結合した形式（映像＋音声）の language が使われる。
    /// </summary>
    static readonly string[] LanguageSuffixArgs =
    [
        "--parse-metadata", "video:%(language|)s:(?P<md_lang>.+)",
        "--replace-in-metadata", "video:md_lang", "^ja(-.*)?$", "jp",
        "--replace-in-metadata", "video:md_lang", "^([A-Za-z]+)-.*$", @"\1",
    ];

    /// <summary>テンプレートの拡張子の前に _言語 を入れる（例：%(title)s.%(ext)s → %(title)s%(md_lang&amp;_{}|)s.%(ext)s）。</summary>
    public static string WithLanguageSuffix(string template) =>
        template.EndsWith(".%(ext)s", StringComparison.Ordinal)
            ? template[..^".%(ext)s".Length] + "%(md_lang&_{}|)s.%(ext)s"
            : template;

    public const string DefaultFormat = "bv*+ba/b";

    /// <summary>音声だけ：一番よい音声（音声だけの形式がなければ、映像つきから取り出す）。</summary>
    public const string AudioFormat = "ba/b";

    /// <summary>音声だけ：日本語の吹き替えと元の音声の2つ（吹き替えがなければ元の音声だけ）。</summary>
    public const string BothLanguagesAudioFormat = "ba[language^=ja][format_note!*=original],ba/b";

    /// <summary>進捗行（MDPROG  45.3%|120.50MiB|3.20MiB/s|00:30）を読む。</summary>
    public static (double Percent, string Detail)? ParseProgress(string line)
    {
        if (!line.StartsWith(ProgressPrefix, StringComparison.Ordinal)) return null;
        var parts = line[ProgressPrefix.Length..].Split('|');
        if (parts.Length < 4) return null;
        var m = Percent().Match(parts[0]);
        if (!m.Success || !double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return null;
        static string Clean(string s) => s.Trim() is var t && t is "NA" or "N/A" or "Unknown" ? "" : t;
        var detail = string.Join("　", new[] { Clean(parts[1]), Clean(parts[2]), Clean(parts[3]) is { Length: > 0 } eta ? "残り " + eta : "" }
            .Where(s => s.Length > 0));
        return (p, detail);
    }

    /// <summary>結合の出力側引数（yt-dlp が付ける -movflags +faststart の後ろに付くので、こちらが優先される）。</summary>
    public const string NoFastStartArgs = "Merger+ffmpeg_o:-movflags -faststart";

    /// <summary>
    /// ダウンロード後の処理（結合・サムネイル埋め込みなど）が始まったことを示す行なら、画面に出す説明を返す。
    /// この間は進捗が出ないので、止まって見えないようにするため。すぐ終わる処理は null。
    /// </summary>
    public static string? ParsePostProcess(string line)
    {
        if (!line.StartsWith('[')) return null;
        var end = line.IndexOf(']');
        if (end < 0) return null;
        return line[1..end] switch
        {
            "Merger" => "映像と音声を結合しています…",
            "ExtractAudio" => "音声を取り出しています…",
            "EmbedThumbnail" => "サムネイルを埋め込んでいます…",
            "VideoConvertor" or "VideoRemuxer" => "動画を変換しています…",
            var k when k.StartsWith("Fixup", StringComparison.Ordinal) => "ファイルを修正しています…",
            _ => null,
        };
    }

    [GeneratedRegex(@"([\d.]+)%")]
    private static partial Regex Percent();
}
