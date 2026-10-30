using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Services;

/// <summary>
/// 走査のときに自動で付けるタグ（v0.40.0。2026-10-30 ユーザー決定: 走査のときに自動で付ける。手で外したものは再び付けない）。
/// 元は 作者・サークル、シリーズ（話数・巻数のある作品）、名前から読み取ったタグ候補（「軸:値」）、親フォルダーの名前、
/// 名前の【】・[] の中身。一度付けた名前は作品ごとに覚え（auto_tags）、あとで外しても付け直さない。
/// </summary>
public static partial class AutoTags
{
    /// <summary>作品に付けるタグの名前（重複なし）。</summary>
    public static IReadOnlyList<string> For(WorkSummary work)
    {
        var tags = new List<string>();
        var facts = work.Facts.Where(f => f.Pattern != NameFields.ManualPattern || f.Field is NameFields.Author or NameFields.Circle).ToList();
        var authors = facts.Where(f => f.Field is NameFields.Author or NameFields.Circle).Select(f => f.Value.Trim()).Where(v => v.Length > 0).ToList();

        foreach (var fact in facts)
        {
            switch (fact.Field)
            {
                case NameFields.Author when fact.Value.Trim().Length > 0:
                    tags.Add("作者:" + fact.Value.Trim());
                    break;
                case NameFields.Circle when fact.Value.Trim().Length > 0:
                    tags.Add("サークル:" + fact.Value.Trim());
                    break;
                case NameFields.Tag:
                    tags.Add(fact.Value);
                    break;
            }
        }

        // シリーズは話数・巻数のある作品だけ（ない作品は題そのものになるので付けない）
        if (facts.Any(f => f.Field is NameFields.Episode or NameFields.Volume)
            && AutoGrouping.SeriesKey(work.Title) is { Length: > 0 } series
            && !string.Equals(series, work.Title, StringComparison.Ordinal))
            tags.Add("シリーズ:" + series);

        // 値（「軸:値」は値の部分）。親フォルダー・【】[] の中身が、すでに読み取った値と同じなら重ねない
        var values = facts.Select(f => f.Value.Contains(':') ? f.Value[(f.Value.IndexOf(':') + 1)..] : f.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ParentFolderTag(work.SourcePath, authors) is { } folder && !values.Contains(folder))
            tags.Add("フォルダー:" + folder);
        var name = work.Unit == Core.Model.WorkUnit.Folder ? Path.GetFileName(work.SourcePath) : Path.GetFileNameWithoutExtension(work.SourcePath);
        foreach (Match match in Brackets().Matches(name))
        {
            var inner = match.Groups["in"].Value.Trim();
            if (IsBracketTag(inner) && !values.Contains(inner) && !authors.Any(a => a.Equals(inner, StringComparison.OrdinalIgnoreCase)))
                tags.Add(inner);
        }

        return tags.Select(TagNames.Clean)
            .Where(t => t.Length > 0 && TagNames.Validate(t) is null)
            .DistinctBy(TagNames.Key)
            .ToList();
    }

    /// <summary>
    /// 親フォルダーの名前（ルートの直下の作品は無し）。頭の並べ替え用の番号（「10_」「01 」）は除く。
    /// 「@」で始まるフォルダー（パターン P2・P4 が読む）と、作者・サークルと同じ名前（「作者 (サークル)」も）は付けない。
    /// </summary>
    private static string? ParentFolderTag(string sourcePath, IReadOnlyList<string> authors)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(sourcePath) ?? "");
        if (string.IsNullOrEmpty(parent) || parent.StartsWith('@'))
            return null;
        var name = SortPrefix().Replace(parent, "").Trim();
        if (name.Length == 0 || name.All(char.IsDigit))
            return null;
        if (authors.Any(a => name.Equals(a, StringComparison.OrdinalIgnoreCase) || name.StartsWith(a + " (", StringComparison.OrdinalIgnoreCase)))
            return null;
        return name;
    }

    /// <summary>【】・[] の中身でタグにするもの。品番・版数・解像度・日付・数字だけ・長すぎるものは除く。</summary>
    private static bool IsBracketTag(string inner) =>
        inner.Length is > 0 and <= 30 && !NotATag().IsMatch(inner);

    [GeneratedRegex(@"【(?<in>[^【】]+)】|\[(?<in>[^\[\]]+)\]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"^\d{1,4}[ _.\-]+")]
    private static partial Regex SortPrefix();

    // RJ01234567 / BJ123456 / d_123456 / v1.2 / ver1.0 / 1080p / 4K / 2024-01-01 / 20240101 / 数字・記号だけ
    [GeneratedRegex(@"^(?:[A-Za-z]{1,4}_?\d{3,}|v(?:er)?\.?\s*\d+(?:\.\d+)*[a-z]?|\d{3,4}p|[248]k|\d{4}[-./]\d{1,2}(?:[-./]\d{1,2})?|[\d\s.,\-_#]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex NotATag();
}
