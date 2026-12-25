using System.Text.RegularExpressions;
using MediaShelf.Core.Model;

namespace MediaShelf.Core.Bundles;

/// <summary>作品の種類（「漫画」「同人誌」「ファンサイト」など）1 つ。</summary>
/// <param name="Key">覚えるときの名前。</param>
/// <param name="OpenAs">入れられる中身（null はどれでも）。</param>
/// <param name="IsGeneral">中身で決めるときの入れ先（「画像」「音声」など。「架空の動画集」のように用途を決めた種類は false）。</param>
public sealed record BundleKind(string Key, string Name, MediaKind? OpenAs, bool IsGeneral = false)
{
    /// <summary>本の種類には、画像のままの本やイラストも入れる。中身の分からないもの（開けない ZIP など）は、どの種類にも入れられる。</summary>
    public bool Holds(MediaKind kind) => OpenAs is null || OpenAs == kind || kind == MediaKind.Mixed || OpenAs == MediaKind.Manga && kind == MediaKind.Image;
}

/// <summary>今のメディアの設定から分かること（このフォルダーの中は、この種類）。</summary>
/// <param name="IsExcluded">このフォルダーの中は、この種類にしない。</param>
public sealed record KindPlace(string Path, string Kind, bool IsExcluded = false);

/// <summary>種類が何から決まったか。</summary>
public enum KindReason
{
    /// <summary>作品の中身（動画・本・画像…）。</summary>
    Contents,

    /// <summary>今のメディアの対象フォルダー。</summary>
    Media,

    /// <summary>フォルダーの名前の言葉（「商業」「fantia」）。</summary>
    Word,

    /// <summary>使う人が選んだ。</summary>
    Chosen,
}

/// <summary>種類を聞く所 1 つ（フォルダー 1 つか、「fantia」のような名前のフォルダーの集まり）。</summary>
/// <param name="Folders">フォルダー 1 つか、同じ言葉のフォルダー（作品の多い順）。</param>
/// <param name="Word">集まりなら、その言葉。</param>
/// <param name="Kind">今の種類（中身で決めるなら null）。</param>
/// <param name="Kinds">選べる種類（中の作品の 1 割以上を入れられるもの）。</param>
public sealed record KindSpot(string Key, IReadOnlyList<BundleFolder> Folders, string? Word, BundleKind? Kind, KindReason Reason, IReadOnlyList<BundleKind> Kinds);

/// <summary>フォルダーの名前から分かる種類の言葉（「@@商業」→「商業誌」）。</summary>
public static partial class KindWords
{
    public const string Fan = "ファンサイト";

    private static readonly Dictionary<string, string> Words = new (string Kind, string Words)[]
    {
        ("商業誌", "商業 商業誌 商業本 単行本 商業単行本 成年コミック"),
        ("同人誌", "同人 同人誌 同人本 doujin doujinshi dojin dojinshi"),
        (Fan, "fan fans fansite fantia fanbox pixivfanbox patreon ファン ファンサイト ファンティア ファンボックス 支援サイト"),
    }.SelectMany(x => x.Words.Split(' ').Select(w => (Word: w, x.Kind))).ToDictionary(x => x.Word, x => x.Kind, StringComparer.Ordinal);

    /// <summary>印と番号を除いた名前の全体が言葉と同じときだけ（「ファンタジー」は拾わない）。</summary>
    public static string? Of(string folderName) => Words.GetValueOrDefault(Edges().Replace(FolderNames.Normalize(folderName).ToLowerInvariant(), "").Replace(" ", "", StringComparison.Ordinal));

    internal static MediaKind? OpenAs(string kind) => kind == Fan ? null : MediaKind.Manga;

    [GeneratedRegex(@"^[\W\d_]+|[\W\d_]+$")]
    private static partial Regex Edges();
}

/// <summary>
/// 作品を種類に分ける（2026-12-25 ユーザー「漫画を同人誌とかエロ同人誌とか商業誌とかファンに分けるときどうすればいい？」）。
/// 種類は 1 作品ごとに決まる。いちばん近いフォルダーで決めたものが勝ち、同じフォルダーなら、使う人が選んだもの → 今のメディアの設定 → 名前の言葉の順。
/// その種類に入れられない中身（本の種類の中の動画など）は外のフォルダーの決まりに従い、何もなければ中身で決める。
/// </summary>
public sealed class KindSorter
{
    /// <summary>「中身で決める」を選んだときに覚える値。</summary>
    public const string ByContents = "";

    private const int MostChildren = 20;

    private static readonly MediaKind[] Contents = [MediaKind.Mixed, MediaKind.Video, MediaKind.Audio, MediaKind.Manga, MediaKind.Game, MediaKind.Image];

