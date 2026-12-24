using System.Globalization;
using System.Text;

namespace MediaShelf.Collecting;

/// <summary>候補リスト（URL貼り付け・CSV）の読み取り。</summary>
public static class CandidateParser
{
    public const string CsvTemplate =
        "url,title,added_at,views,rating,duration,pages,rank\r\n" +
        "https://rule34video.com/video/1234567/example/,動画の例,2026-11-05T21:30:00+09:00,1200,92.5,12:34,,1\r\n" +
        "https://hitomi.la/galleries/1234567.html,作品の例,2026-11-05T08:00:00+09:00,,,,32,\r\n";

    /// <summary>1行に1件の作品URL。</summary>
    public static ParseResult ParseUrls(string text)
    {
        var items = new List<CandidateInput>();
        var errors = new List<InputError>();
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (Sources.TryParseUrl(line, out var source, out var id))
                items.Add(new CandidateInput { Source = source, ExternalId = id, Url = line });
            else
                errors.Add(new(i + 1, "作品の個別ページURLとして認識できません：" + Shorten(line)));
        }
        return new(items, errors);
    }

    static readonly Dictionary<string, string> HeaderAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["url"] = "url", ["source"] = "source", ["提供元"] = "source",
        ["id"] = "id", ["external_id"] = "id", ["作品id"] = "id",
        ["title"] = "title", ["タイトル"] = "title",
        ["added_at"] = "added_at", ["date"] = "added_at", ["日時"] = "added_at", ["追加日時"] = "added_at",
        ["views"] = "views", ["閲覧数"] = "views",
        ["rating"] = "rating", ["評価"] = "rating",
        ["duration"] = "duration", ["長さ"] = "duration",
        ["pages"] = "pages", ["ページ数"] = "pages",
        ["rank"] = "rank", ["順位"] = "rank", ["元順位"] = "rank",
    };

    /// <summary>
    /// 見出し行つきCSV。提供元と作品ID（url列、またはsource列とid列）が必須で、ほかは任意。
    /// 読めない値がある行は取り込まずにエラーとして返す（欠損を0扱いしない）。
    /// </summary>
    public static ParseResult ParseCsv(string text)
    {
        var items = new List<CandidateInput>();
        var errors = new List<InputError>();
        using var records = ReadCsv(text).GetEnumerator();
        if (!records.MoveNext()) return new(items, [new(0, "CSVが空です。")]);

        var columns = new Dictionary<string, int>();
        var header = records.Current.Fields;
        for (int i = 0; i < header.Count; i++)
            if (HeaderAliases.TryGetValue(header[i].Trim(), out var key)) columns.TryAdd(key, i);
        if (!columns.ContainsKey("url") && !(columns.ContainsKey("source") && columns.ContainsKey("id")))
            return new(items, [new(1, "見出し行に url 列、または source 列と id 列が必要です。")]);

        while (records.MoveNext())
        {
            var (line, fields) = records.Current;
            if (fields.All(string.IsNullOrWhiteSpace)) continue;
            string? Get(string key) =>
                columns.TryGetValue(key, out var i) && i < fields.Count && !string.IsNullOrWhiteSpace(fields[i]) ? fields[i].Trim() : null;
            try
            {
                items.Add(ParseRow(Get));
            }
            catch (FormatException ex)
            {
                errors.Add(new(line, ex.Message));
            }
        }
        return new(items, errors);
    }

    static CandidateInput ParseRow(Func<string, string?> get)
    {
        string source, id;
        var url = get("url");
        var rawSource = get("source");
        var rawId = get("id");
        if (url != null)
        {
            if (!Sources.TryParseUrl(url, out source, out id))
                throw new FormatException("作品の個別ページURLとして認識できません：" + Shorten(url));
            if (rawSource != null && Sources.Normalize(rawSource) != source)
                throw new FormatException($"source「{rawSource}」がURLの提供元と一致しません。");
            if (rawId != null && rawId != id)
                throw new FormatException($"id「{rawId}」がURLの作品IDと一致しません。");
        }
        else
        {
            source = Sources.Normalize(rawSource) ?? throw new FormatException($"提供元「{rawSource}」が分かりません（rule34video / hitomi）。");
            id = rawId ?? throw new FormatException("作品IDがありません。");
            if (source == Sources.YouTube || !Sources.IsValidId(source, id))
                throw new FormatException($"作品ID「{id}」の形式が正しくありません。");
        }

        DateTimeOffset? addedAt = null;
        string? addedRaw = null;
        if (get("added_at") is { } date)
        {
            if (Jst.TryParseWithOffset(date, out var t)) addedAt = t;
            else addedRaw = date; // 時差の根拠がない値は変換せず「日時不明」として扱う
        }

        return new CandidateInput
        {
            Source = source,
            ExternalId = id,
            Url = url,
            Title = get("title"),
            AddedAt = addedAt,
            AddedAtRaw = addedRaw,
            Views = get("views") is { } v ? ParseLong(v.Replace(",", ""), "閲覧数") : null,
            Rating = get("rating") is { } r ? ParseDouble(r.TrimEnd('%'), "評価") : null,
            DurationSeconds = get("duration") is { } d ? ParseDuration(d) : null,
            Pages = get("pages") is { } p ? ParsePositiveInt(p, "ページ数") : null,
            OriginalRank = get("rank") is { } k ? ParsePositiveInt(k, "順位") : null,
        };
    }

    static long ParseLong(string s, string name) =>
        long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v
        : throw new FormatException($"{name}「{s}」を数値として読めません。");

    static double ParseDouble(string s, string name) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v
        : throw new FormatException($"{name}「{s}」を数値として読めません。");

    static int ParsePositiveInt(string s, string name) =>
        int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? v
        : throw new FormatException($"{name}「{s}」は1以上の整数で指定してください。");

    /// <summary>秒数、または m:ss / h:mm:ss。</summary>
    public static int ParseDuration(string s)
    {
        var parts = s.Split(':');
        if (parts.Length <= 3 && parts.All(p => p.Length is > 0 and <= 9 && p.All(char.IsAsciiDigit)))
        {
            long total = 0;
            foreach (var p in parts) total = total * 60 + long.Parse(p, CultureInfo.InvariantCulture);
            if (total <= int.MaxValue) return (int)total;
        }
        throw new FormatException($"長さ「{s}」を読めません（例：754 または 12:34）。");
    }

    /// <summary>UTF-8（BOM有無）を優先し、読めなければ Shift_JIS（Excel の既定CSV）として読む。</summary>
    public static string DecodeText(byte[] bytes)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(932).GetString(bytes);
        }
    }

    /// <summary>RFC 4180 形式のCSV。引用符内の改行・"" のエスケープに対応する。</summary>
    internal static IEnumerable<(int Line, List<string> Fields)> ReadCsv(string text)
    {
        int i = text.Length > 0 && text[0] == '﻿' ? 1 : 0, line = 1;
        var sb = new StringBuilder();
        while (i < text.Length)
        {
            int start = line;
            var fields = new List<string>();
            bool quoted = false, end = false;
            sb.Clear();
            while (i < text.Length && !end)
            {
                char ch = text[i++];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i < text.Length && text[i] == '"') { sb.Append('"'); i++; }
                        else quoted = false;
                    }
                    else
                    {
                        if (ch == '\n') line++;
                        sb.Append(ch);
                    }
                    continue;
                }
                switch (ch)
                {
                    case '"': quoted = true; break;
                    case ',': fields.Add(sb.ToString()); sb.Clear(); break;
                    case '\r': break;
                    case '\n': line++; end = true; break;
                    default: sb.Append(ch); break;
                }
            }
            fields.Add(sb.ToString());
            yield return (start, fields);
        }
    }

    static string Shorten(string s) => s.Length <= 80 ? s : s.Cut(80) + "…";
}
