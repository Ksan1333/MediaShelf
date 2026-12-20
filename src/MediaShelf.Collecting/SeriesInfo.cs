using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>調べて見つけた題名と作者。Source は調べた先（画面に出す）。</summary>
public sealed record SeriesCandidate(string Title, IReadOnlyList<string> Authors, string Source);

public enum SeriesInfoState
{
    /// <summary>見つからなかった（30 日たったら調べ直す）。</summary>
    NotFound,

    /// <summary>候補はあるが、自動では入れない（選んでもらう）。</summary>
    Undecided,

    /// <summary>題名か読みが完全に同じものが見つかった（自動で入れる）。</summary>
    Sure,

    /// <summary>持ち主が候補から選んだ。</summary>
    Chosen,

    /// <summary>持ち主が、元の名前のままにすると決めた。</summary>
    Declined,
}

/// <summary>シリーズの題名と作者。Key は持っている作品の名前から作った鍵、Name は調べた名前。</summary>
public sealed record SeriesInfo(string Key, string Name, DateTimeOffset CheckedAt, SeriesInfoState State, string? Title, IReadOnlyList<string> Authors, IReadOnlyList<SeriesCandidate> Candidates)
{
    /// <summary>作品に入れてよいか。</summary>
    [JsonIgnore]
    public bool IsUsed => State is SeriesInfoState.Sure or SeriesInfoState.Chosen && Title is not null;
}

/// <summary>
/// 漫画のシリーズの題名と作者を、Wikipedia と国立国会図書館サーチの答えから決める（docs/spec/authors-collect.md）。
/// 自動で入れるのは、題名か読みが完全に同じものだけ。一部だけが同じもの（外伝・短い名前）は、別の作品に当たるので候補にする。
/// </summary>
public static partial class SeriesLookup
{
    public const string JapaneseWikipedia = "https://ja.wikipedia.org/w/api.php";

    /// <summary>これより短い名前は、完全に同じでも自動では入れない。</summary>
    private const int ShortestSure = 4;

    /// <summary>候補に出す、似ている度合いの下限。</summary>
    private const double LeastSimilar = 0.6;

    // ---------- 比べる ----------

    /// <summary>読みを比べる形。助詞の「は・へ・を」は、書いたとおり（ハ）と読んだとおり（ワ）の両方があるので、そろえてから比べる。</summary>
    public static string FoldSpoken(string reading)
    {
        var sb = new StringBuilder(reading.Length);
        foreach (var raw in reading.Nfkc())
        {
            var c = raw is >= 'ぁ' and <= 'ゖ' ? (char)(raw + 0x60) : raw;
            sb.Append(c switch { 'ハ' => 'ワ', 'ヘ' => 'エ', 'ヲ' => 'オ', _ => c });
        }
        return NewReleases.FoldReading(sb.ToString());
    }

    /// <summary>ローマ字の名前を、Wikipedia の本文を探すひらがなにする（助詞は書くときの字）。読めなければ null。</summary>
    public static string? SpokenQuery(string name)
    {
        if (NewReleases.ToKatakana(name) is not { } kana)
            return null;
        var words = kana.Split(' ').Select(w => w switch { "ワ" => "ハ", "エ" => "ヘ", "オ" => "ヲ", _ => w });
        return string.Concat(string.Concat(words).Select(c => c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : c));
    }

