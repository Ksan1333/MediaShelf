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
