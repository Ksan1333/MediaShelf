using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>公式の地図 1 枚（ホールごとの PDF）。</summary>
public sealed record ComikeMapSource(ComikeHall Hall, string Url);

/// <summary>コミケの公式サイトの「サークルスペース地図」（2027-01-01 ユーザー希望）。誰でも見られるページで、robots.txt も断っていない。</summary>
public sealed partial class EventFinder
{
    /// <summary>開催の 40 日前から、1 日に 1 回ページがあるかだけを見る（C109 は 14 日前に出た）。</summary>
    private const int MapDays = 40;

    /// <summary>その回の「サークルスペース地図」のページ。</summary>
    public static string MapPage(string eventId) => $"{ComiketSite}info-a/{eventId.ToUpperInvariant()}/{eventId.ToUpperInvariant()}CtlgMap.html";

    /// <summary>ホールごとの PDF（まだ公開されていなければ空）。</summary>
    /// <exception cref="HttpRequestException">つながらない。</exception>
    public async Task<IReadOnlyList<ComikeMapSource>> FindMapsAsync(string eventId, CancellationToken ct)
    {
        using var http = Client();
        return await FindMapsAsync(http, eventId, ct);
    }

    private async Task<IReadOnlyList<ComikeMapSource>> FindMapsAsync(HttpClient http, string eventId, CancellationToken ct) =>
        await ReadAsync(http, MapPage(eventId), true, ct) is { } page ? MapsIn(page, MapPage(eventId)) : [];

    /// <summary>「C110Map_e123_B4.pdf」へのリンク。公式サイトの中だけを読む。</summary>
    internal static IReadOnlyList<ComikeMapSource> MapsIn(string html, string page) =>
        [.. MapLink().Matches(html).Select(m => (Hall: Comike.HallOfMap(m.Groups[2].Value.ToLowerInvariant()), Url: Uri.TryCreate(new Uri(page), m.Groups[1].Value, out var url) ? url : null))
            .Where(m => m.Hall is not null && m.Url is { Scheme: "https" } url && url.Host == new Uri(ComiketSite).Host)
            .Select(m => new ComikeMapSource(m.Hall!, m.Url!.AbsoluteUri)).DistinctBy(m => m.Hall.Key)];

    /// <summary>PDF を取る（前のページから 2 秒空ける）。</summary>
    public async Task<byte[]> ReadMapAsync(ComikeMapSource source, CancellationToken ct)
    {
        using var http = Client();
        await WaitAsync(ct);
        try { return await http.GetByteArrayAsync(source.Url, ct); }
        finally { _last = DateTimeOffset.Now; }
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        if (_last + _gap - DateTimeOffset.Now is var wait && wait > TimeSpan.Zero) await Task.Delay(wait, ct);
    }

    /// <summary>公式の地図が出ていれば、そのページを覚える（画面で「配置図を作る」を出すため。PDF は、押したときにだけ取る）。</summary>
    private async Task LookForMapAsync(HttpClient http, ComikeFiles files, DateOnly today, CancellationToken ct)
    {
        if (!files.TakesOfficialMap || files.Info is not { MapUrl: null, Days: [var start, ..] } || today < start.AddDays(-MapDays) || files.Info.IsOver(today)) return;
        if ((await FindMapsAsync(http, files.EventId, ct)).Count > 0) files.SaveInfo(files.Info with { MapUrl = MapPage(files.EventId) });
    }

    [GeneratedRegex("""href\s*=\s*["']([^"']*Map_([A-Za-z][0-9]+)_[^"'/]*\.pdf)["']""", RegexOptions.IgnoreCase)]
    private static partial Regex MapLink();
}
