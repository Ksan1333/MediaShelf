using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// グループ表示の「おまかせ」（2026-10-29 ユーザー希望: ファイル名や親フォルダーでまとめると見やすい）。
/// 一覧が 1 つの種類だけなら、その種類に合った見出しでまとめる。種類が混ざっていれば種類でまとめる。
/// - 動画・マンガ・音声など: 名前の末尾の話数・巻数（「- 01」「第2巻」「Vol.3」など）を除いた名前が 2 つ以上同じならシリーズ名、それ以外は親フォルダー名。
/// - 画像・写真: 親フォルダー名（連番の名前ではまとめない）。
/// - ゲーム: EXE のゲーム / Flash のゲーム / ZIP のゲーム（未展開）。
/// </summary>
public static partial class AutoGrouping
{
    public const string ExeGames = "EXE のゲーム";
    public const string FlashGames = "Flash のゲーム";
    public const string ZipGames = "ZIP のゲーム（未展開）";

    /// <summary>種類が混ざっている（画像と写真は同じ扱い）。混ざっていれば種類でまとめる。</summary>
    public static bool IsMixed(IReadOnlyCollection<WorkRow> rows) =>
        rows.Select(r => Family(r.Work.Kind)).Distinct().Skip(1).Any();

    /// <summary>1 つの種類の一覧に、見出しを付ける。</summary>
    public static void Assign(IReadOnlyList<WorkRow> rows)
    {
        var series = rows
            .Where(r => Family(r.Work.Kind) is not (MediaKind.Photo or MediaKind.Game))
            .GroupBy(r => SeriesKey(r.Title), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() >= 2)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            row.GroupLabel = Family(row.Work.Kind) switch
            {
                MediaKind.Game => GameGroup(row),
                MediaKind.Photo => ParentFolder(row),
                _ when series.Contains(SeriesKey(row.Title)) => SeriesKey(row.Title),
                _ => ParentFolder(row),
            };
        }
    }

    public static string GameGroup(WorkRow row)
    {
        var work = row.Work;
        if (work.Unit == WorkUnit.File)
            return FileClassifier.Classify(work.SourcePath) == FileCategory.Flash ? FlashGames : ZipGames;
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

    /// <summary>親フォルダーの名前。「1A」「第2話」「Disc1」のような話数だけの名前なら、もう 1 つ上のフォルダー（細かく分けすぎない）。</summary>
    private static string ParentFolder(WorkRow row) => FolderLabel(row.Work.SourcePath, row.RootName);

    public static string FolderLabel(string sourcePath, string rootName)
    {
        var parent = Path.GetDirectoryName(sourcePath);
        while (parent is { Length: > 0 } && EpisodeFolderPattern().IsMatch(Path.GetFileName(parent))
            && Path.GetDirectoryName(parent) is { Length: > 0 } upper)
            parent = upper;
        return parent is { Length: > 0 } ? Path.GetFileName(parent) : rootName;
    }

    private static MediaKind Family(MediaKind kind) => kind == MediaKind.Image ? MediaKind.Photo : kind;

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
