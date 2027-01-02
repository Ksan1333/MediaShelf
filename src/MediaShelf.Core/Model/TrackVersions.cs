using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;

namespace MediaShelf.Core.Model;

/// <summary>曲の並びの 1 区切り（「本編」「おまけ」など。1 つしかなければ名前は空）。Tracks は、渡したパスの番号。</summary>
public sealed record TrackChapter(string Name, IReadOnlyList<int> Tracks);

/// <summary>同じ曲の 1 つの版（「mp3」「SEなし / wav」など。版が 1 つしかなければ名前は空）。</summary>
public sealed record TrackVersion(string Name, IReadOnlyList<TrackChapter> Chapters)
{
    public IEnumerable<int> Tracks => Chapters.SelectMany(c => c.Tracks);
}

/// <summary>
/// 音声の作品の曲を、版（mp3 と wav、SEあり と SEなし など。中身は同じ曲）と区切り（本編・おまけ など。中身は別の曲）に分ける
/// （2026-12-23 ユーザー決定「版を選んで、曲だけを並べる」）。フォルダーの名前ではなく、中の曲の名前が重なるかで見分ける。
/// </summary>
public static partial class TrackVersions
{
    private sealed record Folder(IReadOnlyList<string> Parts, string Extension, IReadOnlyList<int> Tracks, HashSet<string> Names);