    /// <summary>似ている度合い（0〜1。編集距離）。</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0)
            return 0;
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var corner = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, corner + (a[i - 1] == b[j - 1] ? 0 : 1));
                corner = above;
            }
        }
        return 1 - (double)row[^1] / Math.Max(a.Length, b.Length);
    }

    /// <summary>ローマ字を比べる形。長音の書き方（ū・uu・ou など）と、空白・記号の違いをなくす。</summary>
    private static string FoldRomaji(string text)
    {
        var plain = string.Concat(text.Nfd().Where(c => char.IsAsciiLetterOrDigit(c)).Select(char.ToLowerInvariant));
        return DoubledVowel().Replace(plain.Replace("ou", "o"), "$1");
    }

    /// <summary>似ている度合い。片方がもう片方で始まるとき（アンソロジー・外伝など、後ろに言葉が足された名前）は、長さが違っても候補に入れる。</summary>
    private static double Near(string a, string b)
    {
        var (shorter, longer) = a.Length <= b.Length ? (a, b) : (b, a);
        return Math.Max(Similarity(a, b), shorter.Length >= 6 && longer.StartsWith(shorter, StringComparison.Ordinal) ? 0.7 : 0);
    }

    // ---------- Wikipedia ----------

    /// <summary>日本語版で言葉を探し、記事の本文も返してもらう URL。</summary>
    public static Uri JapaneseSearchUrl(string words) =>
        new($"{JapaneseWikipedia}?action=query&format=json&formatversion=2&maxlag=5&generator=search&gsrlimit=4&prop=revisions&rvprop=content&rvslots=main&gsrsearch={Uri.EscapeDataString(words)}");

    /// <summary>日本語版の記事 1 つの、はじめの節を返してもらう URL。</summary>
    public static Uri JapaneseArticleUrl(string title) =>
        new($"{JapaneseWikipedia}?action=query&format=json&formatversion=2&maxlag=5&redirects=1&prop=revisions&rvprop=content&rvslots=main&rvsection=0&titles={Uri.EscapeDataString(title)}");

    /// <summary>英語版で「名前 manga」を探し、書き出しと日本語版へのリンクを返してもらう URL。</summary>
    public static Uri EnglishSearchUrl(string name) =>
        new($"{NewReleases.WikipediaApi}?action=query&format=json&formatversion=2&maxlag=5&generator=search&gsrlimit=4&prop=langlinks%7Cextracts&lllang=ja&lllimit=20&exintro=1&explaintext=1&exlimit=4&gsrsearch={Uri.EscapeDataString(name + " manga")}");

    /// <summary>日本語版の漫画の記事。Readings は、書き出しの題名のすぐ後ろの読み。</summary>
    public sealed record Article(string Title, IReadOnlyList<string> Readings, IReadOnlyList<string> Authors);

    /// <summary>英語版の記事。Romaji は、書き出しのはじめの「Hepburn: …」。</summary>
    public sealed record EnglishArticle(string Title, string? Romaji, string JapaneseTitle);

    private static IEnumerable<JsonElement> Pages(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("query", out var query) && query.TryGetProperty("pages", out var pages) && pages.ValueKind == JsonValueKind.Array
            ? pages.EnumerateArray().OrderBy(p => p.TryGetProperty("index", out var i) ? i.GetInt32() : int.MaxValue) : [];

    /// <summary>漫画の情報欄のある記事だけを、探した順に返す。JSON でなければ null（混んでいるときの答えなど。覚えずに、あとで調べ直す）。</summary>
    public static IReadOnlyList<Article>? ParseArticles(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out _))
                return null;
            var list = new List<Article>();
            foreach (var page in Pages(doc))
            {
                if (!page.TryGetProperty("revisions", out var revisions) || revisions.GetArrayLength() == 0
                    || revisions[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString() is not { } text || page.GetProperty("title").GetString() is not { } title)
                    continue;
                if (AuthorsOf(text) is { Count: > 0 } authors)
                    list.Add(new(Suffix().Replace(title, "").Trim(), ReadingsOf(text), authors));
            }
            return list;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>日本語版のある記事だけを、探した順に返す。JSON でなければ null。</summary>
    public static IReadOnlyList<EnglishArticle>? ParseEnglish(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out _))
                return null;
            var list = new List<EnglishArticle>();
            foreach (var page in Pages(doc))
            {
                if (!page.TryGetProperty("langlinks", out var links) || links.GetArrayLength() == 0 || links[0].GetProperty("title").GetString() is not { } japanese || page.GetProperty("title").GetString() is not { } title)
                    continue;
                var intro = page.TryGetProperty("extract", out var extract) ? extract.GetString() ?? "" : "";
                var romaji = Hepburn().Match(intro.Length > 700 ? intro[..700] : intro);
                list.Add(new(Suffix().Replace(title, "").Trim(), romaji.Success ? romaji.Groups[1].Value.Trim() : null, japanese));
            }
            return list;
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>漫画の情報欄（1 つ目）の作者・原作・作画。</summary>
    internal static IReadOnlyList<string> AuthorsOf(string wikitext)
    {
        var text = Notes().Replace(wikitext, "");
        var start = MangaBox().Match(text);
        if (!start.Success)
            return [];
        var box = text[(start.Index + start.Length)..];
        if (AnyBox().Match(box) is { Success: true } next)
            box = box[..next.Index];
        var names = new List<string>();
        foreach (Match field in AuthorField().Matches(box))
            foreach (var part in LineBreak().Split(Links().Replace(field.Groups[1].Value, "$1")).SelectMany(p => p.Split('、', '，')))
            {
                var name = Parentheses().Replace(Markup().Replace(part, ""), "").Trim(' ', '　', '*', ':', '：');
                if (IsName(name) && !names.Contains(name))
                    names.Add(name);
            }
        return [.. names.Take(3)];
    }

    private static bool IsName(string name) => name.Length is > 0 and <= 40 && name.IndexOfAny(['{', '}', '|', '=', '[', ']', '<', '>']) < 0 && name.Any(char.IsLetter);

    /// <summary>書き出しの「'''題名'''（よみ、…）」の読み。記事の題名のもの（はじめの 1 つ）だけを見る（後ろには外伝などの読みが並ぶ）。</summary>
    internal static IReadOnlyList<string> ReadingsOf(string wikitext) =>
        LeadReading().Match(Links().Replace(Notes().Replace(wikitext, ""), "$1")) is { Success: true } m
            ? [.. m.Groups[1].Value.Split('、', ',', '，', '/').Select(r => r.Trim()).Where(r => r.Length > 0)] : [];

    /// <summary>日本語版を読み・題名で探した答えから、完全に同じものを選ぶ。なければ null。</summary>
    public static SeriesCandidate? Exact(string name, IReadOnlyList<Article> articles)
    {
        Func<Article, bool> same;
        if (name.All(char.IsAscii))
        {
            if (NewReleases.ToKatakana(name) is not { } kana || FoldSpoken(kana) is not { Length: >= 3 } want || NewReleases.FoldTitle(name).Length < ShortestSure)
                return null;
            same = a => a.Readings.Append(a.Title).Any(r => FoldSpoken(r) == want);
        }
        else
        {
            var want = NewReleases.FoldTitle(name);
            same = a => NewReleases.FoldTitle(a.Title) == want;
        }
        var hits = articles.Where(same).DistinctBy(a => a.Title).ToList();
        return hits is [var only] ? Of(only) : null; // 同じ読みの別の作品があれば、自動では決めない
    }

    public static SeriesCandidate Of(Article article) => new(article.Title, article.Authors, "Wikipedia");

    /// <summary>英語版の記事の名前と、どのくらい同じか（1 は完全に同じ）。</summary>
    public static double Match(string name, EnglishArticle article)
    {
        var (want, title) = (NewReleases.FoldTitle(name), NewReleases.FoldTitle(article.Title));
        if (want.Length >= ShortestSure && want == title)
            return 1;
        var best = Similarity(want, title);
        if (article.Romaji is { } romaji)
        {
            if (NewReleases.ToKatakana(name) is { } a && NewReleases.ToKatakana(romaji) is { } b)
            {
                var (x, y) = (FoldSpoken(a), FoldSpoken(b));
                if (want.Length >= ShortestSure && x == y)
                    return 1;
                best = Math.Max(best, Similarity(x, y));
            }
            best = Math.Max(best, Near(FoldRomaji(name), FoldRomaji(romaji)));
        }
        best = Math.Max(best, Near(FoldRomaji(name), FoldRomaji(article.Title)));
        return Math.Min(best, 0.99); // 短い名前は、同じでも自動では決めない
    }

    public static bool IsSimilar(double match) => match >= LeastSimilar;

    // ---------- 国立国会図書館サーチ ----------

    /// <summary>題名（読みでも当たる）で、いつの本でも引く URL。</summary>
    public static Uri NdlUrl(string title) => new($"{NewReleases.NdlSearch}?title={Uri.EscapeDataString(title)}&cnt=100");

    /// <summary>
    /// 引いた本から、題名（読み）が同じ漫画を選ぶ。題名が 1 つに決まり、持っている巻まで出ていれば Sure。
    /// 同じ読みの題名がいくつもある・巻が足りないときは、どれも候補にする。
    /// </summary>
    public static (SeriesCandidate? Sure, IReadOnlyList<SeriesCandidate> Others) FromBooks(string query, bool isReading, IReadOnlyList<BookRecord> records, double last)
    {
        var want = isReading ? NewReleases.FoldReading(query) : NewReleases.FoldTitle(query);
        if (want.Length < (isReading ? 3 : 1))
            return (null, []);
        var groups = records.Where(r => r.IsBook && r.Domestic)
            .Select(r => (Book: r, Title: Plain(r.Title)))
            .Where(r => (isReading ? r.Book.Reading is { } reading ? NewReleases.FoldReading(Plain(reading)) : "" : NewReleases.FoldTitle(r.Title)) == want)
            .GroupBy(r => NewReleases.FoldTitle(r.Title))
            .Select(g => (Candidate: new SeriesCandidate(g.GroupBy(r => r.Title).MaxBy(t => t.Count())!.Key, Common([.. g.Select(r => r.Book)]), "国立国会図書館"),
                Last: g.Max(r => r.Book.Volume) ?? 0, Count: g.Count()))
            .OrderByDescending(g => g.Count)
            .ToList();
        return groups is [var only] && only.Candidate.Authors.Count > 0 && only.Last >= last ? (only.Candidate, []) : (null, [.. groups.Take(5).Select(g => g.Candidate)]);
    }

    /// <summary>「本題 : 副題」の本題から、後ろの巻の番号を外したもの。</summary>
    private static string Plain(string s) => TrailingVolume().Replace(s.Split(" : ", 2)[0].Trim(), "").Trim();

    /// <summary>半分以上の巻に名前のある作者（1 巻だけの解説・ゲストを入れない）。</summary>
    private static IReadOnlyList<string> Common(IReadOnlyList<BookRecord> books)
    {
        var named = books.Where(b => b.Creators.Count > 0).ToList();
        return [.. named.SelectMany(b => b.Creators.Select(CreatorName).OfType<string>().Distinct()).GroupBy(n => n)
            .Where(g => g.Count() * 2 >= named.Count).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(3)];
    }

    /// <summary>「姓, 名, 1980-」を「姓名」にする。日本語でない名前・編集部は使わない。</summary>
    internal static string? CreatorName(string creator)
    {
        var parts = Role().Replace(creator.Nfkc().Trim(), "").Split(',').Select(p => p.Trim()).Where(p => p.Length > 0 && !char.IsAsciiDigit(p[0])).ToList();
        if (parts.Count is 0 or > 2 || parts.Any(p => p.All(char.IsAscii)))
            return parts is [var one] && one.All(char.IsAscii) && IsName(one) ? one : null;
        var name = string.Concat(parts);
        return IsName(name) && !name.Contains("編集部") ? name : null;
    }

    // ---------- 作品の名前 ----------

    /// <summary>作品の題名から、シリーズの鍵と調べる名前を作る。baseTitle は巻の印を外した題名。</summary>
    public static (string Key, string Name)? KeyOf(string baseTitle) =>
        NewReleases.SearchName(baseTitle) is { } name && NewReleases.FoldTitle(name) is { Length: > 0 } key ? (key, name) : null;

    /// <summary>もう一度調べるころか。決まったもの・候補を選んでもらうのを待つものは調べ直さない。</summary>
    public static bool IsDue(SeriesInfo? info, DateTimeOffset now) =>
        info is null || info.State == SeriesInfoState.NotFound && now - info.CheckedAt >= TimeSpan.FromDays(30);

    [GeneratedRegex(@"\s*\([^)]*\)$")]
    private static partial Regex Suffix();

    [GeneratedRegex(@"<ref[^>]*/>|<ref.*?</ref>|<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex Notes();

    [GeneratedRegex(@"\[\[(?:[^|\]]*\|)?([^\]]*)\]\]")]
    private static partial Regex Links();

    [GeneratedRegex(@"\{\{[^{}]*\}\}|<[^>]*>|'{2,}")]
    private static partial Regex Markup();

    [GeneratedRegex(@"[（(][^）)]*[）)]")]
    private static partial Regex Parentheses();

    [GeneratedRegex(@"<br\s*/?>|\n", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"\{\{\s*Infobox animanga/Manga", RegexOptions.IgnoreCase)]
    private static partial Regex MangaBox();

    [GeneratedRegex(@"\{\{\s*Infobox animanga/", RegexOptions.IgnoreCase)]
    private static partial Regex AnyBox();

    [GeneratedRegex(@"\|[ 　]*(?:作者|原作|作画|漫画)[ 　]*=([^\n]*)")]
    private static partial Regex AuthorField();

    [GeneratedRegex(@"'''[』」]?\s*[（(]([^）)]{2,80})")]
    private static partial Regex LeadReading();

    [GeneratedRegex(@"(?:Hepburn:|romanized:)\s*([^,;)\n]+)")]
    private static partial Regex Hepburn();

    [GeneratedRegex(@"([aiueo])\1+")]
    private static partial Regex DoubledVowel();

    [GeneratedRegex(@"[\s\d]+$")]
    private static partial Regex TrailingVolume();

    [GeneratedRegex(@"\s*(?:\[?(?:著|作|原作|作画|漫画|画|編|訳|監修)\]?)$")]
    private static partial Regex Role();
}

/// <summary>調べた題名と作者を覚えておくファイル（データのフォルダーの series-info.json）。</summary>
public sealed class SeriesInfoStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SeriesInfo> _all = [];
    private bool _loaded;

    public SeriesInfoStore(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>ファイルから読む。ほかのプログラムがつかんでいて読めなければ、次に覚えるときにもう一度読む（読めないまま書くと、前の記録が消える）。</summary>
    private void Load()
    {
        if (_loaded || Read(_path) is not { } read)
            return;
        _loaded = true;
        foreach (var (key, info) in read)
            _all.TryAdd(key, info);
    }

    private sealed record FileShape(List<SeriesInfo> Series);

    private static Dictionary<string, SeriesInfo>? Read(string path)
    {
        if (!KeptText.TryRead(path, out var text))
            return null;
        try
        {
            if (text is not null && JsonSerializer.Deserialize<FileShape>(text, Json) is { Series: { } list })
                return list.Where(i => i.Key is not null).GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.Last() with { Authors = g.Last().Authors ?? [], Candidates = g.Last().Candidates ?? [] });
        }
        catch (JsonException)
        {
            KeptText.KeepBroken(path); // 壊れている。控えを残して、はじめから調べ直す
        }
        return [];
    }

    public SeriesInfo? Get(string key)
    {
        lock (_gate) return _all.GetValueOrDefault(key);
    }

    public IReadOnlyList<SeriesInfo> All()
    {
        lock (_gate) return [.. _all.Values];
    }

    /// <summary>覚えて、ファイルに書く（書きかけで止まっても壊れないよう、別の名前に書いてから置き換える）。</summary>
    public void Put(SeriesInfo info)
    {
        lock (_gate)
        {
            Load();
            _all[info.Key] = info;
            if (!_loaded)
                return; // まだ読めない。手元にだけ覚えておき、読めたときに合わせて書く
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new FileShape([.. _all.Values.OrderBy(i => i.Key, StringComparer.Ordinal)]), Json));
            File.Move(temp, _path, overwrite: true);
        }
    }
}
