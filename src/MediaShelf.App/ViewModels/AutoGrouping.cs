using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// グループ表示の「おまかせ」（2026-10-29 ユーザー希望: ファイル名や親フォルダーでまとめると見やすい）。
/// 一覧が 1 つの種類だけなら、その種類に合った見出しでまとめる。種類が混ざっていれば種類でまとめる。
/// - 動画・マンガ・音声など: 名前の末尾の話数・巻数（「- 01」「第2巻」「Vol.3」など）を除いた名前が 2 つ以上同じならシリーズ名、それ以外は親フォルダー名。
/// - 画像・写真: 親フォルダー名（連番の名前ではまとめない）。
/// - ゲーム: EXE のゲーム / Flash のゲーム / ZIP のゲーム（未展開）/ RAR・7z のゲーム（未展開。2026-11-28）。
/// </summary>
public static partial class AutoGrouping
{
    public const string ExeGames = "EXE のゲーム";
    public const string FlashGames = "Flash のゲーム";
    public const string ZipGames = "ZIP のゲーム（未展開）";
    public const string ArchiveGames = "RAR・7z のゲーム（未展開）";

    /// <summary>種類が混ざっている。混ざっていれば種類でまとめる。</summary>
    /// <remarks>v0.73.0: 画像とマンガは混ざっていないとみなす（マンガの作者フォルダーに、投稿の束と 1 枚の画像が並ぶため。どちらも親フォルダーでまとめる）。</remarks>
    public static bool IsMixed(IReadOnlyCollection<WorkRow> rows) =>
        rows.Select(r => r.Work.Kind == MediaKind.Image ? MediaKind.Manga : r.Work.Kind).Distinct().Skip(1).Any();

