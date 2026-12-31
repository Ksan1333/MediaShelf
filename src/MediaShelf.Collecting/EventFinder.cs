using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>見に行った結果。</summary>
/// <param name="Listed">サークルの一覧を新しく取った・取り直した回。</param>
/// <param name="Failed">つながらなかった・読めなかった催しの名前。</param>
public sealed record EventCheck(IReadOnlyList<ComikeEvent> Listed, IReadOnlyList<string> Failed)
{
    /// <summary>新しく覚えた回（一覧はまだのものも）。</summary>
    public IReadOnlyList<ComikeEvent> Added { get; init; } = [];
}

/// <summary>
/// 即売会のサークルの一覧を、主催者のページから取る（2026-12-23 ユーザー希望「コミケだけでなく他のイベントを自動で紐づけたり」）。
/// <see cref="Series"/> の催しは、次の回と一覧が出ていないか 1 日に 1 回だけ見に行く。ほかの催しは、一覧のページの URL か、写した文字から足す。
/// 誰でも見られるページだけを、2 秒ずつ空けて 1 ページずつ読む。
/// </summary>
/// <param name="root">回ごとのフォルダーを置く場所（collect\comike）。</param>
public sealed partial class EventFinder(string root, HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null)
{
    public const string Comiket = "comiket", Comitia = "comitia", KansaiComitia = "kansai-comitia", Reitaisai = "reitaisai", SunshineCreation = "sunshine-creation",
        ComicTreasure = "comic-treasure", Comic1 = "comic1", M3 = "m3";

    /// <summary>自動で見に行く催し。</summary>
    public static IReadOnlyList<(string Key, string Name)> Series { get; } = [(Comiket, "コミケ"), (Comitia, "コミティア"), (KansaiComitia, "関西コミティア"), (Reitaisai, "例大祭"),
        (SunshineCreation, "サンクリ"), (ComicTreasure, "こみトレ"), (Comic1, "COMIC1"), (M3, "M3")];

    /// <summary>サークルの一覧を、主催者のページから自動で取れる催しか（こみトレは、ログインの要るカタログにだけ載る）。</summary>
    public static bool FindsList(string? series) => series is not null and not ComicTreasure;

    /// <summary>公開のあとも、取りやめや場所の変更があるので、開催の 2 日前までは 3 日おきに取り直す。</summary>
    private static readonly TimeSpan Again = TimeSpan.FromDays(3), Every = TimeSpan.FromHours(20);

    /// <summary>終わって 60 日より前の回は、わざわざ取りに行かない。</summary>
    private const int OldDays = 60;

    /// <summary>一覧のページは、開催の 100 日前から見に行く（どの催しも、もっと近くなってから公開する）。</summary>
    private const int ListDays = 100;

    private readonly TimeSpan _gap = handler is null ? TimeSpan.FromSeconds(2) : TimeSpan.Zero;
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    private string StampOf(string series) => Path.Combine(root, $"checked-{series}.txt");

    /// <summary>まえに見に行ってから、まだ 1 日たっていないか。</summary>
    private bool IsFresh(string series)
    {
        try { return File.Exists(StampOf(series)) && _now() - File.GetLastWriteTime(StampOf(series)) is var age && age >= TimeSpan.Zero && age < Every; }
        catch (IOException) { return false; }
    }

    /// <summary>新しい回と、公開された一覧を見に行く。</summary>
    /// <param name="force">1 日たっていなくても見に行く（画面の「今すぐ調べる」）。</param>
    public async Task<EventCheck> CheckAsync(bool force, CancellationToken ct)
    {
        var (listed, failed) = (new List<ComikeEvent>(), new List<string>());
        var before = Ids();
        using var http = Client();
        foreach (var (key, name) in Series)
        {
            if (!force && IsFresh(key)) continue;
            try
            {
                if (key == Comiket)
                    await CheckComiketAsync(http, force, listed, ct);
                else
                {
                    var found = await FindAsync(http, key, ct);
                    foreach (var info in found.Concat(Known(key).Where(k => !found.Any(f => f.Id.Equals(k.Id, StringComparison.OrdinalIgnoreCase)))))
                        if (await TakeAsync(http, info, force, ct) is { } taken) listed.Add(taken);
                }
                Stamp(key);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException || e is TaskCanceledException && !ct.IsCancellationRequested)
            {
                failed.Add(name); // 次の回（1 時間後）にもう一度
                if (e is FormatException) Stamp(key); // 形が変わったものは、すぐ取り直しても同じなので、次の日に
            }
        }
        return new(listed, failed) { Added = [.. ComikeFiles.EventsIn(root, DateOnly.FromDateTime(_now().LocalDateTime)).Where(e => !before.Contains(e.Id))] };
    }

