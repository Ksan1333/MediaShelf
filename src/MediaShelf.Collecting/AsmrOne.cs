using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>ASMR Online の作品の情報（作品情報の API から）。</summary>
/// <param name="Id">DLsite の作品番号（RJ01234567 など）。</param>
/// <param name="CircleId">サークルの ID（DLsite と同じ RG01234567）。</param>
/// <param name="JapaneseId">日本語版の作品番号（ASMR Online に日本語版がなければ、この作品の番号）。</param>
/// <param name="Voices">声優の名前。</param>
/// <param name="OriginalId">日本語版の作品番号（ASMR Online にあるかに関係なく。日本語版の作品ならこの作品の番号）。</param>
public sealed record AsmrOneWork(string Id, string Title, string? CircleId, string? CircleName, string JapaneseId,
    IReadOnlyList<string> Voices, string? ThumbnailUrl, string? OriginalId = null)
{
    /// <summary>外国語版で、日本語版が ASMR Online にない（DLsite から取るしかない）。</summary>
    public bool JapaneseMissing => OriginalId is { } o && o != Id && JapaneseId == Id;

    /// <summary>DLsite の作品と同じ作り方でフォルダを決めるための形（ASMR Online の作品は音声として扱う）。</summary>
    public DlsiteWork AsDlsite() => new(Id, Title, "maniax", CircleId, CircleName, Id, 0, ThumbnailUrl, "SOU", Voices);
}

/// <summary>ASMR Online の作品のファイル1つ（作品のフォルダからの相対パスと、ダウンロードの URL）。</summary>
public sealed record AsmrOneFile(string Path, string Url, long Size);

/// <summary>
/// ASMR Online（asmr.one）の作品の保存。作品の情報とファイルの一覧は公開の API から読み（ログインは要らない）、
/// ファイルはサイトのフォルダの構成のまま1つずつ取る。保存先は「保存先\作者^作者名\作品名\」（DLsite で保存する作品は 2026-11-29 から
/// 「Dlsite\[サークル名] 作品名\」だが、ASMR Online は今のまま。ADR 0011）。
/// 作品は DLsite の作品番号（RJ…）で見分ける。翻訳版の作品は、ASMR Online に日本語版があれば日本語版を保存する。
/// </summary>
public static partial class AsmrOne
{
    /// <summary>アプリの ASMR Online のホーム（作品の一覧）。</summary>
    public const string Home = "https://asmr.one/works";

    /// <summary>API の場所。上から順に試す（つながらない・サイト側のエラーなら次へ）。サイトの設定にある本家とミラー。</summary>
    public static readonly string[] ApiOrigins = ["https://api.asmr-200.com", "https://api.asmr.one", "https://api.asmr-100.com", "https://api.asmr-300.com"];

    /// <summary>ASMR Online のサイト（本家 asmr.one とミラーの asmr-100.com・asmr-200.com・asmr-300.com）。</summary>
    public static bool IsHost(string host) => HostPattern().IsMatch(host);

    /// <summary>作品のページ（/work/RJ01234567。古い形の /work/1234567 も）の作品番号。</summary>
    public static string? IdFromUrl(Uri uri)
    {
        var m = WorkPath().Match(uri.AbsolutePath);
        if (!m.Success) return null;
        if (m.Groups[1].Success) return m.Groups[1].Value.ToUpperInvariant();
        return long.TryParse(m.Groups[2].Value, out var n) ? IdOf(n) : null;
    }

    /// <summary>DLsite の作品番号（RJ と 6 桁、100 万から上は 8 桁）。</summary>
    public static bool IsValidId(string id) => WorkId().IsMatch(id);

    /// <summary>API で使う番号（RJ01234567 → 1234567）。</summary>
    public static long Number(string id) => long.Parse(id.AsSpan(2));

    /// <summary>API の番号から作品番号を作る（DLsite の決まり：100 万より小さければ 6 桁、ほかは 8 桁）。</summary>
    public static string IdOf(long number) => number < 1_000_000 ? $"RJ{number:D6}" : $"RJ{number:D8}";

    public static string WorkUrl(string id) => $"https://asmr.one/work/{id}";

    public static string WorkInfoApi(string origin, string id) => $"{origin}/api/workInfo/{Number(id)}";

    public static string TracksApi(string origin, string id) => $"{origin}/api/tracks/{Number(id)}?v=2";

