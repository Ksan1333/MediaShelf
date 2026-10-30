using System.IO;
using System.Text.RegularExpressions;

namespace MediaShelf.App.Services;

/// <summary>再生の一覧の並べ方。</summary>
public static partial class PlaylistOrder
{
    /// <summary>
    /// 同じ曲の別形式を 1 つにまとめ、mp3 を残す（§5.6 の WAV/MP3 の重複版。主トラックは mp3: 2026-10-29 ユーザー決定）。
    /// 同じ曲 = 形式別のフォルダー（mp3 / wav / 【WAV】 など）を除いたフォルダーと、拡張子を除いた名前が同じ。
    /// mp3 がなければ最初のもの。並び順は呼び出し側で決める。
    /// </summary>
    public static IEnumerable<string> PreferMp3(IEnumerable<string> paths) =>
        paths.GroupBy(TrackKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.FirstOrDefault(p => Path.GetExtension(p).Equals(".mp3", StringComparison.OrdinalIgnoreCase)) ?? g.First());

    /// <summary>
    /// 同じ曲の別版のフォルダー（「SEあり / SEなし」のように、同じ曲名が別の一番上のフォルダーにもある）は、最初のフォルダーだけを残す
    /// （2026-10-29 ユーザー決定: 「続きから再生」「最初から再生」は最初のフォルダーだけを流す）。
    /// 「本編 / おまけ」のように曲名が重ならないフォルダーは残す。paths は作品の中での相対パスで、並べ終えたもの。
    /// preferred（v0.28.0。作品ごとに選んだ既定の版）が別版のフォルダーのどれかなら、最初のフォルダーの代わりにそれを残す。
    /// </summary>
    public static IReadOnlyList<int> FirstVariant(IReadOnlyList<string> paths, string? preferred = null)
    {
        var all = Enumerable.Range(0, paths.Count).ToList();
        var groups = all.GroupBy(i => Top(paths[i]), StringComparer.OrdinalIgnoreCase).ToList();
        if (groups.Count < 2 || groups[0].Key.Length == 0)
            return all;
        var keep = groups[0];
        if (preferred is not null && VariantFolders(paths).FirstOrDefault(v => v.Equals(preferred, StringComparison.OrdinalIgnoreCase)) is { } chosen)
            keep = groups.First(g => g.Key.Equals(chosen, StringComparison.OrdinalIgnoreCase));
        var names = keep.Select(i => Name(paths[i])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dropped = groups
            .Where(g => g != keep && g.Key.Length > 0 && g.Any(i => names.Contains(Name(paths[i]))))
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Where(i => !dropped.Contains(Top(paths[i]))).ToList();
    }

    /// <summary>
    /// 同じ曲の別版の一番上のフォルダー（v0.28.0）。最初のフォルダーと曲名が重なるフォルダー（最初のフォルダーを含む）を並びの順で返す。
    /// 別版がなければ空。
    /// </summary>
    public static IReadOnlyList<string> VariantFolders(IReadOnlyList<string> paths)
    {
        var groups = Enumerable.Range(0, paths.Count).GroupBy(i => Top(paths[i]), StringComparer.OrdinalIgnoreCase).ToList();
        if (groups.Count < 2 || groups[0].Key.Length == 0)
            return [];
        var first = groups[0].Select(i => Name(paths[i])).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var variants = groups.Skip(1).Where(g => g.Key.Length > 0 && g.Any(i => first.Contains(Name(paths[i])))).Select(g => g.Key).ToList();
        return variants.Count == 0 ? [] : [groups[0].Key, .. variants];
    }

    private static string Top(string p) => p.IndexOf(Path.DirectorySeparatorChar) is var i and > 0 ? p[..i] : "";

    private static string Name(string p) => Path.GetFileNameWithoutExtension(p);

    private static string TrackKey(string path)
    {
        var folders = (Path.GetDirectoryName(path) ?? "")
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Where(f => !FormatFolderPattern().IsMatch(f));
        return string.Join(Path.DirectorySeparatorChar, [.. folders, Path.GetFileNameWithoutExtension(path)]);
    }

    // mp3 / WAV版 / 【MP3】 / flac_24bit（後ろに英字が続く「mp3player」などは除く）
    [GeneratedRegex(@"^[\[【(（]?\s*(?:mp3|wav|flac|ogg|m4a|aac|opus|wma)(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex FormatFolderPattern();
}