    /// <summary>1 つの種類の一覧に、見出しを付ける。</summary>
    /// <remarks>v1.4.2: シリーズの名前と見出しのフォルダーは行ごとに 1 度だけ求めて覚える（WorkRow.SeriesKey / GroupFolder。正規表現が重く、6,500 件で約 220ms かかっていた）。</remarks>
    public static void Assign(IReadOnlyList<WorkRow> rows)
    {
        var series = rows
            .Where(r => r.Work.Kind is not (MediaKind.Image or MediaKind.Game))
            .GroupBy(r => r.SeriesKey, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // v0.73.0: 別の場所の同じ名前のフォルダー（作者ごとの「fan」など）は 1 つにまとめず、上のフォルダーの名前を添えて分ける
        var folders = rows
            .Where(r => r.Work.Kind == MediaKind.Image || (r.Work.Kind != MediaKind.Game && !series.Contains(r.SeriesKey)))
            .Select(r => (Row: r, Path: r.GroupFolder, r.Work.RootId))
            .ToList();
        var shared = folders
            .GroupBy(f => FolderName(f.Path, ""), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(f => f.RootId + "|" + f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (row, path, _) in folders)
        {
            var name = FolderName(path, row.RootName);
            row.GroupLabel = shared.Contains(FolderName(path, "")) && Path.GetDirectoryName(path) is { Length: > 0 } upper
                ? $"{Path.GetFileName(upper)} › {name}"
                : name;
        }
        foreach (var row in rows)
        {
            if (row.Work.Kind == MediaKind.Game)
                row.GroupLabel = GameGroup(row);
            else if (row.Work.Kind != MediaKind.Image && series.Contains(row.SeriesKey))
                row.GroupLabel = row.SeriesKey;
        }
    }

    public static string GameGroup(WorkRow row)
    {
        var work = row.Work;
        if (work.Unit == WorkUnit.File)
            return FileClassifier.Classify(work.SourcePath) == FileCategory.Flash ? FlashGames
                : ArchiveFormats.Of(work.SourcePath) is ArchiveFormat.Rar or ArchiveFormat.SevenZip ? ArchiveGames
                : ZipGames;
        return work.Reason == WorkDetector.FlashFolderReason ? FlashGames : ExeGames;
    }

    /// <summary>
    /// シリーズの名前: 末尾の話数・巻数を除く。数字だけの末尾は区切り（空白・-・_・#）があるときだけ除く（「RJ01234567」を「RJ」にしない）。
    /// 4 桁を超える数字（日付・品番）は話数とみなさない。
    /// </summary>
    public static string SeriesKey(string title)
    {
        var key = title.Trim();
        // 頭の年月・日付（「202401 架空のまんが 第1巻」）は巻ごとに違うので除く
        if (DatePrefixPattern().Match(key) is { Success: true } date && date.Groups["s"].Length >= 2)
            key = date.Groups["s"].Value;
        for (var i = 0; i < 3; i++) // 「第1部 第3話」「作品 1A - 01」のような重なりも外す
        {
            var match = MarkerPattern().Match(key);
            if (!match.Success)
                match = NumberPattern().Match(key);
            if (!match.Success)
                match = PartPattern().Match(key);
            if (!match.Success)
                break;
            var stripped = match.Groups["s"].Value.TrimEnd(' ', '　', '-', '_', '#', '＃', '~', '～', '–', '—', ':', '：');
            if (stripped.Length < 2)
                break;
            key = stripped;
        }
        return key;
    }

    /// <summary>
    /// 親フォルダーの名前。「1A」「第2話」「Disc1」のような話数だけの名前や、「2023」「2022年8月分」のような年・月だけの名前なら、
    /// もう 1 つ上のフォルダー（細かく分けすぎない。年・月は v0.73.0）。
    /// </summary>
    public static string FolderLabel(string sourcePath, string rootName) => FolderName(GroupFolder(sourcePath), rootName);

    /// <summary>見出しにするフォルダー（ルートからの相対パス。ルートの一番上なら空）。</summary>
    internal static string GroupFolder(string sourcePath)
    {
        var parent = Path.GetDirectoryName(sourcePath);
        while (parent is { Length: > 0 } && Path.GetFileName(parent) is var name
            && (EpisodeFolderPattern().IsMatch(name) || PeriodFolderPattern().IsMatch(name))
            && Path.GetDirectoryName(parent) is { Length: > 0 } upper)
            parent = upper;
        return parent ?? "";
    }

    /// <summary>作者のフォルダーがない（@tmp の直下にある）投稿の見出し。</summary>
    public const string NoAuthorFolderLabel = "作者のフォルダーなし";

    /// <summary>
    /// 新着の整理のファンサイトの投稿の見出し（2026-11-22 ユーザー指摘「fan サイトの整理が難しい。表示形式が作品ごとで、どの作者の作品かわかりづらい」・
    /// 同日の回答「作者ごとの見出しで分ける」）: いちばん深い @tmp のすぐ下のフォルダー（作者のフォルダー）の名前。「作者^」の目印は外す。
    /// @tmp の直下にある投稿は「作者のフォルダーなし」。@tmp の中でなければ null（ほかの見出しを使う）。
    /// </summary>
    /// <param name="isFolder">作品がフォルダー（投稿が 1 つだけの作者のフォルダーは、フォルダーごと 1 つの作品になる。@tmp の直下ならその名前）。</param>
    public static string? InboxAuthorLabel(string sourcePath, bool isFolder)
    {
        var parts = sourcePath.Replace('/', '\\').Trim('\\').Split('\\');
        var tmp = Array.FindLastIndex(parts, p => string.Equals(p, FolderPolicyResolver.TempFolderName, StringComparison.OrdinalIgnoreCase));
        if (tmp < 0)
            return null;
        if (parts.Length - tmp < 2)
            return null; // @tmp そのもの
        if (parts.Length - tmp == 2 && !isFolder)
            return NoAuthorFolderLabel; // @tmp\投稿
        var author = parts[tmp + 1];
        foreach (var prefix in new[] { AuthorFolders.Prefix, "作者＾" })
            if (author.StartsWith(prefix, StringComparison.Ordinal) && author.Length > prefix.Length)
                return author[prefix.Length..];
        return author;
    }

    /// <summary>
    /// いちばん上のフォルダー（v0.74.0）: 対象フォルダー（bases のうち作品を含むいちばん深いもの。なければルート）のすぐ下のフォルダーの名前。
    /// 対象フォルダーの直下にある作品は、対象フォルダー（ルート）の名前。
    /// </summary>
    public static string TopFolderLabel(string sourcePath, IReadOnlyCollection<string> bases, string rootName)
    {
        var path = sourcePath.Replace('/', '\\').Trim('\\');
        var baseFolder = bases
            .Select(b => b.Replace('/', '\\').Trim('\\'))
            .Where(b => b.Length == 0 || path.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(b => b.Length)
            .FirstOrDefault() ?? "";
        var rest = baseFolder.Length == 0 ? path : path[(baseFolder.Length + 1)..];
        var label = baseFolder.Length > 0 ? Path.GetFileName(baseFolder) : rootName;
        // 「30_manga」のような番号の分類フォルダー（F-A）は飛ばす（ルート全体が対象のメディアでも作家・ジャンルでまとめる）
        while (rest.IndexOf('\\') is var slash and > 0)
        {
            label = rest[..slash];
            if (!NumberedCategoryPattern().IsMatch(label))
                return label;
            rest = rest[(slash + 1)..];
        }
        return label;
    }

    [GeneratedRegex(@"^\d{1,3}_")]
    private static partial Regex NumberedCategoryPattern();

    private static string FolderName(string folder, string rootName) => folder.Length > 0 ? Path.GetFileName(folder) : rootName;

    // 年・月だけのフォルダー名: 2023 / 2019, 2020 / 2022年 / 2022年8月分 / 2023-01 / 202301
    [GeneratedRegex(@"^(?:19|20)\d{2}(?:[\s,、・~～\-]+(?:19|20)\d{2})*(?:年(?:\s*\d{1,2}\s*月(?:分)?)?|[-_.]\d{1,2}|\d{2})?$")]
    private static partial Regex PeriodFolderPattern();


    // 第3話 / 第2巻 / 3話 / Vol.2 / Ep 5 / #12 / Part2 / (3) / 前編・後編・上・下
    [GeneratedRegex(@"^(?<s>.+?)[\s　]*(?:第\s*\d{1,4}\s*[話巻章回部期集]|\d{1,4}\s*[話巻章回]|(?:vol|ep|episode|part|no)\.?\s*\d{1,4}|[#＃]\s*\d{1,4}|[（(\[]\s*\d{1,4}\s*[)）\]]|前編|後編|[上中下]巻?)$", RegexOptions.IgnoreCase)]
    private static partial Regex MarkerPattern();

    // 「202401 」「20240105 - 」「2024-01-05 」
    [GeneratedRegex(@"^(?:\d{6}|\d{8}|\d{4}[-./]\d{2}(?:[-./]\d{2})?)[\s　_\-]+(?<s>.+)$")]
    private static partial Regex DatePrefixPattern();

    // 「作品 1A」「作品_2b」（話数＋前半・後半の印。2026-10-29 ユーザー希望: 1A・1B で分けると細かすぎる）
    [GeneratedRegex(@"^(?<s>.+?[^\d\s　_\-#＃])[\s　_\-#＃]*\d{1,3}[A-Za-zＡ-Ｚａ-ｚ]$")]
    private static partial Regex PartPattern();

    // 話数だけのフォルダー名: 1A / 01 / 第2話 / Disc1 / CD 2 / Vol.3 / Part1 / #4
    [GeneratedRegex(@"^(?:第?\s*\d{1,3}[A-Za-z]?\s*[話巻章回]?|(?:disc|cd|vol|part|ep|episode)\.?\s*\d{1,3}[A-Za-z]?|[#＃]\s*\d{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeFolderPattern();

    // 「架空アニメ - 01」「作品 2」「作品_03」
    [GeneratedRegex(@"^(?<s>.+?[^\d\s　_\-#＃])[\s　_\-–—#＃~～]+\d{1,4}$")]
    private static partial Regex NumberPattern();
}
