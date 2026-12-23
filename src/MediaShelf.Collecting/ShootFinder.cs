using System.Net;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 撮影会の主催者とコスプレイベントの日程のページを読む（2026-12-23 ユーザー決定）。誰でも見られるページだけを、robots.txt に従って、2 秒ずつ空けて読む。
/// </summary>
public sealed partial class ShootFinder(HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null)
{
    /// <summary>コスプレイベントの全国の一覧（コスナビ。robots.txt で読み取りを断っていない。2026-12-23 に確認）。</summary>
    public const string CosplayUrl = "https://cosnavi.biz/events/?type=1", CosplayName = "コスナビ";

    /// <summary>1 日に 1 回だけ読む。</summary>
    public static readonly TimeSpan Every = TimeSpan.FromHours(20);

    private readonly TimeSpan _gap = handler is null ? TimeSpan.FromSeconds(2) : TimeSpan.Zero;
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, RobotsRules> _robots = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    private DateOnly Today => DateOnly.FromDateTime(_now().LocalDateTime);

    public bool IsDue(ShootSource source) => source.TriedAt is not { } at || _now() - at is var age && (age >= Every || age < TimeSpan.Zero);

    /// <summary>登録する前に確かめる: 日程が読めるか、出演者が 18 歳以上だと書いてあるか。</summary>
    /// <param name="rulesUrl">年齢の記載があるページ（なければ、ページのリンクから規約・モデルの募集のページを探す）。</param>
    /// <exception cref="FormatException">登録できない理由。</exception>
    /// <exception cref="HttpRequestException">つながらない。</exception>
    public async Task<(string Name, string Statement, IReadOnlyList<ShootEntry> Entries)> TryAsync(string url, string? name, string? rulesUrl, CancellationToken ct)
    {
        var page = Address(url, "スケジュールのページ");
        var rules = string.IsNullOrWhiteSpace(rulesUrl) ? null : Address(rulesUrl, "年齢の記載があるページ");
        using var http = Client();
        var html = await ReadAsync(http, page, ct);
        var entries = ShootListReader.Read(html, page, Today);
        if (entries.Count == 0) throw new FormatException("このページから、これからの日程を読み取れませんでした。日付と名前が並んでいるページの URL を入れてください。");
        var minors = ShootAges.HasMinors(html);
        var statement = ShootAges.Statement(html, isRecruiting: false);
        foreach (var (at, recruiting) in rules is not null ? [(rules.AbsoluteUri, true)] : statement is null ? ShootAges.RulePages(html, page) : [])
        {
            if (statement is not null && rules is null) break;
            string text;
            try { text = await ReadAsync(http, new Uri(at), ct); }
            catch (Exception e) when (rules is null && e is HttpRequestException or FormatException) { continue; } // 読めない規約のページは飛ばす
            minors |= ShootAges.HasMinors(text);
            statement ??= ShootAges.Statement(text, recruiting);
        }
        if (minors) throw new ShootAgeException();
        if (statement is null) throw new FormatException("出演者が 18 歳以上だという記載が見つかりませんでした。モデルの募集や規約など、書いてあるページの URL を「年齢の記載があるページ」に入れてください。");
        return (string.IsNullOrWhiteSpace(name) ? TitleOf(html) ?? page.Host : name.Trim(), statement, entries);
    }

    /// <summary>日程を読む。登録したあとに 18 歳未満の人の撮影会を扱うようになっていれば、<see cref="ShootAgeException"/>。</summary>
    public async Task<IReadOnlyList<ShootEntry>> ReadAsync(ShootSource source, CancellationToken ct)
    {
        using var http = Client();
        var page = new Uri(source.Url);
        var html = await ReadAsync(http, page, ct);
        if (source.Kind == ShootKind.Studio && ShootAges.HasMinors(html)) throw new ShootAgeException();
        return ShootListReader.Read(html, page, Today);
    }

