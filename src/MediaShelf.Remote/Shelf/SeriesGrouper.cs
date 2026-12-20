using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Remote.Shelf;

/// <summary>名前から読んだ巻の印。Number は並べる順（上=1・中=2・下=3、前編=1・後編=3、完・最終巻はいちばん後ろ）。</summary>
public sealed record VolumeMark(string BaseTitle, string Key, double? Number, string? Label);

/// <summary>まとめた 1 冊。</summary>
public sealed record SeriesVolume(ShelfWork Work, double? Number, string Label, bool Duplicate);

/// <summary>まとめたシリーズ。Manual は手で作ったもの。</summary>
public sealed record SeriesGroup(string Id, string Title, string? Author, IReadOnlyList<SeriesVolume> Volumes, bool Manual);

/// <summary>
/// 巻をシリーズにまとめる（設計書 5.1）。名前から巻の印を除いた残り（シリーズの鍵）が同じで、
/// 「作者が同じ」か「同じフォルダーにある」作品を、一つのシリーズにする。巻の番号がぶつかったら、まとめたまま「重複」の印を付ける。
/// 手で直したもの（SeriesOverride）は自動の判定より優先する。2 冊以上にならないものはシリーズにしない（手で作ったものは 1 冊でもシリーズ）。
/// 純粋な関数（ファイルも DB も見ない）。
/// </summary>
public static partial class SeriesGrouper
{
    public const double LastNumber = 1_000_000;

    [GeneratedRegex(@"第\s*(\d{1,4}|[一二三四五六七八九十]+)\s*巻")]
    private static partial Regex DaiKan();
    [GeneratedRegex(@"[\s_\-]*(\d{1,4})\s*巻$")]
    private static partial Regex NKanEnd();
    [GeneratedRegex(@"(?:^|[\s_\-])(vol|Vol|VOL|v|V)\.?\s*(\d{1,4})\b", RegexOptions.None)]
    private static partial Regex Vol();
    [GeneratedRegex(@"[\s_\-]*[\(\[]\s*(\d{1,4})\s*[\)\]]\s*$")]
    private static partial Regex Bracket();
    [GeneratedRegex(@"(?:[\s_\-]+|(?<=[^\d\s]))(\d{1,3})$")]
    private static partial Regex TrailingNumber();
    [GeneratedRegex(@"(?:[\s_\-]+(上|中|下)巻?|(上|中|下)巻)$")]
    private static partial Regex UpperLower();
    [GeneratedRegex(@"[\s_\-]*(前編|中編|後編)$")]
    private static partial Regex Part();
    [GeneratedRegex(@"[\s_\-]*(最終巻|完結編|完)$")]
    private static partial Regex Final();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>名前をそろえる：NFKC（全角・半角をそろえる）、続けた空白を 1 つに。</summary>
    public static string Normalize(string s) => Spaces().Replace(Nfkc(s), " ").Trim();

    /// <summary>NFKC。文字の形が壊れた名前（片割れのサロゲート）は、そのまま使う。</summary>
    internal static string Nfkc(string s)
    {
        try { return s.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { return s; }
    }

    private static string KeyOf(string baseTitle) => baseTitle.Trim(' ', '-', '_', ':', '・', '~', '〜').ToLowerInvariant();

    /// <summary>一〜九十九の漢数字を数にする（読めなければ null）。</summary>
    public static int? KanjiNumber(string s)
    {
        static int D(char c) => "一二三四五六七八九".IndexOf(c) + 1;
        if (s.Length == 0) return null;
        var ten = s.IndexOf('十');
        if (ten < 0) return s.Length == 1 && D(s[0]) > 0 ? D(s[0]) : null;
        var tens = ten == 0 ? 1 : ten == 1 && D(s[0]) > 0 ? D(s[0]) : -1;
        if (tens < 0) return null;
        var rest = s[(ten + 1)..];
        if (rest.Length == 0) return tens * 10;
        return rest.Length == 1 && D(rest[0]) > 0 ? tens * 10 + D(rest[0]) : null;
    }

    private static double? NumberOf(string s) => int.TryParse(s, out var n) ? n : KanjiNumber(s);

    /// <summary>名前から巻の印を見つけて外す。巻の印がなければ Number と Label は null。</summary>
    public static VolumeMark Parse(string title)
    {
        var t = Normalize(title);
        VolumeMark Make(Match m, double? n, string? label = null)
        {
            var before = t[..m.Index].Trim();
            var after = t[(m.Index + m.Length)..].Trim();
            // 巻の印のあとに副題がある（「第3巻 〇〇編」）ときは、前を名前にする。前がなければ後ろ
            var baseTitle = before.Length > 0 ? before : after;
            var lab = label ?? (t[m.Index..].Trim() is { Length: > 0 } x ? x : m.Value.Trim());
            return new VolumeMark(baseTitle.Trim(' ', '-', '_'), KeyOf(baseTitle), n, lab.TrimStart(' ', '-', '_'));
        }

        static double Num(string x) => double.Parse(x, System.Globalization.CultureInfo.InvariantCulture);
        var attempts = new (Regex Re, Func<Match, double?> N, Func<Match, string?>? Label)[]
        {
            (DaiKan(), m => NumberOf(m.Groups[1].Value), null),
            (Final(), _ => LastNumber, null),
            (NKanEnd(), m => Num(m.Groups[1].Value), null),
            (Vol(), m => Num(m.Groups[2].Value), null),
            (Bracket(), m => Num(m.Groups[1].Value), null),
            (Part(), m => m.Groups[1].Value switch { "前編" => 1, "中編" => 2, _ => 3 }, null),
            (UpperLower(), m => (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) switch { "上" => 1, "中" => 2, _ => 3 }, null),
            (TrailingNumber(), m => Num(m.Groups[1].Value), m => m.Groups[1].Value),
        };
        foreach (var (re, n, label) in attempts)
        {
            var m = re.Match(t);
            if (!m.Success || n(m) is not double num) continue;
            // 巻の印の前に名前がないもの（「第3巻」だけ・「第 3巻」）は巻の印とみなさない
            var before = t[..m.Index].Trim();
            if (before.Length == 0 || before.EndsWith('第')) continue;
            return Make(m, num, label?.Invoke(m));
        }
        return new VolumeMark(t, KeyOf(t), null, null);
    }

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12];