    /// <param name="paths">作品の中での曲のパス（並べ終えたもの）。</param>
    public static IReadOnlyList<TrackVersion> Of(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return [];
        var folders = Folders(paths);
        var sets = Same(folders);
        var everywhere = sets.Count > 1 ? Common([.. folders.Select(f => f.Parts)]) : [];
        // 形式が混ざる作品では、版の名前に形式も出す。消した wav の代わりに同じ名前の mp3 が並んでも、別のものと分かるように（2027-01-02）
        var isMixed = folders.Select(f => f.Extension).Distinct().Skip(1).Any();
        var chapters = sets.ConvertAll(set =>
        {
            var common = Common([.. set.Select(f => f.Parts)]);
            var labels = set.ConvertAll(f => set.Count == 1 ? "" : string.Join(" / ", Without(f.Parts, common)) is not { Length: > 0 } rest ? f.Extension
                : isMixed && !rest.Contains(f.Extension, StringComparison.OrdinalIgnoreCase) ? $"{rest} / {f.Extension}" : rest);
            return (Name: sets.Count > 1 ? string.Join(" / ", Without(common, everywhere)) : "", Folders: set, Labels: labels);
        }).OrderBy(c => Bonus().IsMatch(c.Name)).ToList(); // 名前の順だと「おまけ」が「本編」より先に来るので、うしろへ
        var names = chapters.SelectMany(c => c.Labels).Where(l => l.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (names.Count == 0)
            names.Add("");
        return [.. names.Select(name => new TrackVersion(name, [.. chapters.Select(c => new TrackChapter(c.Name, Pick(c.Folders, c.Labels, name)))]))];
    }

    [GeneratedRegex("おまけ|オマケ|特典|ボーナス|bonus|omake|体験版|サンプル|予告|trial|sample", RegexOptions.IgnoreCase)]
    private static partial Regex Bonus();

    /// <summary>この版の曲。区切りにその版がなければ、いちばん近い版（「SEなし / mp3」がなければ「mp3」など）の曲。</summary>
    private static IReadOnlyList<int> Pick(List<Folder> folders, List<string> labels, string name)
    {
        var same = Enumerable.Range(0, folders.Count).Where(i => labels[i].Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (same.Count > 0)
            return [.. same.SelectMany(i => folders[i].Tracks)];
        var words = name.Split(" / ");
        return folders[Enumerable.Range(0, folders.Count).MaxBy(i => labels[i].Split(" / ").Count(l => words.Contains(l, StringComparer.OrdinalIgnoreCase)))].Tracks;
    }

    private static List<Folder> Folders(IReadOnlyList<string> paths)
    {
        var made = new List<Folder>();
        foreach (var group in Enumerable.Range(0, paths.Count).GroupBy(i => Path.GetDirectoryName(paths[i]) ?? "", StringComparer.OrdinalIgnoreCase))
        {
            string[] parts = group.Key.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            Folder Make(IEnumerable<int> tracks, string[] at, string extension) => new(at, extension, [.. tracks], [.. tracks.Select(i => NameOf(paths[i]))]);
            var kinds = group.GroupBy(i => Path.GetExtension(paths[i]).TrimStart('.').ToLowerInvariant()).Select(g => Make(g, parts, g.Key)).ToList();
            // 1 つのフォルダーに同じ曲の mp3 と wav があれば、分ける
            if (kinds.Count > 1 && kinds.Skip(1).All(k => IsSame(kinds[0], k)))
                made.AddRange(kinds.Select(k => k with { Parts = [.. parts, k.Extension] }));
            else
                made.Add(Make(group, parts, kinds[0].Extension));
        }
        return made;
    }

    /// <summary>同じ曲の入ったフォルダーを、1 組にまとめる。</summary>
    private static List<List<Folder>> Same(List<Folder> folders)
    {
        var sets = new List<List<Folder>>();
        foreach (var folder in folders)
        {
            var near = sets.Where(s => s.Exists(f => IsSame(f, folder))).ToList();
            if (near.Count == 0)
            {
                sets.Add([folder]);
                continue;
            }
            near[0].Add(folder);
            foreach (var other in near.Skip(1))
            {
                near[0].AddRange(other);
                sets.Remove(other);
            }
        }
        return sets;
    }

    private static bool IsSame(Folder a, Folder b)
    {
        var shared = a.Names.Count(b.Names.Contains);
        return shared > 0 && 2 * shared >= Math.Min(a.Names.Count, b.Names.Count);
    }

    private static List<string> Common(List<IReadOnlyList<string>> all) =>
        [.. all[0].Where(part => all.TrueForAll(parts => parts.Contains(part, StringComparer.OrdinalIgnoreCase)))];

    private static IEnumerable<string> Without(IReadOnlyList<string> parts, List<string> taken) => parts.Where(p => !taken.Contains(p, StringComparer.OrdinalIgnoreCase));

    /// <summary>比べるための曲の名前: 拡張子と、版を表す言葉（SEなし・左右逆・wav など）と、記号を除く。</summary>
    public static string NameOf(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).Nfkc().ToLowerInvariant();
        var bare = Marks().Replace(Words().Replace(name, ""), "");
        return bare.Length > 0 ? bare : name;
    }

    [GeneratedRegex(@"(?:se|効果音|bgm|環境音|ノイズ|音楽)\s*(?:あり|有り|有|なし|無し|無|on|off)|(?:左右|lr)\s*(?:逆|反転|入れ?替え?)(?:版|ver\.?)?|(?<![a-z])(?:mp3|wav|flac|m4a|ogg)(?![a-z])")]
    private static partial Regex Words();

    [GeneratedRegex(@"[\s\p{P}\p{S}]+")]
    private static partial Regex Marks();

    /// <summary>曲の番号と、番号を除いた名前（「01_はじめに.mp3」→ 1 と「はじめに」）。番号がなければ null。</summary>
    public static (int? Number, string Name) Title(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file).Trim();
        var found = Leading().Match(name);
        return found.Success && int.TryParse(found.Groups[1].Value.Nfkc(), out var number) && name[found.Length..].Trim() is { Length: > 0 } rest
            ? (number, rest) : (null, name);
    }

    // 「01_」「#1.」「トラック1：」「Track01 」「第1話」は残す（話は題名の一部）
    [GeneratedRegex(@"^(?:#|＃|no\.?|tr(?:ack)?\.?|トラック)?\s*([0-9０-９]{1,3})(?![0-9０-９])\s*(?:[_\-.．、：:）)\]】　 ]+|(?=[^\x00-\x7F年月日時分秒話回人個本枚曲章夜円歳%％]))", RegexOptions.IgnoreCase)]
    private static partial Regex Leading();
}
