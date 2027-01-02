using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>DLsite の作品の情報（作品情報の API から）。</summary>
/// <param name="Id">作品番号（RJ01234567 など）。</param>
/// <param name="SiteId">フロア（maniax・home など。ダウンロードの URL に使う）。</param>
/// <param name="MakerId">サークルの ID（RG12345）。</param>
/// <param name="JapaneseId">日本語版の作品番号（この作品が日本語版ならこの作品の番号）。</param>
/// <param name="SplitCount">分割されたファイルの数（分割されていなければ 0）。</param>
/// <param name="WorkType">作品の形式（SOU＝ボイス、MNG＝マンガ、MOV＝動画など）。</param>
/// <param name="Voices">声優（音声アクター）の名前。</param>
/// <param name="Genres">ジャンル（癒し・耳かき など）。</param>
/// <param name="Series">シリーズの名前。</param>
/// <param name="Released">販売日。</param>
/// <param name="AgeCategory">年齢の区分（1＝全年齢、2＝R-15、3＝R-18。分からなければ 0）。</param>
/// <param name="CoverUrl">作品のページのいちばん大きい絵。</param>
/// <param name="Authors">作家（漫画は作者、CG 集はイラスト。書いていなければ空）。</param>
public sealed record DlsiteWork(string Id, string Title, string SiteId, string? MakerId, string? MakerName, string JapaneseId,
    int SplitCount, string? ThumbnailUrl, string? WorkType = null, IReadOnlyList<string>? Voices = null,
    IReadOnlyList<string>? Genres = null, string? Series = null, DateOnly? Released = null, int AgeCategory = 0, string? CoverUrl = null,
    IReadOnlyList<string>? Authors = null)
{
    /// <summary>イラストを描いた人（書いていなければ空。null は、まだ読んでいない: 2027-01-02 より前に覚えた情報）。</summary>
    public IReadOnlyList<string>? Illustrators { get; init; }

    /// <summary>保存先を分ける種類（<see cref="Dlsite.KindOf"/>）。</summary>
    public string Kind => Dlsite.KindOf(WorkType);
}

/// <summary>
/// DLsite の購入済み作品の保存。作品の情報は公開の作品情報の API から読み、ファイルはアプリ内のブラウザでログインした cookie を使って
/// DLsite のダウンロードの URL から取る（購入していない作品は取れない）。
/// 保存先は「種類ごとの保存先\Dlsite\[サークル名] 作品名\」（2026-11-29 から。前は「保存先\作者^作者名\作品名\」。ADR 0011）。zip は展開する。
/// 翻訳版の作品は、日本語版を保存する。
/// </summary>
public static partial class Dlsite
{
    public const string Origin = "https://www.dlsite.com";

