using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>選べるジャンル 1 つ。</summary>
/// <param name="Id">検索の URL に入れるもの（DLsite は番号、ほかは名前と同じ）。</param>
/// <param name="Group">サイトの分け方（「シチュエーション/系統」など。なければ空）。</param>
public sealed record SiteGenre(string Id, string Name, string Group = "");

/// <summary>「最近選んだもの」の 1 つ（10 個まで、新しい順に設定へ覚える）。</summary>
/// <param name="IsAdult">R-18 の売り場で選んだ（「R-18 の店・品も見る」がオフの間は出さない）。</param>
public sealed record RecentGenre(string Id, string Name, bool IsAdult = false)
{
    const int Most = 10;

    public static IReadOnlyList<RecentGenre> Read(string? json)
    {
        try { return json is { Length: > 0 } && JsonSerializer.Deserialize<List<RecentGenre>>(json) is { } all ? [.. all.Where(g => g is { Id.Length: > 0, Name.Length: > 0 })] : []; }
        catch (JsonException) { return []; }
    }

    /// <summary>覚える形（1 つもなければ null）。</summary>
    public static string? Write(IReadOnlyList<RecentGenre> genres) => genres.Count == 0 ? null : JsonSerializer.Serialize(genres, SiteGenres.Json);

    /// <summary>今選んだものを先頭に足す。</summary>
    public static IReadOnlyList<RecentGenre> Add(IReadOnlyList<RecentGenre> before, IEnumerable<RecentGenre> chosen) => [.. chosen.Concat(before).DistinctBy(g => g.Id).Take(Most)];
}

