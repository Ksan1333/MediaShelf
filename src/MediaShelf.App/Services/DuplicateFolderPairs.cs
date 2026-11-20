using System.IO;

namespace MediaShelf.App.Services;

/// <summary>
/// フォルダーの組み合わせの 1 つ（2026-11-20 重複画面の段階③）。A・B はフォルダーのフルパス（並べたとき前のほうが A）。
/// Groups はこの組み合わせにまとめた組の数、Size は組の 1 件の大きさの合計（片方を残すと空く大きさの目安）。
/// </summary>
public sealed record DuplicateFolderPair(string Key, string A, string B, int Groups, long Size);

/// <summary>
/// 組をフォルダーの組み合わせに分けた結果。SameFolderGroups・SameFolderSize は「同じフォルダーの中」の組の数と大きさ。
/// KeysOf は組ごとの入る組み合わせの鍵（渡した組の順。フォルダーが 1 つだけの組は SameFolderKey）。
/// </summary>
public sealed record DuplicateFolderPairIndex(
    IReadOnlyList<DuplicateFolderPair> Pairs, int SameFolderGroups, long SameFolderSize, IReadOnlyList<IReadOnlySet<string>> KeysOf);

/// <summary>
/// 重複がフォルダーを丸ごとコピーしてできたときに、組の数ではなくフォルダーの組み合わせの数だけ決めれば済むように、組をフォルダーの組み合わせにまとめる
/// （2026-11-20 ユーザー希望「フォルダごとに決定するとか」。重複画面の操作改善の仕様書の段階③）。
/// - 組ごとに、ファイルのあるフォルダー（その場所ちょうど）を集める。1 つだけの組は「同じフォルダーの中」にまとめる（自動で選ぶの名前と日時の規則で決める）
/// - 2 つ以上の組では、2 つずつの組み合わせごとに、両方のフォルダー名（末尾）が同じ間は 1 つ上どうしの組み合わせにまとめる。名前が違うところ・
///   探したフォルダー・ドライブの一番上に着いたところで止める（片方がもう片方の中になるところでも止める。両側のファイルを分けられなくなるため）。
///   例: D:\Downloads\作品X\Disc1 と E:\Lib\作者^A\作品X\Disc1 は、D:\Downloads と E:\Lib\作者^A の組み合わせになり、下のフォルダーごとに分かれない
/// - 組み合わせごとに組の数と大きさを足し、大きさの大きい順に並べる
/// </summary>
public static class DuplicateFolderPairs
{
    public const string Prefix = "pair:";

    /// <summary>「フォルダーの組」（全部の組）。</summary>
    public const string AllKey = "pair:all";

    /// <summary>「同じフォルダーの中」。</summary>
    public const string SameFolderKey = "pair:same";

    /// <summary>「ほか N 組み合わせ」（出していない組み合わせの数を知らせるだけ）。</summary>
    public const string MoreKey = "pair:more";

    public static DuplicateFolderPairIndex Of(IReadOnlyList<(IReadOnlyList<string> Files, long Size)> groups, IEnumerable<string> searchRoots)
    {
        var roots = searchRoots.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pairs = new Dictionary<string, Totals>(StringComparer.Ordinal);
        var keysOf = new List<IReadOnlySet<string>>(groups.Count);
        var same = 0;
        var sameSize = 0L;
        foreach (var (files, size) in groups)
        {
            var folders = files.Select(f => Path.GetDirectoryName(f) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            if (folders.Count < 2)
            {
                keys.Add(SameFolderKey);
                same++;
                sameSize += size;
            }
            for (var i = 0; i < folders.Count; i++)
            {
                for (var j = i + 1; j < folders.Count; j++)
                {
                    var (a, b) = Reduce(folders[i], folders[j], roots);
                    if (string.Compare(a, b, StringComparison.OrdinalIgnoreCase) > 0)
                        (a, b) = (b, a);
                    var key = KeyOf(a, b);
                    if (!keys.Add(key))
                        continue; // 1 つの組を同じ組み合わせに 2 回は数えない
                    if (!pairs.TryGetValue(key, out var totals))
                        pairs[key] = totals = new Totals(a, b);
                    totals.Groups++;
                    totals.Size += size;
                }
            }
            keysOf.Add(keys);
        }
        var sorted = pairs.Select(p => new DuplicateFolderPair(p.Key, p.Value.A, p.Value.B, p.Value.Groups, p.Value.Size))
            .OrderByDescending(p => p.Size).ThenByDescending(p => p.Groups).ThenBy(p => p.Key, StringComparer.Ordinal)
            .ToList();
        return new DuplicateFolderPairIndex(sorted, same, sameSize, keysOf);
    }

    public static string KeyOf(string a, string b) => Prefix + a.ToUpperInvariant() + "|" + b.ToUpperInvariant();

    /// <summary>ファイルが組み合わせのどちらの側か（0 が A、1 が B、どちらでもなければ -1）。両方の中にあるときは深いほうの側。</summary>
    public static int SideOf(string file, DuplicateFolderPair pair)
    {
        var inA = IsInside(file, pair.A);
        var inB = IsInside(file, pair.B);
        if (inA && inB)
            return pair.A.Length >= pair.B.Length ? 0 : 1; // 片方がもう片方の中: 長いほうが深い
        return inA ? 0 : inB ? 1 : -1;
    }

    /// <summary>フォルダーの末尾の名前（ドライブの一番上ならドライブ）。</summary>
    public static string NameOf(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    private static (string A, string B) Reduce(string a, string b, HashSet<string> roots)
    {
        while (!IsTop(a, roots) && !IsTop(b, roots)
            && string.Equals(Path.GetFileName(a), Path.GetFileName(b), StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(a) is { } upA && Path.GetDirectoryName(b) is { } upB
            && !IsSameOrInside(upA, upB) && !IsSameOrInside(upB, upA))
        {
            (a, b) = (upA, upB);
        }
        return (a, b);
    }

    private static bool IsTop(string folder, HashSet<string> roots) => roots.Contains(folder) || Path.GetDirectoryName(folder) is null;

    private static bool IsSameOrInside(string path, string folder) =>
        string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(folder), StringComparison.OrdinalIgnoreCase) || IsInside(path, folder);

    /// <summary>path が folder の中（下の階層も含む。folder そのものは含まない。ドライブの一番上「D:\」も扱う）。</summary>
    private static bool IsInside(string path, string folder)
    {
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Totals(string a, string b)
    {
        public string A { get; } = a;

        public string B { get; } = b;

        public int Groups { get; set; }

        public long Size { get; set; }
    }
}
