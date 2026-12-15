using System.Globalization;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの巡回（2026-12-16 ユーザー希望「サイト、ダウンロードのUIを刷新できないか？」の作り直し。記録では 29 晩のうち 21 晩が
/// Rule34Video → hitomi.la → Pawchive の順で、見終わるとすぐ次のサイトへ移っていた）。
/// 見終わったサイトをその晩のあいだ覚えておき、次に行くサイトを決める。画面とは切り離してある。
/// </summary>
/// <param name="read">設定を読む（キー → 値）。最初に 1 度だけ読む。</param>
/// <param name="write">設定を書く。</param>
/// <param name="sites">巡回に入れられるサイト（提供元）。</param>
internal sealed class SiteRoute(Func<string, string?> read, Action<string, string?> write, IReadOnlyCollection<string> sites, Func<DateTimeOffset>? now = null)
{
    /// <summary>「見終わった」を覚えておく時間。次の日に開いたら、また最初から巡れるように。</summary>
    public static readonly TimeSpan DoneFor = TimeSpan.FromHours(6);

    static readonly string[] DefaultOrder = [Sources.Rule34Video, Sources.Hitomi, Sources.Pawchive];

    readonly Func<DateTimeOffset> now = now ?? (() => DateTimeOffset.Now);

    readonly List<string> order = [.. (read(SettingKeys.RouteOrder)?.Split(',') ?? DefaultOrder).Where(sites.Contains).Distinct()];

    readonly Dictionary<string, DateTimeOffset> done = ParseDone(read(SettingKeys.RouteDone));

    /// <summary>巡る順（提供元）。設定がなければ Rule34Video → hitomi.la → Pawchive。空にもできる。</summary>
    public IReadOnlyList<string> Order => order;

    /// <summary>巡回に入れられるサイトか（YouTube と「URL から保存」は入れられない）。</summary>
    public bool Accepts(string site) => sites.Contains(site);

    /// <summary>巡回に入れる（いちばん後ろ）・外す。</summary>
    public void Include(string site, bool include)
    {
        order.Remove(site);
        if (include)
            order.Add(site);
        write(SettingKeys.RouteOrder, string.Join(',', order));
    }

    /// <summary>今晩はもう見終わったか。</summary>
    public bool IsDone(string site) => done.TryGetValue(site, out var at) && IsFresh(at);

    private bool IsFresh(DateTimeOffset at) => now() - at < DoneFor && at - now() < TimeSpan.FromMinutes(5);

    public void SetDone(string site, bool finished)
    {
        foreach (var old in done.Where(d => !IsFresh(d.Value)).Select(d => d.Key).ToList())
            done.Remove(old);
        if (finished) done[site] = now();
        else done.Remove(site);
        write(SettingKeys.RouteDone, done.Count == 0 ? null : string.Join(',', done.Select(d => $"{d.Key}={d.Value.ToUnixTimeSeconds()}")));
    }

    private static Dictionary<string, DateTimeOffset> ParseDone(string? saved)
    {
        var done = new Dictionary<string, DateTimeOffset>();
        foreach (var part in (saved ?? "").Split(','))
        {
            if (part.Split('=') is [var site, var at] && long.TryParse(at, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds < 253402300800)
                done[site] = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        return done;
    }

    /// <summary>
    /// このサイトを見終わったら次に行くサイト。null なら、巡り終わり（届いたものを見る）。
    /// まだ見ていないサイトを、今の次から順に探す。全部見終わった晩にもう 1 周するときは、並びの次へ（最後のサイトなら巡り終わり）。
    /// </summary>
    public string? Next(string site)
    {
        var at = order.IndexOf(site);
        if (at < 0)
            return null;
        var rest = Enumerable.Range(1, order.Count - 1).Select(i => order[(at + i) % order.Count]);
        return rest.FirstOrDefault(s => !IsDone(s)) ?? (IsDone(site) && at < order.Count - 1 ? order[at + 1] : null);
    }

    /// <summary>巡り始めるサイト（まだ見ていない最初のもの。全部見終わっていれば最初のサイト。巡回が空なら null）。</summary>
    public string? First => order.Find(s => !IsDone(s)) ?? order.FirstOrDefault();
}