    /// <summary>作品情報の API の応答を読む。作品でなければ（エラーの応答など）null。</summary>
    public static AsmrOneWork? ParseWork(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var w = doc.RootElement;
        if (w.ValueKind != JsonValueKind.Object || !w.TryGetProperty("id", out var num) || num.ValueKind != JsonValueKind.Number) return null;
        var workId = Str(w, "source_id") is { } sid && IsValidId(sid.ToUpperInvariant()) ? sid.ToUpperInvariant() : id;
        var title = Str(w, "title")?.Trim() is { Length: > 0 } t ? t : workId;
        string? circleId = null, circleName = Str(w, "name")?.Trim();
        if (w.TryGetProperty("circle", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            if (Str(c, "source_id") is { } rg && CircleIdPattern().IsMatch(rg)) circleId = rg.ToUpperInvariant();
            if (Str(c, "name")?.Trim() is { Length: > 0 } cn) circleName = cn;
        }
        var voices = new List<string>();
        if (w.TryGetProperty("vas", out var vas) && vas.ValueKind == JsonValueKind.Array)
            foreach (var v in vas.EnumerateArray())
                if (v.ValueKind == JsonValueKind.Object && Str(v, "name")?.Trim() is { Length: > 0 and <= 100 } n && !voices.Contains(n)) voices.Add(n);
        var thumb = Str(w, "mainCoverUrl") ?? Str(w, "thumbnailCoverUrl") ?? Str(w, "samCoverUrl");
        var (japanese, original) = JapaneseEdition(w, workId);
        return new(workId, title, circleId, string.IsNullOrWhiteSpace(circleName) ? null : circleName, japanese, voices,
            thumb is { } u && u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? u : null, original);
    }

    /// <summary>
    /// 日本語版の作品番号。翻訳版なら、言語ごとの版のうち日本語（JPN）の版、なければ翻訳元の作品を、ASMR Online にあるときだけ選ぶ
    /// （ほかの言語の版の一覧 other_language_editions_in_db に載っているもの）。ないときや日本語版のときは、その作品。
    /// </summary>
    /// <remarks>あわせて、ASMR Online にあるかに関係なく日本語版の作品番号（Original。分からなければその作品）も返す。</remarks>
    static (string Japanese, string Original) JapaneseEdition(JsonElement w, string workId)
    {
        var inDb = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (w.TryGetProperty("other_language_editions_in_db", out var db) && db.ValueKind == JsonValueKind.Array)
            foreach (var e in db.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object && Str(e, "source_id") is { } s && IsValidId(s.ToUpperInvariant())) inDb.Add(s.ToUpperInvariant());
        var candidates = new List<string>();
        if (w.TryGetProperty("language_editions", out var eds) && eds.ValueKind == JsonValueKind.Array)
            foreach (var e in eds.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object && Str(e, "workno") is { } no
                    && (Str(e, "lang") ?? "").Split(',').Any(l => l.Trim().Equals("JPN", StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(no.ToUpperInvariant());
        if (Str(w, "original_workno") is { } orig) candidates.Add(orig.ToUpperInvariant());
        if (w.TryGetProperty("translation_info", out var ti) && ti.ValueKind == JsonValueKind.Object && Str(ti, "original_workno") is { } o2)
            candidates.Add(o2.ToUpperInvariant());
        if (candidates.Contains(workId)) return (workId, workId); // この作品が日本語版
        var original = candidates.FirstOrDefault(IsValidId) ?? workId;
        return (candidates.FirstOrDefault(c => IsValidId(c) && inDb.Contains(c)) ?? workId, original);
    }

    /// <summary>
    /// ファイルの一覧の API の応答（フォルダの木）を、作品のフォルダからの相対パスとダウンロードの URL の一覧にする。
    /// フォルダ・ファイルの名前の使えない文字は置き換え、「.」「..」は使わない。URL が https でないものは除く。
    /// 同じパスが2つあれば、あとのものに番号を付ける。
    /// </summary>
    public static List<AsmrOneFile> ParseTracks(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var files = new List<AsmrOneFile>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Walk(JsonElement nodes, string dir, int depth)
        {
            if (nodes.ValueKind != JsonValueKind.Array || depth > 20) return;
            foreach (var n in nodes.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.Object) continue;
                var name = SafeName(Str(n, "title") ?? "");
                if (Str(n, "type") == "folder")
                {
                    if (n.TryGetProperty("children", out var ch)) Walk(ch, dir.Length == 0 ? name : Path.Combine(dir, name), depth + 1);
                    continue;
                }
                var url = Str(n, "mediaDownloadUrl") ?? Str(n, "mediaStreamUrl");
                if (!(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps)) continue;
                var path = dir.Length == 0 ? name : Path.Combine(dir, name);
                var unique = path;
                for (var i = 2; !used.Add(unique); i++)
                    unique = Path.Combine(Path.GetDirectoryName(path) ?? "", $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
                var size = n.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sz) && sz > 0 ? sz : 0;
                files.Add(new(unique, u.AbsoluteUri, size));
            }
        }
        Walk(doc.RootElement, "", 0);
        return files;
    }

    /// <summary>フォルダ・ファイルの名前（使えない文字は「_」。空・「.」「..」は「_」）。</summary>
    static string SafeName(string s)
    {
        var chars = s.Trim().Select(ch => ch < 32 || "<>:\"/\\|?*".Contains(ch) ? '_' : ch).ToArray();
        var n = new string(chars).TrimEnd('.', ' ');
        if (n.Length > 150) n = n.Cut(150).TrimEnd('.', ' ');
        return n.Length > 0 ? n : "_";
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"^(?:www\.)?(?:asmr\.one|asmr-[123]00\.com)$", RegexOptions.IgnoreCase)]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^/work/(?:(RJ\d{6}|RJ\d{8})|(\d{1,8}))/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WorkPath();

    [GeneratedRegex(@"^RJ(?:\d{6}|\d{8})$")]
    private static partial Regex WorkId();

    [GeneratedRegex(@"^RG\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex CircleIdPattern();
}
