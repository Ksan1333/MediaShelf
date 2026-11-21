using System.IO;

namespace MediaShelf.App.Services;

/// <summary>
/// フォルダーの組み合わせの 1 つ（2026-11-20 重複画面の段階③）。Sides はフォルダーのフルパス（並べた順。2 つか、それより多い）。
/// Groups はこの組み合わせにまとめた組の数、Size は組の 1 件の大きさの合計（1 か所だけ残すと空く大きさの目安）。
/// 2026-11-21: 3 か所以上にある組も、その全部のフォルダーの組み合わせ 1 つに入れる（前は 2 つずつの組み合わせのすべてに入れていた）。
/// </summary>
public sealed record DuplicateFolderPair(string Key, IReadOnlyList<string> Sides, int Groups, long Size);

/// <summary>
/// いくつもの組み合わせに出てくるフォルダー（2026-11-21 ユーザー希望「2016というフォルダが色んな組にあってめんどい。まとめてやりたい」）。
/// Path は組み合わせの側のフォルダーそのもの、Pairs はそれが入る組み合わせの数、Groups・Size はそれらの組み合わせの組の数と大きさの合計。
/// </summary>
public sealed record DuplicateFolderEntry(string Key, string Path, int Pairs, int Groups, long Size);

/// <summary>
/// 組をフォルダーの組み合わせに分けた結果。Folders は 2 つ以上の組み合わせに出てくるフォルダー（大きい順）。
/// SameFolderGroups・SameFolderSize は「同じフォルダーの中」の組の数と大きさ。KeysOf は組ごとの入る組み合わせの鍵（渡した組の順。
/// フォルダーが 1 つだけの組は SameFolderKey）。
/// </summary>
public sealed record DuplicateFolderPairIndex(
    IReadOnlyList<DuplicateFolderPair> Pairs, IReadOnlyList<DuplicateFolderEntry> Folders, int SameFolderGroups, long SameFolderSize, IReadOnlyList<string> KeysOf)
{
    private Dictionary<string, DuplicateFolderPair>? _pairs;
    private Dictionary<string, DuplicateFolderEntry>? _folders;

    /// <summary>鍵から組み合わせを引く（ないときは null）。</summary>
    public DuplicateFolderPair? PairOf(string key) => (_pairs ??= Pairs.ToDictionary(p => p.Key, StringComparer.Ordinal)).GetValueOrDefault(key);

    /// <summary>鍵からフォルダーを引く（ないときは null）。</summary>
    public DuplicateFolderEntry? FolderOf(string key) => (_folders ??= Folders.ToDictionary(f => f.Key, StringComparer.Ordinal)).GetValueOrDefault(key);
}

