using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>保存先フォルダに既にある動画1本（動画ID・見つかったファイル・どう判定したか）。</summary>
public sealed record LocalMatch(string VideoId, string Path, bool ById);

/// <summary>
/// YouTube の情報を取りに行かずに、保存先フォルダのファイル名と再生リストの動画（ID・タイトル）を突き合わせる。
/// ・ファイル名に [動画ID] があれば、どのフォルダにあっても一致とみなす
/// ・ID を含まないファイル名は、いまのファイル名テンプレートで作られる名前と比べる（その動画の再生リスト名フォルダの中だけ）。
///   記号・空白・全角半角の違いは無視する（yt-dlp が使えない文字を全角に置き換えるため）
/// </summary>
public static partial class LocalLibrary
{
    static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".webm", ".mov", ".avi", ".flv", ".m4v", ".m4a", ".mp3", ".opus", ".ogg", ".aac", ".wav", ".flac",
    };

    /// <summary>保存先フォルダ以下の動画ファイル（作業フォルダや途中のファイルは除く）。</summary>
    public static List<string> ScanFiles(string baseFolder)
    {
        var files = new List<string>();
        if (!Directory.Exists(baseFolder)) return files;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
        foreach (var f in Directory.EnumerateFiles(baseFolder, "*", options))
        {
            if (f.Contains(Path.DirectorySeparatorChar + ".mediadesk-tmp" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            if (MediaExtensions.Contains(Path.GetExtension(f))) files.Add(f);
        }
        return files;
    }

    /// <param name="videos">突き合わせる動画（ID・タイトル・入っている再生リスト名）。</param>
    /// <param name="baseFolder">YouTube の保存先（この下に再生リスト名のフォルダがある）。</param>
    /// <param name="files">baseFolder 以下のファイル（<see cref="ScanFiles"/> の結果）。</param>
    public static List<LocalMatch> Match(IEnumerable<(string VideoId, string? Title, IReadOnlyList<string> Folders)> videos,
        string baseFolder, IReadOnlyList<string> files, string template)
    {
        // [動画ID] を含むファイル（ファイル名が動画IDだけのものも）
        var byId = new Dictionary<string, string>(StringComparer.Ordinal);
        // フォルダごとの、比較用に整えたファイル名
        var byFolder = new Dictionary<string, List<(string Key, string Path)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            var stem = Path.GetFileNameWithoutExtension(f);
            foreach (Match m in BracketId().Matches(stem)) byId.TryAdd(m.Groups[1].Value, f);
            if (IdOnly().IsMatch(stem)) byId.TryAdd(stem, f);
            var dir = Path.GetDirectoryName(f) ?? "";
            if (!byFolder.TryGetValue(dir, out var list)) byFolder[dir] = list = [];
            list.Add((Normalize(stem), f));
        }

        var parts = Parse(template);
        bool usesTitle = parts.Any(p => p.Field == "title");
        var result = new List<LocalMatch>();
        foreach (var (id, title, folders) in videos)
        {
            if (byId.TryGetValue(id, out var hit)) { result.Add(new(id, hit, true)); continue; }
            if (!usesTitle || Normalize(title ?? "").Length == 0) continue; // タイトルで比べられない
            var pattern = BuildPattern(parts, id, title!);
            string? found = null;
            foreach (var folder in folders.Select(f => YtDlpDownload.PlaylistFolder(baseFolder, f)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!byFolder.TryGetValue(folder.TrimEnd(Path.DirectorySeparatorChar), out var list)) continue;
                found = list.FirstOrDefault(x => pattern.IsMatch(x.Key)).Path;
                if (found != null) break;
            }
            if (found != null) result.Add(new(id, found, false));
        }
        return result;
    }

    /// <summary>比較用：全角半角をそろえ、小文字にし、文字と数字以外（記号・空白・絵文字）を除く。</summary>
    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormKC))
        {
            var cat = char.GetUnicodeCategory(ch);
            if (char.IsLetterOrDigit(ch) || cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    sealed record Part(string? Literal, string? Field);

    /// <summary>テンプレートを文字と %(field)s に分ける（拡張子の部分は除く）。</summary>
    static List<Part> Parse(string template)
    {
        if (template.EndsWith(".%(ext)s", StringComparison.Ordinal)) template = template[..^".%(ext)s".Length];
        var parts = new List<Part>();
        int pos = 0;
        foreach (Match m in Field().Matches(template))
        {
            if (m.Index > pos) parts.Add(new(template[pos..m.Index], null));
            parts.Add(new(null, m.Groups[1].Value));
            pos = m.Index + m.Length;
        }
        if (pos < template.Length) parts.Add(new(template[pos..], null));
        return parts;
    }

    /// <summary>タイトルと ID は分かっている値、それ以外（投稿日・投稿者など）は何でもよいものとして比べる。</summary>
    static Regex BuildPattern(List<Part> parts, string id, string title)
    {
        var sb = new StringBuilder("^");
        foreach (var p in parts)
            sb.Append(p.Field switch
            {
                null => Regex.Escape(Normalize(p.Literal!)),
                "title" or "fulltitle" => Regex.Escape(Normalize(title)),
                "id" => Regex.Escape(Normalize(id)),
                _ => ".*?",
            });
        // 日本語版と元の版を両方保存したときの「_jp」「_en」（比べるときは記号を除くので jp・en だけ残る）
        sb.Append("(?:[a-z]{2,3})?$");
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant);
    }

    [GeneratedRegex(@"%\(([a-z_]+)[^)]*\)[sdf]")]
    private static partial Regex Field();

    [GeneratedRegex(@"\[([A-Za-z0-9_-]{11})\]")]
    private static partial Regex BracketId();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{11}$")]
    private static partial Regex IdOnly();
}