    /// <summary>作品をシリーズとそれ以外に分ける。</summary>
    public static (IReadOnlyList<SeriesGroup> Series, IReadOnlyList<ShelfWork> Singles) Group(IReadOnlyList<ShelfWork> works, IReadOnlyList<SeriesOverride> overrides)
    {
        var ov = overrides.GroupBy(o => o.WorkId).ToDictionary(g => g.Key, g => g.Last());
        var marks = works.ToDictionary(w => w.Id, w => Parse(w.Title));
        var series = new List<SeriesGroup>();
        var used = new HashSet<string>();

        // 1. 手で作ったシリーズ
        foreach (var g in works.Where(w => ov.TryGetValue(w.Id, out var o) && o is { Excluded: false, SeriesId: not null }).GroupBy(w => ov[w.Id].SeriesId!))
        {
            var list = g.ToList();
            var title = list.Select(w => ov[w.Id].SeriesTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? marks[list[0].Id].BaseTitle;
            series.Add(Build(g.Key, title, list, marks, ov, manual: true));
            used.UnionWith(list.Select(w => w.Id));
        }

        // 2. 自動：シリーズの鍵が同じで、作者が同じか同じフォルダーのものをつなぐ
        var candidates = works.Where(w => !used.Contains(w.Id) && !(ov.TryGetValue(w.Id, out var o) && o.Excluded) && marks[w.Id].Number is not null && marks[w.Id].Key.Length > 0).ToList();
        foreach (var bucket in candidates.GroupBy(w => marks[w.Id].Key))
        {
            var items = bucket.ToList();
            var parent = Enumerable.Range(0, items.Count).ToArray();
            int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
            static string? Norm(string? s) => string.IsNullOrWhiteSpace(s) ? null : Normalize(s).ToLowerInvariant();
            for (var i = 0; i < items.Count; i++)
            {
                for (var j = i + 1; j < items.Count; j++)
                {
                    var sameAuthor = Norm(items[i].Author) is { } a && a == Norm(items[j].Author);
                    var sameFolder = items[i].Folder is { } f && string.Equals(f, items[j].Folder, StringComparison.OrdinalIgnoreCase);
                    if (sameAuthor || sameFolder) parent[Find(i)] = Find(j);
                }
            }
            foreach (var cluster in Enumerable.Range(0, items.Count).GroupBy(Find).Select(g => g.Select(i => items[i]).ToList()))
            {
                if (cluster.Count < 2) continue;
                var anchor = Norm(cluster[0].Author) is { } au && cluster.All(w => Norm(w.Author) == au) ? "a:" + au : "f:" + (cluster[0].Folder ?? "").ToLowerInvariant();
                var id = "s" + Hash(anchor + "|" + bucket.Key);
                series.Add(Build(id, marks[cluster[0].Id].BaseTitle, cluster, marks, ov, manual: false));
                used.UnionWith(cluster.Select(w => w.Id));
            }
        }
        var singles = works.Where(w => !used.Contains(w.Id)).ToList();
        return (series, singles);
    }

    private static SeriesGroup Build(string id, string title, List<ShelfWork> list, Dictionary<string, VolumeMark> marks, Dictionary<string, SeriesOverride> ov, bool manual)
    {
        var vols = list.Select(w =>
        {
            var m = marks[w.Id];
            var n = ov.TryGetValue(w.Id, out var o) && o.Volume is double v ? v : m.Number;
            var label = ov.TryGetValue(w.Id, out var o2) && o2.Volume is double v2 && m.Number != v2 ? v2.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "巻" : m.Label ?? m.BaseTitle;
            return (Work: w, Number: n, Label: label);
        })
        // 並べ方：巻の番号の順。番号のない巻は最後に名前の順。同じ番号は先に棚に入ったほうを正にする
        .OrderBy(x => x.Number is null ? 1 : 0).ThenBy(x => x.Number ?? 0).ThenBy(x => x.Work.AddedAt).ThenBy(x => x.Work.Title, StringComparer.Ordinal)
        .ToList();
        var seen = new HashSet<double>();
        var volumes = vols.Select(x => new SeriesVolume(x.Work, x.Number, x.Label, x.Number is double n && !seen.Add(n))).ToList();
        var authors = list.Select(w => w.Author).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct().ToList();
        return new SeriesGroup(id, title, authors.Count == 1 ? authors[0] : authors.FirstOrDefault(), volumes, manual);
    }
}
