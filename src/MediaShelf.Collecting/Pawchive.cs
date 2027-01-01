using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>Pawchive の投稿に含まれる1つのファイル（保存するファイル名と取得元の URL）。</summary>
public sealed record PawchiveFile(string FileName, string Url);

/// <summary>Pawchive の投稿（API の /api/v1/{service}/user/{user}/post/{id} を読んだもの）。</summary>
public sealed record PawchivePost(string Title, DateOnly? Date, IReadOnlyList<PawchiveFile> Files, int Deferred, string? ThumbnailUrl)
{
    /// <summary>投稿した人が付けたタグ。</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];
}

/// <summary>
/// Pawchive（Patreon・Fanbox などの投稿のアーカイブ）。作品IDは「service.user.post」（例：patreon.3295915.174460964）。
/// 保存先は「保存先\作者名\yyyymmdd-タイトル_番号.拡張子」。
/// </summary>
public static partial class Pawchive
{
    public const string Host = "pawchive.pw";
    public const string Origin = "https://" + Host;

    /// <summary>作品ページのパス（/patreon/user/123/post/456）から作品IDを作る。</summary>
    public static string? IdFromPath(string path)
    {
        var m = PostPath().Match(path);
        return m.Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}" : null;
    }

    public static bool IsValidId(string id) => IdPattern().IsMatch(id);

    static (string Service, string User, string Post) Split(string id)
    {
        if (!IsValidId(id)) throw new ArgumentException("Pawchive の作品IDではありません：" + id, nameof(id));
        var p = id.Split('.');
        return (p[0], p[1], p[2]);
    }

    public static string PostUrl(string id)
    {
        var (s, u, p) = Split(id);
        return $"{Origin}/{s}/user/{Uri.EscapeDataString(u)}/post/{Uri.EscapeDataString(p)}";
    }

    public static string PostApiUrl(string id)
    {
        var (s, u, p) = Split(id);
        return $"{Origin}/api/v1/{s}/user/{Uri.EscapeDataString(u)}/post/{Uri.EscapeDataString(p)}";
    }

    public static string ProfileApiUrl(string id)
    {
        var (s, u, _) = Split(id);
        return $"{Origin}/api/v1/{s}/user/{Uri.EscapeDataString(u)}/profile";
    }

    /// <summary>作者のID（プロフィールが取れないときのフォルダ名に使う）。</summary>
    public static string UserOf(string id) => Split(id).User;

    /// <summary>プロフィール（/profile）の JSON から作者名を読む。</summary>
    public static string? ParseCreatorName(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out var n)
            && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString()) ? n.GetString()!.Trim() : null;
    }

    /// <summary>
    /// 投稿の JSON を読む。ファイルは「本体（file）→ 添付（attachments）」の順で、同じファイル（path が同じ）は1つにまとめる。
    /// まだサイトに取り込まれていない添付（deferred、path なし）は数だけ数える。
    /// </summary>
    public static PawchivePost ParsePost(string json, string id)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // 古い API は配列で返すことがある
        if (root.ValueKind == JsonValueKind.Array) root = root.EnumerateArray().FirstOrDefault();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("post", out var wrapped) && wrapped.ValueKind == JsonValueKind.Object)
            root = wrapped;
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("投稿の情報を読めませんでした。");

        var title = Str(root, "title") is { Length: > 0 } t ? t : null;
        var date = ParseDate(Str(root, "published")) ?? ParseDate(Str(root, "added"));

        var sources = new List<(string Name, string Path, int? Node)>();
        int deferred = 0;
        void Take(JsonElement f)
        {
            if (f.ValueKind != JsonValueKind.Object) return;
            var path = Str(f, "path");
            if (string.IsNullOrEmpty(path))
            {
                if (Str(f, "name") is { Length: > 0 }) deferred++;
                return;
            }
            if (!path.StartsWith('/') || path.Contains("..", StringComparison.Ordinal)) return;
            if (sources.Any(s => s.Path == path)) return;
            // 配信元は node（数）か、2026-11 からの server（"https://n4.pawchive.pw"）。pawchive.pw の nN 以外は使わない
            var node = f.TryGetProperty("node", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v) ? v
                : ServerHost().Match(Str(f, "server") ?? "") is { Success: true } sm && int.TryParse(sm.Groups[1].Value, CultureInfo.InvariantCulture, out var sv) ? sv
                : (int?)null;
            sources.Add((Str(f, "name") ?? "", path, node));
        }

        string? thumb = null;
        if (root.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object)
        {
            // preview_only は一覧用の縮小画像だけで、本体ではない
            var previewOnly = file.TryGetProperty("preview_only", out var po) && po.ValueKind == JsonValueKind.True;
            if (Str(file, "path") is { Length: > 0 } fp && IsImage(fp)) thumb = $"https://img.{Host}/thumbnail/data{fp}";
            if (!previewOnly) Take(file);
        }
        if (root.TryGetProperty("attachments", out var atts) && atts.ValueKind == JsonValueKind.Array)
            foreach (var a in atts.EnumerateArray()) Take(a);

        var digits = Math.Max(1, sources.Count.ToString(CultureInfo.InvariantCulture).Length);
        var baseName = BaseName(date, title, id);
        var files = sources.Select((s, i) =>
        {
            var ext = Extension(s.Name) ?? Extension(s.Path) ?? "";
            var name = $"{baseName}_{(i + 1).ToString("D" + digits, CultureInfo.InvariantCulture)}{ext}";
            return new PawchiveFile(name, FileUrl(s.Path, s.Name, s.Node));
        }).ToList();
        return new PawchivePost(title ?? id, date, files, deferred, thumb) { Tags = TagsIn(root) };
    }

    /// <summary>投稿のタグ。配列か、データベースの配列の形の文字（「{海,"夏 休み"}」）で来る。</summary>
    static IReadOnlyList<string> TagsIn(JsonElement root) =>
        !root.TryGetProperty("tags", out var tags) ? []
        : tags.ValueKind == JsonValueKind.Array ? [.. tags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!)]
        : tags.ValueKind == JsonValueKind.String && tags.GetString() is ['{', .. var inner, '}'] ? [.. ListedTag().Matches(inner).Select(m => m.Groups[1].Success ? m.Groups[1].Value.Replace("\\\"", "\"") : m.Value)]
        : [];

    [GeneratedRegex(@"""((?:[^""\\]|\\.)*)""|[^,""]+")]
    private static partial Regex ListedTag();

    /// <summary>「yyyymmdd-タイトル」。日付がなければタイトルだけ、タイトルがなければ投稿ID。</summary>
    public static string BaseName(DateOnly? date, string? title, string id)
    {
        var name = FileNames.Sanitize(title);
        if (name.Length == 0) name = id.Split('.').Last();
        return date is { } d ? $"{d:yyyyMMdd}-{name}" : name;
    }

    const string PdfMark = "（まとめ）";

    /// <summary>
    /// 投稿の画像をまとめた PDF の名前「yyyymmdd-タイトル.pdf」。タイトルが「_数字」で終わるときは、別の投稿の添付の PDF
    /// （「タイトル_番号.pdf」）と見分けられるように「（まとめ）」を付ける。
    /// </summary>
    public static string PdfName(string baseName) => (EndsWithNumber().IsMatch(baseName) ? baseName + PdfMark : baseName) + ".pdf";

    /// <summary>まとめた PDF の名前から、投稿のファイル名の元。まとめた PDF の名前でなければ null。</summary>
    public static string? BaseOfPdf(string fileName)
    {
        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return null;
        var name = fileName[..^4];
        if (EndsWithNumber().IsMatch(name)) return null;
        return name.EndsWith(PdfMark, StringComparison.Ordinal) && EndsWithNumber().IsMatch(name[..^PdfMark.Length]) ? name[..^PdfMark.Length] : name;
    }

    [GeneratedRegex(@"_\d+$")]
    private static partial Regex EndsWithNumber();

    /// <summary>保存先のサブフォルダ（作者名。使えない文字は置き換える）。</summary>
    public static string CreatorFolder(string? creatorName, string id) =>
        FileNames.Sanitize(creatorName) is { Length: > 0 } n ? n : FileNames.Sanitize(UserOf(id)) is { Length: > 0 } u ? u : "unknown";

    /// <summary>
    /// ファイルの配信元。node があれば n2.pawchive.pw など、なければ file.pawchive.pw（サイトのダウンロードリンクと同じ。
    /// pawchive.pw/data/… は 404 になる）。?f= は元のファイル名。
    /// </summary>
    public static string FileUrl(string path, string? name, int? node)
    {
        var host = node is > 0 ? $"n{node}.{Host}" : $"file.{Host}";
        var url = $"https://{host}/data{path}";
        return string.IsNullOrEmpty(name) ? url : url + "?f=" + Uri.EscapeDataString(name);
    }

    /// <summary>
    /// 元のファイルが配信元から 404 で返ったときの説明（missing はなかった数、done は保存済み・既にあった数）。
    /// 投稿の情報は取れているので「削除された」ではなく、サイト側の配信の問題として伝える。
    /// 2026-11-13: ないファイルは飛ばして、取れるファイルはすべて保存する（前は最初にないファイルで止まり、後ろの取れるファイルも取らなかった）。
    /// </summary>
    public static string FileMissingMessage(int missing, int count, int done) =>
        $"Pawchive に元のファイルがありません（{count} 件中 {missing} 件）。投稿は残っていますが、サイト側でファイルの配信が止まっているようです（サイトにもサムネイルだけ出ます）。"
        + (done > 0 ? $"取れた{done}件は保存しました。" : "")
        + "Pawchive にファイルが入ったら、再試行するとないファイルだけを取ります。";

    static DateOnly? ParseDate(string? s) =>
        s is { Length: >= 10 } && DateOnly.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    static string? Extension(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        var ext = Path.GetExtension(name);
        return ext.Length is > 1 and <= 10 && ext.Skip(1).All(char.IsAsciiLetterOrDigit) ? ext.ToLowerInvariant() : null;
    }

    static bool IsImage(string path) => Extension(path) is ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp";

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex(@"^/([a-z]+)/user/([A-Za-z0-9_-]+)/post/([A-Za-z0-9_-]+)/?$")]
    private static partial Regex PostPath();

    [GeneratedRegex(@"^[a-z]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^https://n([0-9]{1,3})\.pawchive\.pw/?$")]
    private static partial Regex ServerHost();
}
