using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// ASMR Online の保存を終えたときの、作品のフォルダの片づけ（2026-11-12 ユーザー希望）。
/// 「ダウンロード中に中断したりすると新しくフォルダが生成されてしまうので、ダウンロード完了時点で同一名称（(1)がついてないやつ(1)がついてるやつなど）を消して、
/// 最後にダウンロードした方の(1)とか(2)を削除して整える」「フォルダ内に画像がないものについてはサイトのサムネをDLしてthumbnailとして配置」。
/// </summary>
public static partial class AsmrOneFolders
{
    /// <summary>サイトのサムネイルを置くときのファイル名（拡張子を除く）。</summary>
    public const string ThumbnailName = "thumbnail";

    static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".avif", ".jxl", ".tif", ".tiff", ".heic" };

    /// <summary>
    /// 保存し終えたフォルダ（keep）と同じ作品の、前の保存のフォルダ。名前が「作品名」「作品名 (1)」「作品名(2)」…で、
    /// 中のファイルがすべてこの作品のファイル（files の相対パス。取りかけの .part と置いたサムネイルも含む）のものだけ。
    /// 同じ名前でも別の作品や、ほかのファイルを足したフォルダは消さない。
    /// </summary>
    public static List<string> Duplicates(string creatorFolder, string name, string keep, IEnumerable<string> files)
    {
        var known = new HashSet<string>(files.Select(f => f.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
        var keepFull = Path.GetFullPath(keep).TrimEnd('\\');
        var pattern = new Regex($@"^{Regex.Escape(name)}(?:\s*\(\d+\))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var result = new List<string>();
        if (!Directory.Exists(creatorFolder)) return result;
        foreach (var dir in Directory.EnumerateDirectories(creatorFolder))
        {
            if (!pattern.IsMatch(Path.GetFileName(dir))) continue;
            if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), keepFull, StringComparison.OrdinalIgnoreCase)) continue;
            if (IsSameWork(dir, known)) result.Add(dir);
        }
        return result;
    }

    static bool IsSameWork(string dir, HashSet<string> known)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(dir, file);
                if (relative.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) relative = relative[..^5];
                if (known.Contains(relative) || IsPlacedThumbnail(relative)) continue;
                return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    static bool IsPlacedThumbnail(string relative) =>
        !relative.Contains('\\') && Path.GetFileNameWithoutExtension(relative).Equals(ThumbnailName, StringComparison.OrdinalIgnoreCase)
        && ImageExtensions.Contains(Path.GetExtension(relative));

    /// <summary>フォルダ（中のフォルダも）に画像が 1 つもない。</summary>
    public static bool HasNoImage(string folder) =>
        !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any(f => ImageExtensions.Contains(Path.GetExtension(f)));

    /// <summary>サイトのサムネイルの保存先（「作品のフォルダ\thumbnail.jpg」。拡張子は URL から。分からなければ .jpg）。</summary>
    public static string ThumbnailPath(string folder, string url)
    {
        var ext = Uri.TryCreate(url, UriKind.Absolute, out var u) ? Path.GetExtension(u.AbsolutePath) : "";
        return Path.Combine(folder, ThumbnailName + (ImageExtensions.Contains(ext) ? ext.ToLowerInvariant() : ".jpg"));
    }
}
