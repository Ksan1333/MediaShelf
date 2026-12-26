using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// コミケの企業ブース（2026-12-27 ユーザー希望）。コミケラボの一覧にはないので、お役立ち情報に保存した「企業ブース一覧」のページから、
/// 名前・ブース番号・ホール・X・関連作品を読み、サークルと同じ形にして一覧に足す。企業ブースは毎日開いているので、開催日ごとに 1 つずつ作る
/// （行く日ごとに、印・買うもの・「回った」を付けられる）。場所の座標はないので、地図には出さない。
/// </summary>
public static partial class ComikeCompanies
{
    /// <summary>サークルの番号（コミケラボ）と重ならない所から。</summary>
    const long First = 9_000_000_000, PerDay = 100_000_000;

    /// <summary>お役立ち情報の、この回の企業ブースのページの名前。</summary>
    public static string Slug(string eventId) => $"{eventId.ToLowerInvariant()}-corporate-booth-list";

    public static bool IsCompany(ComikeCircle circle) => circle.Hall == Comike.Company.Key;

    public static IReadOnlyList<ComikeCircle> Read(GuidePage page, int days)
    {
        var found = new List<ComikeCircle>();
        foreach (var card in Cards(page.Blocks))
        {
            var blocks = card.Blocks ?? [];
            if (card.Ids?.FirstOrDefault(i => i.Contains("-booth-", StringComparison.Ordinal)) is not { } id
                || blocks.FirstOrDefault(b => b.Kind == GuideKinds.Heading)?.Text.Trim() is not { Length: > 0 } name
                || blocks.Where(b => b.Kind == GuideKinds.Text).Select(b => Booth().Match(b.Text.Trim())).FirstOrDefault(m => m.Success) is not { } booth)
                continue;
            var works = blocks.Select(b => b.Text.Trim()).FirstOrDefault(t => t.StartsWith(RelatedWorks, StringComparison.Ordinal));
            var x = Runs(blocks).Where(r => r.Text.Contains("公式X", StringComparison.Ordinal)).Select(r => Handle().Match(r.Url ?? "")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
            found.Add(new(Number(id), 1, Comike.Company.Key, $"企業{booth.Groups[2].Value}", name, "", $"企業（{booth.Groups[1].Value}）")
            {
                X = x,
                Url = $"{page.Url}#{id}",
                Originals = works is null ? [] : [.. works[RelatedWorks.Length..].TrimStart('：', ':').Split('／', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
            });
        }
        return [.. Enumerable.Range(1, days).SelectMany(day => found.DistinctBy(c => c.Id).Select(c => c with { Day = day, Id = First + day * PerDay + c.Id }))];
    }

    const string RelatedWorks = "関連作品";

    static IEnumerable<GuideBlock> Cards(IEnumerable<GuideBlock> blocks) =>
        blocks.SelectMany(b => b.Kind == GuideKinds.Card ? [b] : Cards(b.Blocks ?? []));

    static IEnumerable<GuideRun> Runs(IEnumerable<GuideBlock> blocks) => blocks.SelectMany(b => (b.Runs ?? []).Concat(Runs(b.Blocks ?? [])));

    /// <summary>ページの中の名前から決まる番号（ページを読み直しても変わらない）。</summary>
    static long Number(string id)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(id))
            hash = (hash ^ b) * 16777619u;
        return hash % PerDay;
    }

    /// <summary>「西3・4ホール・1223番」。</summary>
    [GeneratedRegex(@"^(\S{1,20}ホール)・(\d{1,4})番$")]
    private static partial Regex Booth();

    [GeneratedRegex(@"^https?://(?:www\.)?(?:x|twitter)\.com/([A-Za-z0-9_]{1,15})(?![A-Za-z0-9_])", RegexOptions.IgnoreCase)]
    private static partial Regex Handle();
}
