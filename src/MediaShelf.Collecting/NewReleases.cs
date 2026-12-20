using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MediaShelf.Collecting;

/// <summary>国立国会図書館サーチの本 1 冊（OpenSearch の item）。Issued は「2026」「2026-07」「2026-12-11」の形（分からなければ null）。</summary>
public sealed record BookRecord(string Title, string? Reading, double? Volume, string? Issued, string? Publisher, bool IsBook, bool Domestic, string Link, string? Isbn)
{
    /// <summary>作者（「姓, 名」の形）。</summary>
    public IReadOnlyList<string> Creators { get; init; } = [];
}

/// <summary>シリーズの 1 巻（見つけた巻）。</summary>
public sealed record ReleaseVolume(double Volume, string Title, string? Issued, string Link, string? Isbn);

/// <summary>
/// シリーズを調べた結果。Key は持っている作品から作った名前の鍵、Query は調べた言葉（読みか日本語の題名）、
/// Title は見つけた日本語の題名（見つからなければ null）、Volumes は番号のある巻（古い順）。
/// </summary>
public sealed record SeriesCheck(string Key, string? Query, DateTimeOffset CheckedAt, string? Title, IReadOnlyList<ReleaseVolume> Volumes);

/// <summary>
/// 新刊の検知（2026-12-18 ユーザー「新刊はそちらで」：国立国会図書館サーチで調べる）。
/// 持っている漫画の名前はローマ字（「Kimetsu_no_Yaiba_v01」の形）が多いので、まずカタカナの読みに直して、国立国会図書館サーチの
/// 読みで引く。当たらなければ（英語の混じった題名など）、英語版 Wikipedia で日本語の題名を探して引き直す。
/// 国立国会図書館サーチには、出版情報登録センター（JPRO）の発売前の本も入っている。キーは要らないが、続けて問い合わせると 429 を返す。
/// </summary>
public static partial class NewReleases
{
    public const string NdlSearch = "https://ndlsearch.ndl.go.jp/api/opensearch";
    public const string WikipediaApi = "https://en.wikipedia.org/w/api.php";

    /// <summary>何年前に出た本から見るか（持っている最後の巻がそれより古ければ、その間の巻は「新刊」には出さない）。</summary>
    public const int YearsBack = 3;

    // ---------- ローマ字 → カタカナ ----------

    private static readonly Dictionary<string, string> Syllables = BuildSyllables();

