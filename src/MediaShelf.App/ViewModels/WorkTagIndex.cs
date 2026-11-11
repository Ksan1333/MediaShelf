using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 作品の一覧から数えたタグ（v1.14.1）: 絞り込みのタグの一覧（名前と件数）と、タグのカードの絵にする最初の作品。
/// 24 万件・タグ 47 万個では数えるのに 1 秒近くかかるので、全部を読み直すときは裏のスレッドで作っておく。
/// </summary>
public sealed class WorkTagIndex
{
    private WorkTagIndex(IReadOnlyList<WorkSummary> works, IReadOnlyList<(string Name, int Count)> counts, Dictionary<string, WorkSummary> covers)
    {
        Works = works;
        Counts = counts;
        Covers = covers;
    }

    /// <summary>数えた作品の一覧（同じ一覧のときだけ使う）。</summary>
    public IReadOnlyList<WorkSummary> Works { get; }

    /// <summary>タグ（最初に出てきた書き方）と件数。件数の多い順、同じなら名前順。</summary>
    public IReadOnlyList<(string Name, int Count)> Counts { get; }

    /// <summary>タグのキー → そのタグが付いた最初の作品（一覧の並び）。</summary>
    public IReadOnlyDictionary<string, WorkSummary> Covers { get; }

    public static WorkTagIndex Build(IReadOnlyList<WorkSummary> works)
    {
        var covers = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        var counts = new Dictionary<string, (string Name, int Count)>(StringComparer.Ordinal);
        // タグの書き方は 1 万種ほどしかないので、キーは書き方ごとに 1 度だけ作る（230 万件で 2.7 秒かかっていた。2026-11-12）
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var work in works)
        {
            foreach (var tag in work.Tags)
            {
                if (!keys.TryGetValue(tag, out var key))
                    keys[tag] = key = TagNames.Key(tag);
                if (covers.TryAdd(key, work))
                    counts[key] = (tag, 1);
                else
                    counts[key] = (counts[key].Name, counts[key].Count + 1);
            }
        }
        var ordered = counts.Values
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Name, StringComparer.CurrentCulture)
            .ToList();
        return new WorkTagIndex(works, ordered, covers);
    }
}
