using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Organizing;

/// <summary>おすすめの選び方（docs/design/features/recommend.md）。渡された作品の中から選ぶだけで、ファイルも DB も触らない。</summary>
public static class Recommender
{
    /// <summary>「久しぶりに」に出す、開いていない日数。</summary>
    public const int RarelyDays = 90;

    /// <summary>1 日分として覚える数（出すときに、絞り込みや「これを出さない」で減るぶん多めに選ぶ）。</summary>
    public const int PickLimit = 60;

    private const int SeedCount = 5;

    /// <summary>続きを読む・見る: 続きからの位置があり、最後まで行っていないもの。最後に開いた順。</summary>
    public static List<(WorkSummary Work, OpenedWork Opened)> Continue(IReadOnlyDictionary<string, WorkSummary> works, IEnumerable<OpenedWork> opened) =>
        [.. opened.Where(o => !o.Finished && (o.Page > 0 || o.PositionMs >= 5000) && works.ContainsKey(o.WorkId))
            .OrderByDescending(o => o.OpenedUtc).Select(o => (works[o.WorkId], o))];

    /// <summary>久しぶりに: お気に入りか★4 以上で、90 日以上開いていないもの。日ごとに違う順（同じ日は同じ順）。シリーズは 1 つだけ。</summary>
    public static List<string> Rarely(IEnumerable<WorkSummary> works, IReadOnlyDictionary<string, OpenedWork> opened, Func<WorkSummary, string> seriesOf, DateOnly day, DateTime nowUtc)
    {
        var before = nowUtc.AddDays(-RarelyDays);
        return [.. works.Where(w => (w.IsFavorite || w.Rating >= 4) && (opened.TryGetValue(w.Id, out var o) ? o.OpenedUtc : w.CreatedAt) <= before)
            .OrderBy(w => DayOrder(day, w.Id)).DistinctBy(seriesOf).Take(PickLimit).Select(w => w.Id)];
    }

    /// <summary>
    /// 似ている作品（works の中で）: 最近開いた 5 つの作品に、作者かタグが近いもの。5 つから順に 1 つずつ取る。シリーズは 1 つだけ、開いたばかりのものは出さない。
    /// 画像は数が多く、ほかの種類を押しのけるので、開いたのが画像のときだけ選ぶ。
    /// </summary>
    public static List<string> Similar(IReadOnlyDictionary<string, WorkSummary> works, IReadOnlyDictionary<string, OpenedWork> opened, Func<WorkSummary, string> seriesOf, DateTime nowUtc)
    {
        var seeds = new List<WorkSummary>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in opened.Values.OrderByDescending(o => o.OpenedUtc))
        {
            if (seeds.Count == SeedCount)
                break;
            if (works.TryGetValue(o.WorkId, out var work) && taken.Add(seriesOf(work)))
                seeds.Add(work);
        }
        if (seeds.Count == 0)
            return [];
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in works.Values.SelectMany(TagKeys))
            counts[key] = counts.GetValueOrDefault(key) + 1;
        double Weight(string key) => Math.Log((works.Count + 1.0) / counts.GetValueOrDefault(key, 1));
        var recently = nowUtc.AddDays(-RarelyDays);
        var near = seeds.Select(s => (Work: s, Author: AuthorOf(s), Tags: TagKeys(s).ToHashSet(StringComparer.Ordinal), Found: new List<(double Score, WorkSummary Work)>())).ToList();
        foreach (var work in works.Values)
        {
            if (opened.TryGetValue(work.Id, out var o) && o.OpenedUtc > recently)
                continue;
            List<string>? tags = null;
            foreach (var seed in near)
            {
                if ((work.Kind == MediaKind.Image) != (seed.Work.Kind == MediaKind.Image))
                    continue;
                var score = seed.Author is { } author && AuthorOf(work) == author ? 0.5 : 0;
                if (seed.Tags.Count > 0 && work.Tags.Count > 0)
                {
                    tags ??= [.. TagKeys(work).Distinct()];
                    var shared = tags.Where(seed.Tags.Contains).Sum(Weight);
                    if (shared > 0)
                        score += shared / Math.Sqrt(tags.Sum(Weight) * seed.Tags.Sum(Weight));
                }
                if (score >= 0.2)
                    seed.Found.Add((score, work));
            }
        }
        var lists = near.Select(n => n.Found.OrderByDescending(f => f.Score).ThenBy(f => f.Work.Id, StringComparer.Ordinal).Select(f => f.Work).Take(PickLimit).ToList()).ToList();
        var picked = new List<string>();
        for (var i = 0; i < PickLimit && picked.Count < PickLimit; i++)
            picked.AddRange(lists.Where(l => i < l.Count).Select(l => l[i]).Where(w => taken.Add(seriesOf(w))).Select(w => w.Id));
        return picked;
    }

    /// <summary>作品が、条件で作ったコレクションの条件に合うか（鍵付きのコレクションの作品を出さないため）。</summary>
    /// <remarks>何十万件にも当てるので、安い条件から先に見て、タグの表記のそろえ方は一度だけ求める。</remarks>
    public static Func<WorkSummary, bool> Matcher(CollectionRule rule, Func<string, WorkSummary, bool> isInMedia)
    {
        var tags = rule.Tags.Select(TagNames.Key).Distinct(StringComparer.Ordinal).ToList();
        var authors = rule.Authors.Select(AuthorFolders.Key).ToHashSet(StringComparer.Ordinal);
        var ages = rule.AgeRatings is { Count: > 0 } names ? Enum.GetValues<AgeRating>().Where(a => names.Contains(a.ToString(), StringComparer.OrdinalIgnoreCase)).ToHashSet() : null;
        var keys = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        bool HasTag(WorkSummary work, string key) => work.Tags.Any(t => keys.GetOrAdd(t, TagNames.Key) == key);
        bool IsBy(string? name) => name is { Length: > 0 } && authors.Contains(AuthorFolders.Key(name));
        bool InPeriod(WorkSummary work) => WorkDates.Of(work) is var day && day >= (rule.From ?? DateOnly.MinValue) && day <= (rule.To ?? DateOnly.MaxValue);
        return work => work.Rating >= rule.MinRating
            && (ages is null || ages.Contains(work.EffectiveAgeRating))
            && tags.TrueForAll(key => HasTag(work, key))
            && (authors.Count == 0 || AuthorTags.In(work.Tags).Any(IsBy) || IsBy(AuthorFolders.Find(work.SourcePath)?.Name) || IsBy(work.FirstFact(NameFields.Author)) || IsBy(work.FirstFact(NameFields.Circle)))
            && (rule is { From: null, To: null } || InPeriod(work))
            && (rule.MediaIds.Count == 0 || rule.MediaIds.Any(id => isInMedia(id, work)));
    }

    private static string? AuthorOf(WorkSummary work) => AuthorTags.NamesOf(work) is [var name, ..] ? TagNames.Key(name) : null;

    /// <summary>近さを見るタグ（作者は AuthorOf で見るので、作者のタグは入れない）。</summary>
    private static IEnumerable<string> TagKeys(WorkSummary work) => work.Tags.Where(t => AuthorTags.NameOf(t) is null).Select(TagNames.Key);

    private static long DayOrder(DateOnly day, string id) => BitConverter.ToInt64(SHA256.HashData(Encoding.UTF8.GetBytes($"{day:yyyyMMdd}/{id}")));
}