    private static Dictionary<string, string> BuildSyllables()
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["a"] = "ア", ["i"] = "イ", ["u"] = "ウ", ["e"] = "エ", ["o"] = "オ",
            ["shi"] = "シ", ["chi"] = "チ", ["tsu"] = "ツ", ["fu"] = "フ", ["ji"] = "ジ", ["wo"] = "オ", ["wa"] = "ワ", ["ya"] = "ヤ", ["yu"] = "ユ", ["yo"] = "ヨ",
            ["sha"] = "シャ", ["shu"] = "シュ", ["sho"] = "ショ", ["she"] = "シェ", ["cha"] = "チャ", ["chu"] = "チュ", ["cho"] = "チョ", ["che"] = "チェ",
            ["ja"] = "ジャ", ["ju"] = "ジュ", ["jo"] = "ジョ", ["je"] = "ジェ", ["fa"] = "ファ", ["fi"] = "フィ", ["fe"] = "フェ", ["fo"] = "フォ",
            ["ti"] = "ティ", ["di"] = "ディ", ["tu"] = "ツ", ["du"] = "ドゥ", ["si"] = "シ", ["zi"] = "ジ", ["hu"] = "フ", ["we"] = "ウェ", ["wi"] = "ウィ",
            ["va"] = "ヴァ", ["vi"] = "ヴィ", ["vu"] = "ヴ", ["ve"] = "ヴェ", ["vo"] = "ヴォ",
        };
        var rows = new (string C, string Kana)[]
        {
            ("k", "カキクケコ"), ("g", "ガギグゲゴ"), ("s", "サシスセソ"), ("z", "ザジズゼゾ"), ("t", "タチツテト"), ("d", "ダヂヅデド"),
            ("n", "ナニヌネノ"), ("h", "ハヒフヘホ"), ("b", "バビブベボ"), ("p", "パピプペポ"), ("m", "マミムメモ"), ("r", "ラリルレロ"),
        };
        foreach (var (c, kana) in rows)
            for (var i = 0; i < 5; i++)
                d.TryAdd(c + "aiueo"[i], kana[i].ToString());
        foreach (var (c, kana) in new[] { ("k", "キ"), ("g", "ギ"), ("n", "ニ"), ("h", "ヒ"), ("b", "ビ"), ("p", "ピ"), ("m", "ミ"), ("r", "リ") })
        {
            d[c + "ya"] = kana + "ャ"; d[c + "yu"] = kana + "ュ"; d[c + "yo"] = kana + "ョ";
        }
        return d;
    }

    private static string Long(char c) => c switch
    {
        'ā' or 'â' => "aa", 'ī' or 'î' => "ii", 'ū' or 'û' => "uu", 'ē' or 'ê' => "ee", 'ō' or 'ô' => "ou",
        _ => c.ToString(),
    };

    /// <summary>
    /// ローマ字の題名をカタカナの読みに直す（語の間は空ける）。ローマ字として読めない語（英語の綴りの l・q・x・c など）があれば null。
    /// 英語の言葉もローマ字として読むので（hero → ヘロ）、当たらなければ Wikipedia に回す。
    /// </summary>
    public static string? ToKatakana(string romaji)
    {
        var text = string.Concat(romaji.ToLowerInvariant().Select(Long));
        var words = WordSplit().Split(text).Where(w => w.Length > 0).ToList();
        if (words.Count == 0) return null;
        var output = new List<string>();
        foreach (var word in words)
        {
            if (!word.All(char.IsAsciiLetterLower)) return null;
            var kana = WordToKana(word.Replace('l', 'r'));
            if (kana is null) return null;
            output.Add(kana);
        }
        return string.Join(' ', output);
    }

    private static string? WordToKana(string w)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < w.Length;)
        {
            var c = w[i];
            var next = i + 1 < w.Length ? w[i + 1] : '\0';
            if (c == 'n' && (next == '\0' || (!"aiueoy".Contains(next))))
            {
                sb.Append('ン'); i++; continue;
            }
            if (c == next && !"aiueon".Contains(c))
            {
                sb.Append('ッ'); i++; continue;
            }
            if (c == 't' && w.AsSpan(i).StartsWith("tch"))
            {
                sb.Append('ッ'); i++; continue;
            }
            string? hit = null;
            var len = 0;
            for (var n = Math.Min(3, w.Length - i); n >= 1 && hit is null; n--)
                if (Syllables.TryGetValue(w.Substring(i, n), out var k)) { hit = k; len = n; }
            if (hit is null) return null;
            sb.Append(hit);
            i += len;
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"[^a-z]+")]
    private static partial Regex WordSplit();

    // ---------- 比べるための形 ----------

    /// <summary>読みを比べる形：カタカナにそろえ、空白・記号・長音（ー と、「オウ」「エイ」「ゲエ」のような伸ばす音）を除き、ヲ→オ・ヂ→ジ・ヅ→ズにする。</summary>
    public static string FoldReading(string reading)
    {
        var sb = new StringBuilder();
        foreach (var raw in reading.Nfkc())
        {
            var c = raw is >= 'ぁ' and <= 'ゖ' ? (char)(raw + 0x60) : raw;
            c = c switch { 'ヲ' => 'オ', 'ヂ' => 'ジ', 'ヅ' => 'ズ', _ => c };
            if (c is < 'ァ' or > 'ヺ' && !char.IsLetterOrDigit(c)) continue;
            if (c == 'ー') continue;
            if ((c == 'ウ' || c == 'オ') && sb.Length > 0 && "オコソトノホモヨロゴゾドボポョォ".Contains(sb[^1])) continue;
            if (c == 'ウ' && sb.Length > 0 && "ウクスツヌフムユルグズブプュゥ".Contains(sb[^1])) continue;
            if (c == 'ア' && sb.Length > 0 && "アカサタナハマヤラワガザダバパャァ".Contains(sb[^1])) continue;
            if (c == 'イ' && sb.Length > 0 && "イキシチニヒミリギジヂビピエケセテネヘメレゲゼデベペェ".Contains(sb[^1])) continue;
            if (c == 'エ' && sb.Length > 0 && "エケセテネヘメレゲゼデベペェ".Contains(sb[^1])) continue;
            sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>題名を比べる形：互換文字をそろえ、空白と記号を除き、英字は大文字にする。</summary>
    public static string FoldTitle(string title) =>
        string.Concat(title.Nfkc().Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant));

    /// <summary>「本題 : 副題」の本題（読みも同じ）。</summary>
    private static string MainPart(string s) => s.Split(" : ", 2)[0].Trim();

    // ---------- 国立国会図書館サーチ ----------

    /// <summary>題名（読みでも当たる）で、from の年月より後に出た本を引く URL。</summary>
    public static Uri NdlUrl(string title, DateOnly from) =>
        new($"{NdlSearch}?title={Uri.EscapeDataString(title)}&from={from:yyyy-MM}&cnt=200");

    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/", Dcndl = "http://ndl.go.jp/dcndl/terms/",
        Dcterms = "http://purl.org/dc/terms/", Xsi = "http://www.w3.org/2001/XMLSchema-instance";

    /// <summary>OpenSearch の RSS を読む。読めない item は飛ばす。</summary>
    public static IReadOnlyList<BookRecord> ParseNdl(string xml)
    {
        var list = new List<BookRecord>();
        foreach (var item in XDocument.Parse(xml).Descendants("item"))
        {
            var title = (string?)item.Element(Dc + "title") ?? (string?)item.Element("title");
            var link = (string?)item.Element("link") ?? (string?)item.Element("guid");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(link)) continue;
            var categories = item.Elements("category").Select(c => c.Value).ToList();
            var place = (string?)item.Element(Dcndl + "publicationPlace");
            var publisher = (string?)item.Element(Dc + "publisher");
            var isbn = item.Elements(Dc + "identifier").FirstOrDefault(e => ((string?)e.Attribute(Xsi + "type"))?.EndsWith("ISBN", StringComparison.Ordinal) == true)?.Value;
            list.Add(new BookRecord(
                title.Trim(), ((string?)item.Element(Dcndl + "titleTranscription"))?.Trim(),
                VolumeNumber((string?)item.Element(Dcndl + "volume")),
                IssuedOf((string?)item.Element(Dcterms + "issued") ?? (string?)item.Element(Dc + "date")),
                publisher,
                IsBook: categories.Contains("図書"),
                Domestic: place is null ? publisher is null || !publisher.All(char.IsAscii) : place == "JP",
                link.Trim(), isbn?.Trim())
            {
                Creators = [.. item.Elements(Dc + "creator").Select(c => c.Value.Trim()).Where(c => c.Length > 0).Distinct()],
            });
        }
        return list;
    }

    /// <summary>巻の番号（「巻116」「116」「第3巻」「3巻」）。ほかの書き方（「上」「FINAL」「Vol. 3」）は null。</summary>
    public static double? VolumeNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = VolumeText().Match(text.Nfkc().Trim());
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    [GeneratedRegex(@"^(?:巻|第)?\s*(\d{1,4})\s*巻?$")]
    private static partial Regex VolumeText();

    /// <summary>発売の年月日を「2026」「2026-07」「2026-12-11」の形に（「2026.7」「[2026]」「２０２２．０８」も読む）。</summary>
    public static string? IssuedOf(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = IssuedText().Match(text.Nfkc());
        if (!m.Success) return null;
        var s = m.Groups[1].Value;
        if (m.Groups[2].Success && int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) is >= 1 and <= 12 and var month)
        {
            s += $"-{month:00}";
            if (m.Groups[3].Success && int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) is >= 1 and <= 31 and var day)
                s += $"-{day:00}";
        }
        return s;
    }

    [GeneratedRegex(@"((?:19|20)\d{2})(?:[.\-/](\d{1,2})(?:[.\-/](\d{1,2}))?)?")]
    private static partial Regex IssuedText();

    /// <summary>
    /// 引いた本から、そのシリーズの番号のある巻を選ぶ。query が読み（カタカナ）なら読みの本題が、題名なら題名の本題が同じ本だけを見る
    /// （画集・ファンブック・合本・海外版・映像は入れない）。いくつかの題名に分かれたら、巻のいちばん多い題名を採る。見つからなければ null。
    /// </summary>
    public static (string Title, IReadOnlyList<ReleaseVolume> Volumes)? Match(string query, bool isReading, IReadOnlyList<BookRecord> records)
    {
        var want = isReading ? FoldReading(query) : FoldTitle(query);
        if (want.Length == 0) return null;
        var hits = records.Where(r => r.IsBook && r.Domestic && r.Volume is not null)
            .Where(r => isReading ? r.Reading is { } rd && FoldReading(TrailingDigits().Replace(MainPart(rd), "")) == want : FoldTitle(MainPart(r.Title)) == want)
            .ToList();
        if (hits.Count == 0) return null;
        var best = hits.GroupBy(r => FoldTitle(MainPart(r.Title))).MaxBy(g => g.Select(r => r.Volume).Distinct().Count())!;
        var title = best.GroupBy(r => MainPart(r.Title)).MaxBy(g => g.Count())!.Key;
        var volumes = best.GroupBy(r => r.Volume!.Value)
            .Select(g => g.OrderByDescending(r => r.Issued?.Length ?? 0).ThenByDescending(r => r.Isbn is not null).First())
            .Select(r => new ReleaseVolume(r.Volume!.Value, MainPart(r.Title), r.Issued, r.Link, r.Isbn))
            .OrderBy(v => v.Volume)
            .ToList();
        return (title, volumes);
    }

    [GeneratedRegex(@"\d+$")]
    private static partial Regex TrailingDigits();

    // ---------- Wikipedia（読みで当たらなかったとき） ----------

    /// <summary>英語版 Wikipedia で「名前 manga」を探し、日本語版へのリンクも返してもらう URL。</summary>
    public static Uri WikipediaUrl(string name) =>
        new($"{WikipediaApi}?action=query&format=json&formatversion=2&generator=search&gsrlimit=5&prop=langlinks&lllang=ja&gsrsearch={Uri.EscapeDataString(name + " manga")}");

    /// <summary>探した順に、日本語版の題名（「(漫画)」などは外す）。アニメ・映画・一覧・登場人物の記事は飛ばす。JSON でなければ空。</summary>
    public static IReadOnlyList<string> ParseWikipedia(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return []; }
        using var _ = doc;
        if (!doc.RootElement.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var pages)) return [];
        return [.. pages.EnumerateArray()
            .OrderBy(p => p.TryGetProperty("index", out var i) ? i.GetInt32() : int.MaxValue)
            .Select(p => p.TryGetProperty("langlinks", out var links) && links.GetArrayLength() > 0 ? links[0].GetProperty("title").GetString() : null)
            .OfType<string>()
            .Where(t => !SkippedArticle().IsMatch(t))
            .Select(t => WorkSuffix().Replace(t, "").Trim())
            .Where(t => t.Length > 0)
            .Distinct()];
    }

    [GeneratedRegex(@"\((アニメ|映画|テレビアニメ|ドラマ|ゲーム)\)|一覧|登場人物")]
    private static partial Regex SkippedArticle();

    [GeneratedRegex(@"\s*\((漫画|マンガ|小説|ライトノベル)\)$")]
    private static partial Regex WorkSuffix();

    // ---------- 持っている作品の名前 ----------

    /// <summary>
    /// 持っている作品の名前（巻の印を外したもの）から、調べる名前を作る。「[作者] 」「(一般コミック)」のような括弧と、「_」「.」を外す。
    /// 何も残らなければ null。
    /// </summary>
    public static string? SearchName(string baseTitle)
    {
        var s = Brackets().Replace(baseTitle.Nfkc(), " ");
        s = Separators().Replace(s, " ").Trim();
        return s.Length == 0 ? null : s;
    }

    [GeneratedRegex(@"[\[\(（【][^\]\)）】]*[\]\)）】]")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"[_.\s]+")]
    private static partial Regex Separators();

    /// <summary>もう一度調べるころか（見つかったシリーズは 7 日、見つからなかったシリーズは 30 日あける）。</summary>
    public static bool IsDue(SeriesCheck? check, DateTimeOffset now) =>
        check is null || now - check.CheckedAt >= (check.Title is null ? TimeSpan.FromDays(30) : TimeSpan.FromDays(7));
}