    private static Uri Address(string url, string what) => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var at) && at.Scheme is "http" or "https" ? at
        : throw new FormatException($"{what}の URL は、https:// から始まる形で入れてください。");

    private static string? TitleOf(string html) => Title().Match(html) is { Success: true } m
        && WebUtility.HtmlDecode(m.Groups[1].Value).Nfkc().Split(['|', '｜', '–', '—', '-', '【'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is [var first, ..]
        ? first.Length > 40 ? first[..40] : first : null;

    // ───────────── ページを読む ─────────────

    private HttpClient Client()
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }, disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 20 << 20 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return http;
    }

    private async Task<string> ReadAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        if (!_robots.TryGetValue(url.Authority, out var rules))
        {
            var (code, text) = await GetAsync(http, new Uri(url, "/robots.txt"), ct);
            _robots[url.Authority] = rules = RobotsRules.Parse(code == HttpStatusCode.OK ? text : "");
        }
        if (!rules.Allows(url)) throw new FormatException("このページは、アプリからの読み取りを断っています（robots.txt）。");
        var (status, html) = await GetAsync(http, url, ct);
        return status switch
        {
            HttpStatusCode.OK => html,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => throw new FormatException("このページは、アプリからの読み取りを断っているか、ログインが要ります。"),
            HttpStatusCode.NotFound or HttpStatusCode.Gone => throw new FormatException("ページがありません。URL を確かめてください。"),
            _ => throw new HttpRequestException($"ページを開けませんでした（{(int)status}）。", null, status),
        };
    }

    private async Task<(HttpStatusCode Status, string Text)> GetAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        if (_last + _gap - DateTimeOffset.Now is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        try
        {
            using var response = await http.GetAsync(url, ct);
            return (response.StatusCode, response.IsSuccessStatusCode ? EventFinder.Decode(await response.Content.ReadAsByteArrayAsync(ct), response.Content.Headers.ContentType?.CharSet) : "");
        }
        finally { _last = DateTimeOffset.Now; }
    }

    [GeneratedRegex(@"<title[^>]*>\s*([^<]{1,200})", RegexOptions.IgnoreCase)]
    private static partial Regex Title();
}

/// <summary>18 歳未満の人が出る撮影会も扱っている主催者（日程を出さない）。</summary>
public sealed class ShootAgeException() : FormatException("18 歳未満の人が出る撮影会も扱っている主催者のようなので、日程を出せません。");

/// <summary>日程の名前から、登録した人を見つける。</summary>
public sealed class ShootPeople
{
    /// <summary>名前の一部として探す、いちばん短い長さ（短い名前は、区切りごとの言葉と同じときだけ）。</summary>
    private const int PartLength = 4;

    private readonly Dictionary<string, List<long>> _words = [];
    private readonly List<(string Key, long Id)> _parts = [];

    public ShootPeople(IEnumerable<CreatorSummary> creators)
    {
        foreach (var c in creators)
            foreach (var key in c.Aliases.Append(c.Name).Append(ComikeCreators.NameOnly(c.Name)).Select(ComikeCreators.Key).Where(k => k.Length >= 2).Distinct())
            {
                if (!_words.TryGetValue(key, out var ids)) _words[key] = ids = [];
                ids.Add(c.Id);
                if (key.Length >= PartLength) _parts.Add((key, c.Id));
            }
    }

    public IReadOnlyList<long> In(string title)
    {
        var whole = ComikeCreators.Key(title);
        var found = title.Split([' ', '　', '・', '/', '／', '、', ',', '&', '＆', '【', '】', '「', '」', '(', ')', '（', '）', '×', '|', '｜'], StringSplitOptions.RemoveEmptyEntries)
            .Select(ComikeCreators.Key).Append(whole).SelectMany(w => _words.GetValueOrDefault(w) ?? []);
        return [.. found.Concat(_parts.Where(p => whole.Contains(p.Key, StringComparison.Ordinal)).Select(p => p.Id)).Distinct()];
    }
}