    private readonly IReadOnlyList<BundleFolder> _roots;
    private readonly IReadOnlyDictionary<string, string> _choices;
    private readonly Dictionary<string, BundleKind> _byKey;
    private readonly Dictionary<string, BundleKind> _byWord = new(StringComparer.Ordinal);
    private readonly ILookup<string, KindPlace> _places;
    private readonly string[] _plain;
    private readonly Dictionary<BundleFolder, (BundleKind? Kind, KindReason Reason, int[] Counts)> _found = [];
    private readonly Dictionary<BundleItem, string> _items = new(ReferenceEqualityComparer.Instance);

    /// <param name="kinds">種類（並べる順）。</param>
    /// <param name="choices">「folder:パス」か「word:言葉」→ 種類の Key（<see cref="ByContents"/> は中身で決める）。</param>
    public KindSorter(IReadOnlyList<BundleFolder> roots, IReadOnlyList<BundleKind> kinds, IReadOnlyList<KindPlace> places, IReadOnlyDictionary<string, string> choices)
    {
        (_roots, _choices) = (roots, choices);
        var all = kinds.ToList();
        _places = places.ToLookup(p => p.Path.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase);
        var words = roots.SelectMany(r => r.Below()).Select(f => (Folder: f, Word: KindWords.Of(f.Name))).Where(x => x.Word is not null).ToList();
        foreach (var word in words.Select(x => x.Word!).Distinct())
        {
            // 同じ名前の種類 → その言葉のフォルダーを対象にしている種類 → なければ、その言葉の種類を足す
            var kind = all.FirstOrDefault(k => k.Name == word) ?? places.Where(p => !p.IsExcluded && KindWords.Of(LastName(p.Path)) == word).Select(p => all.Find(k => k.Key == p.Kind)).FirstOrDefault(k => k is not null);
            if (kind is null)
                all.Add(kind = new("word:" + word, word, KindWords.OpenAs(word)));
            _byWord[word] = kind;
        }
        _plain = [.. Contents.Select(c =>
        {
            var kind = all.FirstOrDefault(k => k.OpenAs == c && k.IsGeneral);
            if (kind is null)
                all.Add(kind = new($"contents:{c}", NameOf(c), c, true));
            return kind.Key;
        })];
        _byKey = all.DistinctBy(k => k.Key).ToDictionary(k => k.Key, StringComparer.Ordinal);
        foreach (var root in roots)
        {
            // 入れたフォルダーが、メディアの対象フォルダーの中にあるとき（「漫画\作者A」だけを入れたなど）
            var (map, kind) = (_plain, (BundleKind?)null);
            foreach (var above in _places.Where(p => root.Path.StartsWith(p.Key + '\\', StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Key.Length))
                (map, kind, _) = Apply([.. above], map, (kind, KindReason.Media));
            Visit(root, map, (kind, kind is null ? KindReason.Contents : KindReason.Media));
        }
        var used = _items.Values.ToHashSet(StringComparer.Ordinal);
        Kinds = [.. all.Where(k => used.Contains(k.Key) || kinds.Contains(k) || _byWord.ContainsValue(k))];
    }

    /// <summary>選べる種類（作品のないものも）。</summary>
    public IReadOnlyList<BundleKind> Kinds { get; }

    public static string FolderKey(string path) => "folder:" + path;

    public static string WordKey(string word) => "word:" + word;

    public string KindOf(BundleItem item) => _items.GetValueOrDefault(item, "");

    /// <summary>
    /// このフォルダーに効いている種類（中身で決めるなら null）と、その理由。中の作品をほとんど入れられない種類
    /// （写真ばかりのフォルダーが「ゲーム」の対象にもなっているときなど）は、選んだのでなければ、中身で決めているとみなす。
    /// </summary>
    public (BundleKind? Kind, KindReason Reason) Of(BundleFolder folder) => _found.TryGetValue(folder, out var found)
        && (found.Kind is null || found.Reason == KindReason.Chosen || HoldsSome(found.Kind, found.Counts)) ? (found.Kind, found.Reason) : (null, KindReason.Contents);

    public BundleKind? Find(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>聞く所: 入れたフォルダーのすぐ下（多すぎれば入れたフォルダー）・今のメディアの対象フォルダー・種類の言葉のフォルダー。</summary>
    public IReadOnlyList<KindSpot> Spots()
    {
        var folders = new List<BundleFolder>();
        foreach (var root in _roots.Where(r => r.Total > 0))
        {
            var listed = root.Folders.Count <= MostChildren;
            if (!listed || root.Items.Count > 0 || _places.Contains(root.Path.TrimEnd('\\')))
                folders.Add(root);
            if (listed)
                folders.AddRange(root.Folders.Values.OrderBy(f => f.Name, NaturalStringComparer.Instance));
            folders.AddRange(root.Below().Where(f => _places[f.Path].Any(p => !p.IsExcluded)));
        }
        var spots = folders.Distinct().Select(f => (Folder: f, Found: Of(f))).Select(x => new KindSpot(FolderKey(x.Folder.Path), [x.Folder], null, x.Found.Kind, x.Found.Reason, KindsFor([x.Folder]))).ToList();
        var shown = folders.ToHashSet();
        foreach (var (word, kind) in _byWord)
        {
            var same = _roots.SelectMany(r => r.Below()).Where(f => KindWords.Of(f.Name) == word && !shown.Contains(f)).OrderByDescending(f => f.Total).ToList();
            if (same.Count == 0)
                continue;
            var chosen = _choices.TryGetValue(WordKey(word), out var key);
            spots.Add(new(WordKey(word), same, word, chosen ? Find(key!) : kind, chosen ? KindReason.Chosen : KindReason.Word, KindsFor(same)));
        }
        return spots;
    }

    /// <summary>中の作品の 1 割以上を入れられる種類。</summary>
    public IReadOnlyList<BundleKind> KindsFor(IReadOnlyList<BundleFolder> folders)
    {
        var counts = new int[Contents.Length];
        foreach (var folder in folders)
            if (_found.TryGetValue(folder, out var found))
                Add(counts, found.Counts);
        return [.. Kinds.Where(k => HoldsSome(k, counts))];
    }

    private static bool HoldsSome(BundleKind kind, int[] counts) => counts.Where((_, i) => kind.Holds(Contents[i])).Sum() * 10 >= counts.Sum();

    private static void Add(int[] counts, int[] more)
    {
        for (var i = 0; i < counts.Length; i++)
            counts[i] += more[i];
    }

    /// <returns>中の作品の数（中身ごと）。</returns>
    private int[] Visit(BundleFolder folder, string[] outer, (BundleKind? Kind, KindReason Reason) inherited)
    {
        var (map, kind, reason) = Decide(folder, outer, inherited);
        var counts = new int[Contents.Length];
        foreach (var item in folder.Items)
        {
            var at = Math.Max(0, Array.IndexOf(Contents, item.Kind));
            counts[at]++;
            _items[item] = map[at];
        }
        foreach (var child in folder.Folders.Values)
            Add(counts, Visit(child, map, (kind, reason)));
        _found[folder] = (kind, reason, counts);
        return counts;
    }

    private (string[] Map, BundleKind? Kind, KindReason Reason) Decide(BundleFolder folder, string[] outer, (BundleKind? Kind, KindReason Reason) inherited)
    {
        if (_choices.TryGetValue(FolderKey(folder.Path), out var own))
            return Use(own, KindReason.Chosen);
        var here = _places[folder.Path.TrimEnd('\\')].ToList();
        if (here.Count > 0)
            return Apply(here, outer, inherited);
        if (folder.Parent is not null && KindWords.Of(folder.Name) is { } word)
            return _choices.TryGetValue(WordKey(word), out var chosen) ? Use(chosen, KindReason.Chosen) : Use(_byWord[word].Key, KindReason.Word);
        return (outer, inherited.Kind, inherited.Reason);

        (string[], BundleKind?, KindReason) Use(string key, KindReason reason) => Find(key) is not { } kind
            ? (_plain, null, reason)
            : ([.. Contents.Select((c, i) => kind.Holds(c) ? kind.Key : outer[i])], kind, reason);
    }

    private (string[] Map, BundleKind? Kind, KindReason Reason) Apply(IReadOnlyList<KindPlace> here, string[] outer, (BundleKind? Kind, KindReason Reason) inherited)
    {
        var barred = here.Where(p => p.IsExcluded).Select(p => p.Kind).ToHashSet(StringComparer.Ordinal);
        var kinds = here.Where(p => !p.IsExcluded).Select(p => Find(p.Kind)).OfType<BundleKind>().ToList();
        string[] map = [.. Contents.Select((c, i) => (kinds.Find(k => k.OpenAs == c) ?? kinds.Find(k => k.Holds(c)))?.Key ?? (barred.Contains(outer[i]) ? _plain[i] : outer[i]))];
        // 「動画も本も画像も」のように、いくつものメディアの対象になっている所は、中身で決めているのと同じ
        return kinds.Count == 0 ? (map, inherited.Kind is { } k && barred.Contains(k.Key) ? null : inherited.Kind, inherited.Reason)
            : (map, kinds.Count == 1 ? kinds[0] : null, KindReason.Media);
    }

    private static string LastName(string path) => System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));

    private static string NameOf(MediaKind kind) => kind switch
    {
        MediaKind.Video => "動画",
        MediaKind.Audio => "音声",
        MediaKind.Manga => "本",
        MediaKind.Game => "ゲーム",
        MediaKind.Image => "画像",
        _ => "その他",
    };
}