/// <summary>調べた結果を覚えておくファイル（データのフォルダーの new-releases.json）。</summary>
public sealed class NewReleaseStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly string _path;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SeriesCheck> _checks = [];
    private bool _loaded;

    public NewReleaseStore(string path)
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
        foreach (var (key, check) in read)
            _checks.TryAdd(key, check);
    }

    private sealed record FileShape(List<SeriesCheck> Series);

    private static Dictionary<string, SeriesCheck>? Read(string path)
    {
        if (!KeptText.TryRead(path, out var text))
            return null;
        try
        {
            if (text is not null && JsonSerializer.Deserialize<FileShape>(text, Json) is { Series: { } list })
                return list.Where(c => c.Key is not null).GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.Last() with { Volumes = g.Last().Volumes ?? [] });
        }
        catch (JsonException)
        {
            KeptText.KeepBroken(path); // 壊れている。控えを残して、はじめから調べ直す
        }
        return [];
    }

    public SeriesCheck? Get(string key)
    {
        lock (_gate) return _checks.GetValueOrDefault(key);
    }

    public IReadOnlyList<SeriesCheck> All()
    {
        lock (_gate) return [.. _checks.Values];
    }

    /// <summary>結果を覚えて、ファイルに書く（書きかけで止まっても壊れないよう、別の名前に書いてから置き換える）。</summary>
    public void Put(SeriesCheck check)
    {
        lock (_gate)
        {
            Load();
            _checks[check.Key] = check;
            if (!_loaded)
                return; // まだ読めない。手元にだけ覚えておき、読めたときに合わせて書く
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new FileShape([.. _checks.Values.OrderBy(c => c.Key, StringComparer.Ordinal)]), Json));
            File.Move(temp, _path, overwrite: true);
        }
    }
}