    public static bool IsHost(string host) =>
        host.Equals("dlsite.com", StringComparison.OrdinalIgnoreCase) || host.Equals("www.dlsite.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("play.dlsite.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>購入済み作品の一覧（DLsite Play）。アプリの DLsite のホーム。</summary>
    public const string PlayHome = "https://play.dlsite.com/";

    /// <summary>保存先を分ける種類：音声（ボイス・音楽など）・マンガ（CG・画像も）・動画。</summary>
    public const string Voice = "voice", Manga = "manga", Video = "video";

    /// <summary>作品の形式（work_type）から、保存先を分ける種類を決める。分からない形式は音声と同じ場所にする。</summary>
    public static string KindOf(string? workType) => (workType ?? "").ToUpperInvariant() switch
    {
        // マンガ・劇画・Webtoon・CG・イラスト
        "MNG" or "COM" or "SCM" or "WBT" or "ICG" => Manga,
        "MOV" => Video,
        _ => Voice,
    };

    /// <summary>種類ごとの保存先の設定に使う名前（dlsite・dlsite_manga・dlsite_video）。</summary>
    public static string SettingSource(string kind) => kind == Voice ? Sources.Dlsite : Sources.Dlsite + "_" + kind;

    /// <summary>声優のアカウントの識別子（DLsite の「クリエイター」の検索で見分ける）。</summary>
    public static string CreatorAccountId(string name) => "creater/" + name.Trim().ToLowerInvariant();

    /// <summary>検索のアドレスに入れる言葉。DLsite は、空白を %20 で書いたアドレスをすべて断る（403。断られると、その店を 1 日休む）ので、「+」で書く。</summary>
    public static string SearchWords(string words) => Uri.EscapeDataString(words.Trim()).Replace("%20", "+", StringComparison.Ordinal);

    /// <summary>ひと続きの言葉として探す（引用符で囲む）。</summary>
    public static string SearchPhrase(string words) => SearchWords("\"" + words.Replace("\"", "", StringComparison.Ordinal).Trim() + "\"");

    /// <summary>クリエイター（声優など）の名前で検索するページ。</summary>
    public static string CreatorUrl(string name) => $"{Origin}/maniax/fsr/=/keyword_creater/{SearchPhrase(name)}/";

    /// <summary>作品のページ（/maniax/work/=/product_id/RJ01234567.html など）の作品番号。</summary>
    /// DLsite Play（play.dlsite.com）の作品（/work/RJ01234567/… や #/work/RJ01234567）も読む。
    public static string? IdFromUrl(Uri uri)
    {
        if (uri.Host.StartsWith("play.", StringComparison.OrdinalIgnoreCase))
            return PlayPath().Match(uri.AbsolutePath + uri.Fragment.TrimStart('#')) is { Success: true } p ? p.Groups[1].Value.ToUpperInvariant() : null;
        return WorkPath().Match(uri.AbsolutePath) is { Success: true } m ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    public static bool IsValidId(string id) => WorkId().IsMatch(id);

    public static string WorkUrl(string id, string site = "maniax") => $"{Origin}/{site}/work/=/product_id/{id}.html";

    /// <summary>作品情報の API（ログインは要らない）。</summary>
    public static string ProductApi(string id) => $"{Origin}/maniax/api/=/product.json?workno={Uri.EscapeDataString(id)}";

    /// <summary>購入済みの作品のダウンロードの URL。分割された作品は part（1 から）ごと。</summary>
    public static string DownloadUrl(string site, string id, int? part = null) => part is { } n
        ? $"{Origin}/{site}/download/split/=/number/{n}/product_id/{id}.html"
        : $"{Origin}/{site}/download/=/product_id/{id}.html";

    /// <summary>サークルのページ（作者のアカウントの URL）。</summary>
    public static string CircleUrl(string makerId) => $"{Origin}/maniax/circle/profile/=/maker_id/{makerId}.html";

    /// <summary>作品情報の API の応答を読む。作品がなければ（空の配列）null。</summary>
    public static DlsiteWork? ParseProduct(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var w = root.ValueKind == JsonValueKind.Array ? (root.GetArrayLength() > 0 ? root[0] : default) : root;
        if (w.ValueKind != JsonValueKind.Object) return null;
        var workno = Str(w, "workno") is { } wn && IsValidId(wn) ? wn : id;
        var title = Str(w, "work_name")?.Trim() is { Length: > 0 } t ? t : workno;
        var site = Str(w, "site_id") is { } s && SiteId().IsMatch(s) ? s : "maniax";
        var makerId = Str(w, "maker_id") is { } mk && MakerIdPattern().IsMatch(mk) ? mk.ToUpperInvariant() : null;
        var split = w.TryGetProperty("is_split_content", out var sp) && sp.ValueKind == JsonValueKind.True
            && w.TryGetProperty("contents", out var cs) && cs.ValueKind == JsonValueKind.Array ? cs.GetArrayLength() : 0;
        var thumb = Str(w, "image_thum") ?? Str(w, "image_main");
        if (thumb is { } th && th.StartsWith("//")) thumb = "https:" + th;
        var creators = w.TryGetProperty("creaters", out var cr) && cr.ValueKind == JsonValueKind.Object ? cr : default;
        return new(workno, title, site, makerId, Str(w, "maker_name")?.Trim(), JapaneseEdition(w, workno), split,
            thumb is { } u && u.StartsWith("https://") ? u : null, Str(w, "work_type"), Creators(creators, "voice_by"),
            Names(w, "genres"), Str(w, "series_name")?.Trim() is { Length: > 0 and <= 100 } series ? series : null,
            Str(w, "regist_date") is { Length: >= 10 } day && DateOnly.TryParseExact(day[..10], "yyyy-MM-dd", out var released) ? released : null,
            w.TryGetProperty("age_category", out var age) && age.ValueKind == JsonValueKind.Number && age.TryGetInt32(out var a) && a is >= 1 and <= 3 ? a : 0,
            CoverOf(w), Creators(creators, "created_by") is { Count: > 0 } authors ? authors : Creators(creators, "illust_by")) { Illustrators = Creators(creators, "illust_by") };
    }

    static List<string> Creators(JsonElement creators, string role) => creators.ValueKind == JsonValueKind.Object && creators.TryGetProperty(role, out var all) && all.ValueKind == JsonValueKind.Array
        ? [.. all.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object).Select(p => Str(p, "name")?.Trim()).OfType<string>().Where(n => n.Length is > 0 and <= 100).Distinct()]
        : [];

    static List<string> Names(JsonElement w, string list) => w.TryGetProperty(list, out var all) && all.ValueKind == JsonValueKind.Array
        ? [.. all.EnumerateArray().Where(g => g.ValueKind == JsonValueKind.Object).Select(g => Str(g, "name")?.Trim()).OfType<string>().Where(n => n.Length is > 0 and <= 50).Distinct().Take(30)]
        : [];

    /// <summary>いちばん大きい絵の URL（DLsite の絵の置き場所のものだけ）。</summary>
    static string? CoverOf(JsonElement w)
    {
        var url = w.TryGetProperty("image_main", out var main) && main.ValueKind == JsonValueKind.Object ? Str(main, "url") : Str(w, "image_main");
        return Uri.TryCreate(url is { } s && s.StartsWith("//") ? "https:" + s : url, UriKind.Absolute, out var uri) && uri is { Scheme: "https", Host: "img.dlsite.jp" } ? uri.AbsoluteUri : null;
    }

    /// <summary>
    /// 日本語版の作品番号。言語ごとの版（language_editions）のうち言語に日本語（JPN）が入っている版、
    /// なければ翻訳元の作品（translation_info.original_workno）、どちらもなければその作品。
    /// </summary>
    static string JapaneseEdition(JsonElement w, string workno)
    {
        if (w.TryGetProperty("language_editions", out var eds) && eds.ValueKind == JsonValueKind.Array)
            foreach (var e in eds.EnumerateArray())
                if (Str(e, "workno") is { } no && IsValidId(no)
                    && (Str(e, "lang") ?? "").Split(',').Any(l => l.Trim().Equals("JPN", StringComparison.OrdinalIgnoreCase)))
                    return no;
        if (w.TryGetProperty("translation_info", out var ti) && ti.ValueKind == JsonValueKind.Object
            && Str(ti, "original_workno") is { } orig && IsValidId(orig))
            return orig;
        return workno;
    }

    /// <summary>作品のフォルダの名前（作品名。使えない文字は置き換える）。</summary>
    public static string FolderName(DlsiteWork work) => FileNames.Sanitize(work.Title) is { Length: > 0 } n ? n : work.Id;

    /// <summary>
    /// zip の中のファイルの、展開先からの相対パス。全部が1つのフォルダ（RJ01234567\ など）に入っていれば、そのフォルダは省く。
    /// フォルダの外に出るパス（..）や絶対パスは null（展開しない）。
    /// </summary>
    public static List<(string Entry, string? Relative)> ExtractPaths(IReadOnlyList<string> entries)
    {
        var parts = entries.Select(e => e.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)).ToList();
        var files = parts.Where((p, i) => p.Length > 0 && !entries[i].EndsWith('/') && !entries[i].EndsWith('\\')).ToList();
        var top = files.Count > 0 && files.All(p => p.Length > 1) && files.Select(p => p[0]).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
        return entries.Select((e, i) =>
        {
            var p = parts[i];
            if (p.Length == 0 || e.EndsWith('/') || e.EndsWith('\\')) return (e, (string?)null);
            if (p.Any(s => s is "." or ".." || s.Contains(':'))) return (e, null);
            var rest = top ? p[1..] : p;
            return (e, rest.Length == 0 ? null : string.Join(Path.DirectorySeparatorChar, rest.Select(SafeName)));
        }).ToList();
    }

    static string SafeName(string s)
    {
        var chars = s.Select(ch => ch < 32 || "<>:\"|?*".Contains(ch) ? '_' : ch).ToArray();
        var n = new string(chars).TrimEnd('.', ' ');
        return n.Length > 0 ? n : "_";
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"^/[a-z_\-]+/(?:work|announce)/=/product_id/((?:RJ|RE|VJ|BJ)\d{6,8})(?:\.html)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkPath();

    [GeneratedRegex(@"/work/((?:RJ|RE|VJ|BJ)\d{6,8})(?:[/?]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex PlayPath();

    [GeneratedRegex(@"^(?:RJ|RE|VJ|BJ)\d{6,8}$")]
    private static partial Regex WorkId();

    [GeneratedRegex(@"^[a-z_\-]+$")]
    private static partial Regex SiteId();

    [GeneratedRegex(@"^RG\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex MakerIdPattern();
}