    private HashSet<string> Ids() => ComikeFiles.EventsIn(root, DateOnly.FromDateTime(_now().LocalDateTime)).Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task<IReadOnlyList<ComikeEvent>> FindAsync(HttpClient http, string series, CancellationToken ct) => series switch
    {
        Comitia => await FindComitiaAsync(http, ct),
        Reitaisai => await FindReitaisaiAsync(http, ct),
        _ => await FindNextAsync(http, series, ct),
    };

    /// <summary>もう覚えている、これから開かれる回。主催者のページが次の回に替わったあとも、開催の日までは一覧を取り直す。</summary>
    private IEnumerable<ComikeEvent> Known(string series)
    {
        var today = DateOnly.FromDateTime(_now().LocalDateTime);
        return ComikeFiles.EventsIn(root, today).Where(e => e.Series == series && e.Days.Count > 0 && !e.IsOver(today));
    }

    private void Stamp(string series)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(StampOf(series), "");
        File.SetLastWriteTime(StampOf(series), _now().LocalDateTime);
    }

    // ───────────── コミケ ─────────────

    private const string ComiketSite = "https://www.comiket.co.jp/";

    /// <summary>コミケラボのトップから回の番号が読めないとき、何日前から一覧を取りに行ってみるか。</summary>
    private const int ComiketTryDays = 60;

    /// <summary>
    /// 次の回の番号・日付・会場を公式サイトのトップから読み、コミケラボに一覧が出たら取る。開催の 2 日前までは 3 日おきに取り直す
    /// （直前と当日は取り直さない。スマホに保存した一覧が古い版になり、会場で開けなくなるため）。
    /// </summary>
    private async Task CheckComiketAsync(HttpClient http, bool force, List<ComikeEvent> listed, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_now().LocalDateTime);
        var found = ComiketsIn(PlainText(await ReadAsync(http, ComiketSite, false, ct) ?? ""));
        foreach (var info in found.Where(e => e.Days[^1].AddDays(OldDays) >= today))
        {
            var files = new ComikeFiles(root, info.Id);
            if (files.Info.Days is [var start, ..] && today >= start.AddDays(-1)) continue; // 直前と当日は書き換えない（読み違えると、会場で日のタブが消える）
            files.SaveInfo(files.Info with { Days = info.Days, Venue = info.Venue, Site = info.Site, Series = Comiket });
        }
        int? newest = null;
        var looked = false;
        foreach (var info in ComikeFiles.EventsIn(root, today).Where(e => e.IsComike && e.Days.Count > 0 && !e.IsOver(today)))
        {
            var files = new ComikeFiles(root, info.Id, handler);
            var has = files.HasData;
            if (has && (today >= info.Days[0].AddDays(-1) || !force && _now().LocalDateTime - files.FetchedAt < Again)) continue;
            if (!looked)
            {
                string? top;
                try { top = await ReadAsync(http, Comike.SiteRoot + "/", false, ct); }
                catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
                {
                    break; // コミケラボだけがつながらない（なくなった）。公式サイトは読めているので、次の日にまた見る
                }
                newest = ComiketNumber().Matches(top ?? "").Select(m => (int?)int.Parse(m.Groups[1].Value + m.Groups[2].Value, CultureInfo.InvariantCulture)).Max();
                looked = true;
            }
            // まだ前の回のままなら、データは取りに行かない
            if (newest is { } n ? n != int.Parse(info.Id.AsSpan(1), CultureInfo.InvariantCulture) : info.Days[0].AddDays(-ComiketTryDays) > today) continue;
            try
            {
                await files.FetchAsync(refresh: has, null, ct);
                listed.Add(files.Info with { CircleCount = files.LoadCircles().Count(c => !ComikeCompanies.IsCompany(c)) });
            }
            catch (ComikeNotReadyException)
            {
                // 次の日にまた見る
            }
        }
        if (found.Count == 0) throw new FormatException("コミケの公式サイトから、次の回を読めない");
    }

    /// <summary>公式サイトのトップの「コミックマーケット１１０は、東京ビッグサイト全館にて2027年8月14日〜15日の２日間開催です」。</summary>
    internal static IReadOnlyList<ComikeEvent> ComiketsIn(string text) =>
        [.. ComiketLine().Matches(text.Nfkc()).Select(m => new ComikeEvent($"C{m.Groups[1].Value}", DatesIn(m.Groups[3].Value))
        {
            Venue = string.Concat(m.Groups[2].Value.Where(c => !char.IsWhiteSpace(c))), Site = ComiketSite, Series = Comiket,
        }).Where(e => e.Days.Count > 0).DistinctBy(e => e.Id)];

    /// <summary>回の情報を覚え、一覧が公開されていれば取る。新しく取ったときだけ返す。</summary>
    private async Task<ComikeEvent?> TakeAsync(HttpClient http, ComikeEvent found, bool force, CancellationToken ct)
    {
        var files = new ComikeFiles(root, found.Id);
        var before = files.HasInfo ? files.Info : null;
        var today = DateOnly.FromDateTime(_now().LocalDateTime);
        if (before is null && found.Days.Count > 0 && found.Days[^1].AddDays(OldDays) < today) return null;
        var info = found with
        {
            // 主催者のページの形が変わって読めなくなったら、前に読んだ日付と会場を使う
            Days = found.Days.Count > 0 ? found.Days : before?.Days ?? [], Venue = found.Venue ?? before?.Venue,
            ListedAt = before?.ListedAt, CircleCount = before?.CircleCount ?? 0, MapUrl = before?.MapUrl ?? found.MapUrl,
            ListUrl = found.ListUrl ?? before?.ListUrl, // 一覧のない催しに、自分で入れたページ
        };
        // 直前と当日は取り直さない（スマホに保存した一覧が古い版になり、会場で開けなくなる）
        var soon = info.Days.Count > 0 && today >= info.Days[0].AddDays(-1);
        var due = info.ListUrl is not null && (info.ListedAt is { } at ? !info.IsOver(today) && (force || _now() - at >= Again && !soon)
            : force || info.Days.Count == 0 || info.Days[0].AddDays(-ListDays) <= today);
        List<ComikeCircle> circles = [];
        foreach (var url in due ? ListPages(info) : [])
        {
            if (await ReadAsync(http, url, sameAddress: true, ct) is not { } page || CircleListReader.Read(page) is not { Count: >= 20 } read) continue;
            (circles, info) = (read, info with { ListUrl = url });
            break;
        }
        // 作りかけのページや、形が変わって読めなくなったページで、前の一覧を消さない
        if (circles.Count < 20 || circles.Count * 2 < info.CircleCount)
        {
            files.SaveInfo(info);
            return null;
        }
        info = info with { ListedAt = _now(), CircleCount = circles.Count };
        files.SaveCircles(info, circles);
        return info;
    }

    private async Task<IReadOnlyList<ComikeEvent>> FindComitiaAsync(HttpClient http, CancellationToken ct)
    {
        const string site = "https://www.comitia.co.jp/";
        var numbers = ComitiaPage().Matches(await ReadAsync(http, site, false, ct) ?? "").Select(m => int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture)).ToList();
        if (numbers.Count == 0) throw new InvalidOperationException("回の番号が見つからない");
        var number = numbers.Max();
        var page = PlainText(await ReadAsync(http, $"{site}html/{number}.html", false, ct) ?? "");
        return [new($"COMITIA{number}", DatesIn(After(page, "日程")))
        {
            Name = $"コミティア{number}", Venue = Line(After(page, "場所")), Site = $"{site}html/{number}.html",
            ListUrl = $"{site}history/{number}list.html", Series = Comitia,
        }];
    }

    private async Task<IReadOnlyList<ComikeEvent>> FindReitaisaiAsync(HttpClient http, CancellationToken ct)
    {
        const string site = "https://reitaisai.com/";
        var latest = ReitaisaiPage().Matches(await ReadAsync(http, site, false, ct) ?? "")
            .Select(m => (Kind: m.Groups[1].Value, Number: int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture)))
            .GroupBy(p => p.Kind).Select(g => g.MaxBy(p => p.Number)).ToList();
        if (latest.Count == 0) throw new InvalidOperationException("回のページが見つからない");
        var list = new List<ComikeEvent>();
        foreach (var (kind, number) in latest)
        {
            var name = kind switch { "arts" => $"秋季例大祭{number}", "srts" => $"例大祭静岡{number}", _ => $"例大祭{number}" };
            var url = $"{site}{kind}{number}/";
            // 終わった回の一覧は、もう変わらない
            if (new ComikeFiles(root, name) is { HasInfo: true, Info: { ListedAt: not null } old } && old.IsOver(DateOnly.FromDateTime(_now().LocalDateTime))) continue;
            var page = PlainText(await ReadAsync(http, url, false, ct) ?? "");
            list.Add(new(name, DatesIn(After(page, "日付"))) { Name = name, Venue = Line(After(page, "会場")), Site = url, ListUrl = $"{url}circle-place-assign/", Series = Reitaisai });
        }
        return list;
    }

    // ───────────── 手で足す催し ─────────────

    /// <summary>規約で、ブラウザー以外からの読み取りを断っているサイト（写した文字からなら入れられる）。</summary>
    private static readonly string[] Refused = ["circle.ms"];

    /// <summary>一覧のページから、催しを足す・取り直す。</summary>
    /// <exception cref="FormatException">一覧が見つからない・読んではいけないページ。</exception>
    /// <exception cref="HttpRequestException">つながらない。</exception>
    public async Task<ComikeEvent> AddFromPageAsync(ComikeEvent info, CancellationToken ct)
    {
        if (!Uri.TryCreate(info.ListUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw new FormatException("一覧のページの URL は、https:// から始まる形で入れてください。");
        if (Refused.Any(h => url.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase)))
            throw new FormatException("このサイトは、アプリからの読み取りを断っています。ブラウザーで一覧を開いて写し、「写した文字」に貼ってください。");
        using var http = Client();
        var page = await ReadAsync(http, info.ListUrl, false, ct) ?? throw new HttpRequestException("ページがありません。URL を確かめてください。");
        var dates = info.Days.Count > 0 ? info.Days : DatesIn(PlainText(page));
        return Add(info with { Days = dates }, page);
    }

    /// <summary>写した文字から、催しを足す・入れ直す。</summary>
    /// <exception cref="FormatException">一覧が見つからない。</exception>
    public ComikeEvent AddFromText(ComikeEvent info, string text) => Add(info, text);

    /// <summary>名前・日付・配置図だけを直す（一覧はそのまま）。</summary>
    public ComikeEvent Rename(ComikeEvent info)
    {
        new ComikeFiles(root, info.Id).SaveInfo(info);
        return info;
    }

    private ComikeEvent Add(ComikeEvent info, string text)
    {
        var circles = CircleListReader.Read(text);
        if (circles.Count == 0)
            throw new FormatException("サークルの一覧が見つかりませんでした。場所（A01a など）とサークル名が並んでいるページか文字を入れてください。");
        var saved = info with { ListedAt = _now(), CircleCount = circles.Count };
        new ComikeFiles(root, info.Id).SaveCircles(saved, circles);
        return saved;
    }

    /// <summary>名前から、フォルダーとタグに使う形を作る（使えない文字を除く。もうあれば番号を付ける）。</summary>
    public string NewId(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var id = string.Concat(name.Nfkc().Where(c => !bad.Contains(c) && !char.IsWhiteSpace(c) && c != '#')).Trim('.');
        id = id.Cut(40).TrimEnd('.');
        if (id.Length == 0 || Comike.IsComike(id) || DeviceName().IsMatch(id)) id = "催し" + id;
        var free = id;
        for (var i = 2; Directory.Exists(Path.Combine(root, free)); i++) free = $"{id}-{i}";
        return free;
    }

    // ───────────── ページを読む ─────────────

    private HttpClient Client()
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }, disposeHandler: handler is null) { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 40_000_000 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return http;
    }

    /// <summary>ページの文字。ない（404）・別のページへ送られた（<paramref name="sameAddress"/> のとき）なら null。</summary>
    private async Task<string?> ReadAsync(HttpClient http, string url, bool sameAddress, CancellationToken ct)
    {
        if (_last + _gap - DateTimeOffset.Now is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
            response.EnsureSuccessStatusCode();
            if (sameAddress && response.RequestMessage?.RequestUri is { } final && final.AbsolutePath.Trim('/') != new Uri(url).AbsolutePath.Trim('/')) return null;
            return Decode(await response.Content.ReadAsByteArrayAsync(ct), response.Content.Headers.ContentType?.CharSet);
        }
        finally { _last = DateTimeOffset.Now; }
    }

    /// <summary>文字コードは、送られてきた印か、ページの頭の charset から（古いサイトには Shift_JIS・EUC-JP もある）。</summary>
    internal static string Decode(byte[] bytes, string? charset)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var name = charset?.Trim('"', ' ') is { Length: > 0 } given ? given : Charset().Match(Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096))).Groups[1].Value;
        try { return (name.Length == 0 ? Encoding.UTF8 : Encoding.GetEncoding(name)).GetString(bytes); }
        catch (ArgumentException) { return Encoding.UTF8.GetString(bytes); }
    }

    /// <summary>はじめに出てくる日付。「5月3日・4日」「12/29〜31」のような続きの日も読む。</summary>
    internal static IReadOnlyList<DateOnly> DatesIn(string text)
    {
        var m = FullDate().Match(text.Nfkc());
        if (!m.Success || !DateOnly.TryParseExact($"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}", "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)) return [];
        var days = new List<DateOnly> { first };
        if (m.Groups[5].Success && int.Parse(m.Groups[5].ValueSpan, CultureInfo.InvariantCulture) is var last)
        {
            var month = m.Groups[4].Success ? int.Parse(m.Groups[4].ValueSpan, CultureInfo.InvariantCulture) : first.Month;
            for (var day = first.AddDays(1); days.Count < 7 && day.Year == first.Year && (day.Month, day.Day).CompareTo((month, last)) <= 0 && day.Month <= month; day = day.AddDays(1)) days.Add(day);
        }
        return days;
    }

    private static string PlainText(string html) => Blank().Replace(WebUtility.HtmlDecode(Tag().Replace(Script().Replace(html, ""), "\n")), "\n");

    /// <summary>見出しの言葉のあとの文字（なければ空）。</summary>
    private static string After(string text, string word) => Regex.Match(text, $@"(?:^|\n)\s*{word}\s*\n?\s*[:：]?\s*(.{{1,120}})", RegexOptions.Singleline) is { Success: true } m ? m.Groups[1].Value : "";

    private static string? Line(string text) => text.Split('\n')[0].Trim(' ', '：', ':') is { Length: > 0 } line ? line : null;

    [GeneratedRegex(@"コミックマーケット\s*(\d{2,3})\s*は、([^。、]{1,60}?)にて\s*(20\d\d年[^。]{1,60}?)(?:の\s*\d\s*日間|開催)")]
    private static partial Regex ComiketLine();
    [GeneratedRegex(@"/c(\d{2,3})(?=[/""'])|(?<![\w#])C(\d{2,3})(?!\w)")]
    private static partial Regex ComiketNumber();
    [GeneratedRegex(@"html/(\d{2,4})\.html")]
    private static partial Regex ComitiaPage();
    [GeneratedRegex(@"/(arts|srts|rts)(\d{1,3})(?=[/""'])")]
    private static partial Regex ReitaisaiPage();
    [GeneratedRegex(@"(20\d\d)\s*[年/.\-]\s*(\d{1,2})\s*[月/.\-]\s*(\d{1,2})\s*日?\s*(?:\([^)]{0,6}\))?\s*(?:[~〜・,、\-–—]\s*(?:(\d{1,2})\s*[月/])?\s*(\d{1,2})(?=\s*(?:日|\(|$|\s))(?!\s*[:時]))?")]
    private static partial Regex FullDate();
    [GeneratedRegex(@"charset\s*=\s*[""']?([\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Charset();
    [GeneratedRegex(@"<!--.*?-->|<(script|style)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Script();
    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();
    [GeneratedRegex(@"[ \t\r]*\n\s*")]
    private static partial Regex Blank();
    [GeneratedRegex(@"^(con|prn|aux|nul|com\d|lpt\d)$", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceName();
}
