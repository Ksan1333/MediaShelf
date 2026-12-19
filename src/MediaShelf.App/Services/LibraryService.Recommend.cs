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
    /// <summary>毎日 1 回だけ選ぶ段。</summary>
    public const string RarelyShelf = "rarely";
    public const string SimilarShelf = "similar";

    // ページ数・長さは、同じファイルなら 1 度だけ読む
    private readonly ConcurrentDictionary<(string Path, long Size), (int? Pages, TimeSpan? Length)> _lengths = new();

    public IReadOnlyDictionary<string, OpenedWork> GetOpened() => store.GetOpened();

    public IReadOnlySet<string> GetHiddenRecommendations() => store.GetHiddenRecommendations();

    public void HideRecommendations(IReadOnlyCollection<string> workIds, bool hide) => store.HideRecommendations(workIds, hide);

    /// <summary>鍵付きのコレクションに入っている作品か（どの段にも出さない）。</summary>
    public Func<WorkSummary, bool> LockedWorks(Func<string, WorkSummary, bool> isInMedia)
    {
        var (works, rules) = store.GetLocked();
        return work => works.Contains(work.Id) || rules.Any(r => Recommender.Matches(r, work, isInMedia));
    }

    /// <summary>その日の並び。まだ決めていなければ、今の作品から決めて覚える。</summary>
    public IReadOnlyDictionary<string, List<string>> RecommendDay(DateOnly day, IReadOnlyDictionary<string, WorkSummary> works,
        IReadOnlyDictionary<string, OpenedWork> opened, Func<WorkSummary, string> seriesOf)
    {
        if (store.GetRecommendDay(day) is { } known)
            return known;
        var now = UtcNow();
        var shelves = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            [RarelyShelf] = Recommender.Rarely(works.Values, opened, seriesOf, day, now),
            [SimilarShelf] = Recommender.Similar(works, opened, seriesOf, now),
        };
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
