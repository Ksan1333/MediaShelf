using System.Collections.Concurrent;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.App.Services;

/// <summary>おすすめ（docs/design/features/recommend.md）。選び方は <see cref="Recommender"/>。</summary>
public sealed partial class LibraryService
{
    /// <summary>毎日 1 回だけ選ぶもの。メディアごとに選び、「rarely/メディアの Id」の名前で覚える（2026-12-23）。</summary>
    public const string RarelyShelf = "rarely";
    public const string SimilarShelf = "similar";

    // ページ数・長さは、同じファイルなら 1 度だけ読む
    private readonly ConcurrentDictionary<(string Path, long Size), (int? Pages, TimeSpan? Length)> _lengths = new();

    public IReadOnlyDictionary<string, OpenedWork> GetOpened() => store.GetOpened();

    public IReadOnlySet<string> GetHiddenRecommendations() => store.GetHiddenRecommendations();

    public void HideRecommendations(IReadOnlyCollection<string> workIds, bool hide) => store.HideRecommendations(workIds, hide);

    /// <summary>その日の並び。まだ決めていなければ、今の作品から決めて覚える。</summary>
    /// <param name="media">メディアの Id と、その中の作品。</param>
    public IReadOnlyDictionary<string, List<string>> RecommendDay(DateOnly day, IReadOnlyList<(string Id, IReadOnlyDictionary<string, WorkSummary> Works)> media,
        IReadOnlyDictionary<string, OpenedWork> opened, Func<WorkSummary, string> seriesOf)
    {
        // 「/」のない名前は、メディアに分ける前の版が選んだもの
        if (store.GetRecommendDay(day) is { } known && known.Keys.All(k => k.Contains('/', StringComparison.Ordinal)))
            return known;
        var now = UtcNow();
        var shelves = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (id, works) in media)
        {
            shelves[$"{RarelyShelf}/{id}"] = Recommender.Rarely(works.Values, opened, seriesOf, day, now);
            shelves[$"{SimilarShelf}/{id}"] = Recommender.Similar(works, opened, seriesOf, now);
        }
        store.SaveRecommendDay(day, shelves);
        return shelves;
    }

    /// <summary>作品のページ数と長さ（分からなければ null）。ファイルの見出しを読むので、裏で呼ぶ。</summary>
    public (int? Pages, TimeSpan? Length) LengthOf(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (FullPathOf(work, roots) is not { } path)
            return default;
        if (_lengths.TryGetValue((path, work.SizeBytes), out var known))
            return known;
        int? pages = null;
        TimeSpan? length = null;
        if (work.Kind is MediaKind.Video or MediaKind.Audio)
            length = work.Unit == WorkUnit.File ? MediaLength.OfVideo(path) : null;
        else if (work.Unit == WorkUnit.File)
            pages = MediaLength.PagesOf(path);
        else if (!VolumeBundles.IsVolumeFolder(path)) // 巻をまとめたフォルダーは、全部の巻を開かないと数えられない
            pages = store.GetWorkAssets(work.Id).Count(a => FileClassifier.Classify(a.RelativePath) == FileCategory.Image) is > 0 and var count ? count : null;
        _lengths[(path, work.SizeBytes)] = (pages, length);
        return (pages, length);
    }
}