/// <summary>
/// サイトのジャンルの一覧（docs/design/features/site-search.md）。DLsite の「ジャンルで探す」と、BOOTH の「カテゴリごとの検索結果」のページから読み、30 日覚える。
/// Civitai はサイトの種類の札。pixiv と Hugging Face は、名前を自分で入れるので一覧を持たない。
/// </summary>
/// <param name="folder">覚えておくフォルダー（collect\cache）。</param>
public sealed partial class SiteGenres(string folder, Func<DateTimeOffset>? now = null)
{
    /// <summary>読んだ一覧を、読み直さずに使う長さ。</summary>
    static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    /// <summary>これより少なければ、ページの形が変わったとみなして覚えない。</summary>
    const int Fewest = 20;

    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);

    /// <summary>サイトの種類の札（実在の人の札は出さない）。</summary>
    static readonly (string Id, string Name)[] CivitaiKinds =
    [
        ("character", "キャラクター"), ("style", "画風"), ("concept", "概念"), ("clothing", "服"), ("poses", "ポーズ"), ("background", "背景"), ("buildings", "建物"), ("objects", "物"),
        ("animal", "動物"), ("vehicle", "乗り物"), ("action", "動作"), ("assets", "素材"), ("tool", "道具"), ("base model", "ベースモデル"),
    ];

    /// <summary>用途（Hugging Face の pipeline_tag のうち、絵と動画のもの）。</summary>
    static readonly (string Id, string Name)[] HuggingFaceKinds =
        [("text-to-image", "文から画像"), ("image-to-image", "画像から画像"), ("text-to-video", "文から動画"), ("image-to-video", "画像から動画"), ("text-generation", "文章")];

    /// <summary>読まなくても決まっている一覧（なければ空）。</summary>
    public static IReadOnlyList<SiteGenre> Fixed(string source) => source == SiteQueries.Civitai ? [.. CivitaiKinds.Select(k => new SiteGenre(k.Id, k.Name))] : [];

    /// <summary>1 つだけ選ぶ分け方のうち、読まなくても決まっているもの（なければ空）。</summary>
    public static IReadOnlyList<SiteGenre> FixedKinds(string source) => source == SiteQueries.HuggingFace ? [.. HuggingFaceKinds.Select(k => new SiteGenre(k.Id, k.Name))] : [];

    /// <summary>一覧を読むページ（一覧を読まないサイトは null）。DLsite は売り場ごとに違う。</summary>
    /// <param name="floor">DLsite の売り場（home・maniax など）。</param>
    public static ShopPage? PageOf(string source, string floor) => source switch
    {
        Sources.Dlsite => new(Shops.Dlsite, $"{Dlsite.Origin}/{floor}/genre/list"),
        Sources.Booth => new(Shops.Booth, "https://booth.pm/ja/items"),
        _ => null,
    };

    /// <summary>一覧のページを読む（形が違えば空）。</summary>
    public static IReadOnlyList<SiteGenre> Read(string source, string html) => source switch
    {
        Sources.Dlsite => ReadDlsite(html),
        Sources.Booth => ReadBooth(html),
        _ => [],
    };

    /// <summary>「見出し（h2.versatility_linklist_title）→ その分け方のジャンル（ul.versatility_linklist）」の並び。番号は「/genre/056」、数は「(1,498)」。</summary>
    static List<SiteGenre> ReadDlsite(string html)
    {
        var (list, group) = (new List<SiteGenre>(), "");
        foreach (var node in MiniHtml.Parse(html).Below())
        {
            if (node.Tag == "h2" && node["class"].Contains("versatility_linklist_title", StringComparison.Ordinal))
                group = Clean(node.AllText());
            else if (node.Tag == "a" && group.Length > 0 && Under(node, "versatility_linklist") && DlsiteGenre().Match(node["href"]) is { Success: true } m && Clean(node.AllText()) is { Length: > 0 } name)
                list.Add(new(m.Groups[1].Value, name, group));
        }
        return [.. list.DistinctBy(g => g.Id)];
    }

    /// <summary>「div.categories」の中の、種類ごとのリンク（多い順）。</summary>
    static List<SiteGenre> ReadBooth(string html) =>
        [.. MiniHtml.Parse(html).Below().Where(n => n.Tag == "a" && Under(n, "categories")).Select(n => BoothKind().Match(n["href"])).Where(m => m.Success)
            .Select(m => Uri.UnescapeDataString(m.Groups[1].Value)).Distinct().Select(name => new SiteGenre(name, name))];

    static bool Under(HtmlNode node, string name)
    {
        for (var at = node.Parent; at is not null; at = at.Parent)
            if (at["class"].Split(' ').Contains(name))
                return true;
        return false;
    }

    /// <summary>前後の空白と、終わりの数「(1,498)」を外す。</summary>
    static string Clean(string text) => Number().Replace(text, "").Trim();

    // ───────────── 覚えておくファイル ─────────────

    string PathOf(string source, string floor) => Path.Combine(folder, source == Sources.Dlsite ? $"genres-{source}-{floor}.json" : $"genres-{source}.json");

    /// <summary>覚えてある一覧（なければ空）。</summary>
    public IReadOnlyList<SiteGenre> Load(string source, string floor)
    {
        try { return File.Exists(PathOf(source, floor)) ? JsonSerializer.Deserialize<List<SiteGenre>>(File.ReadAllText(PathOf(source, floor))) ?? [] : []; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>読み直すころか（まだないか、30 日たった）。</summary>
    public bool IsOld(string source, string floor)
    {
        try { return !File.Exists(PathOf(source, floor)) || _now() - File.GetLastWriteTime(PathOf(source, floor)) is var age && (age >= Keep || age < TimeSpan.Zero); }
        catch (IOException) { return false; }
    }

    /// <summary>読んだ一覧を覚える。形が変わって読めなかったときは、前のものを残して false。</summary>
    public bool Save(string source, string floor, IReadOnlyList<SiteGenre> genres)
    {
        if (genres.Count < Fewest)
            return false;
        Directory.CreateDirectory(folder);
        var path = PathOf(source, floor);
        File.WriteAllText(path + ".new", JsonSerializer.Serialize(genres, Json));
        File.Move(path + ".new", path, overwrite: true);
        File.SetLastWriteTime(path, _now().LocalDateTime);
        return true;
    }

    [GeneratedRegex(@"/works/genre/=/genre/(\d+)")]
    private static partial Regex DlsiteGenre();
    [GeneratedRegex(@"/browse/([^/?#]+)")]
    private static partial Regex BoothKind();
    [GeneratedRegex(@"\s*\([\d,]+\)\s*$")]
    private static partial Regex Number();
}