/// <summary>
/// 重複がフォルダーを丸ごとコピーしてできたときに、組の数ではなくフォルダーの組み合わせの数だけ決めれば済むように、組をフォルダーの組み合わせにまとめる
/// （2026-11-20 ユーザー希望「フォルダごとに決定するとか」。重複画面の操作改善の仕様書の段階③）。
/// - 組ごとに、ファイルのあるフォルダー（その場所ちょうど）を集める。1 つだけの組は「同じフォルダーの中」にまとめる（自動で選ぶの名前と日時の規則で決める）
/// - 2 つ以上の組では、全部のフォルダー名（末尾）が同じ間は、全部を 1 つ上にしてまとめる。名前が違うところ・探したフォルダー・ドライブの一番上に
///   着いたところで止める（どれかがほかのどれかの中になるところでも止める。それぞれの側のファイルを分けられなくなるため）。
///   例: D:\Downloads\作品X\Disc1 と E:\Lib\作者^A\作品X\Disc1 は、D:\Downloads と E:\Lib\作者^A の組み合わせになり、下のフォルダーごとに分かれない
/// - 組はちょうど 1 つの組み合わせに入る（2026-11-21 ユーザー指摘「2025⇔2016なのに2025と2016以外のフォルダのファイルもあるのいやだな」。
///   3 か所にある組は「A ⇔ B ⇔ C」）。組み合わせごとに組の数と大きさを足し、大きさの大きい順に並べる
/// - 2 つ以上の組み合わせに出てくるフォルダーを、組み合わせをまたいでまとめて決められるように数える（同日のユーザー希望「まとめてやりたい」）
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

    /// <summary>「フォルダー」（2026-11-21。全部の組）。</summary>
    public const string FoldersKey = "pair:folders";

    /// <summary>「ほか N フォルダー」（出していないフォルダーの数を知らせるだけ）。</summary>
    public const string FolderMoreKey = "pair:folders-more";

    /// <summary>フォルダーの鍵の頭（うしろはフォルダーのフルパスの大文字）。</summary>
    public const string FolderPrefix = "pair:folder:";

    public static DuplicateFolderPairIndex Of(IReadOnlyList<(IReadOnlyList<string> Files, long Size)> groups, IEnumerable<string> searchRoots)
    {
        var roots = searchRoots.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pairs = new Dictionary<string, Totals>(StringComparer.Ordinal);
        var keysOf = new List<string>(groups.Count);
        var same = 0;
        var sameSize = 0L;
        foreach (var (files, size) in groups)
        {
            var folders = files.Select(f => Path.GetDirectoryName(f) ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (folders.Count < 2)
            {
                keysOf.Add(SameFolderKey);
                same++;
                sameSize += size;
                continue;
            }
            var sides = Reduce(folders, roots).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var key = KeyOf(sides);
            if (!pairs.TryGetValue(key, out var totals))
                pairs[key] = totals = new Totals(sides);
            totals.Groups++;
            totals.Size += size;
            keysOf.Add(key);
        }
        var sorted = pairs.Select(p => new DuplicateFolderPair(p.Key, p.Value.Sides, p.Value.Groups, p.Value.Size))
            .OrderByDescending(p => p.Size).ThenByDescending(p => p.Groups).ThenBy(p => p.Key, StringComparer.Ordinal)
            .ToList();
        return new DuplicateFolderPairIndex(sorted, FoldersOf(sorted), same, sameSize, keysOf);
    }

    /// <summary>組み合わせの鍵（並べた側のフルパスの大文字を「|」でつなぐ。パスに「|」は使えないので見分けられる）。</summary>
    public static string KeyOf(IEnumerable<string> sides) => Prefix + string.Join("|", sides.Select(s => s.ToUpperInvariant()));

    /// <summary>フォルダーの鍵。</summary>
    public static string FolderKeyOf(string folder) => FolderPrefix + folder.ToUpperInvariant();

    /// <summary>ファイルが組み合わせのどの側か（Sides の位置。どれでもなければ -1）。いくつもの側の中にあるときは深い側。</summary>
    public static int SideOf(string file, DuplicateFolderPair pair)
    {
        var side = -1;
        for (var i = 0; i < pair.Sides.Count; i++)
        {
            if (IsInside(file, pair.Sides[i]) && (side < 0 || pair.Sides[i].Length > pair.Sides[side].Length))
                side = i;
        }
        return side;
    }

    /// <summary>フォルダーの末尾の名前（ドライブの一番上ならドライブ）。</summary>
    public static string NameOf(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    /// <summary>2 つ以上の組み合わせに出てくるフォルダー（大きい順）。組はちょうど 1 つの組み合わせに入るので、組の数は重ならない。</summary>
    private static List<DuplicateFolderEntry> FoldersOf(IReadOnlyList<DuplicateFolderPair> pairs)
    {
        var folders = new Dictionary<string, FolderTotals>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pairs)
        {
            foreach (var side in pair.Sides)
            {
                if (!folders.TryGetValue(side, out var totals))
                    folders[side] = totals = new FolderTotals(side);
                totals.Pairs++;
                totals.Groups += pair.Groups;
                totals.Size += pair.Size;
            }
        }
        return folders.Values.Where(f => f.Pairs >= 2)
            .Select(f => new DuplicateFolderEntry(FolderKeyOf(f.Path), f.Path, f.Pairs, f.Groups, f.Size))
            .OrderByDescending(f => f.Size).ThenByDescending(f => f.Groups).ThenBy(f => f.Key, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>全部のフォルダー名（末尾）が同じ間は、全部を 1 つ上にする（2 つのときは前の 2 つずつの組み合わせと同じまとめ方）。</summary>
    private static List<string> Reduce(List<string> folders, HashSet<string> roots)
    {
        while (folders.All(f => !IsTop(f, roots))
            && folders.Skip(1).All(f => string.Equals(Path.GetFileName(f), Path.GetFileName(folders[0]), StringComparison.OrdinalIgnoreCase)))
        {
            var ups = folders.Select(f => Path.GetDirectoryName(f)!).ToList(); // 一番上ではないので親がある
            if (Overlaps(ups))
                break;
            folders = ups;
        }
        return folders;
    }

    /// <summary>どれかがほかのどれかと同じか、その中か。</summary>
    private static bool Overlaps(List<string> folders)
    {
        for (var i = 0; i < folders.Count; i++)
        {
            for (var j = i + 1; j < folders.Count; j++)
            {
                if (IsSameOrInside(folders[i], folders[j]) || IsSameOrInside(folders[j], folders[i]))
                    return true;
            }
        }
        return false;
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

    private sealed class Totals(IReadOnlyList<string> sides)
    {
        public IReadOnlyList<string> Sides { get; } = sides;

        public int Groups { get; set; }

        public long Size { get; set; }
    }

    private sealed class FolderTotals(string path)
    {
        public string Path { get; } = path;

        public int Pairs { get; set; }

        public int Groups { get; set; }

        public long Size { get; set; }
    }
}
