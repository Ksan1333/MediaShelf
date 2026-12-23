using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>売り場（DLsite）で調べて分かった、作品の情報。</summary>
/// <param name="Date">発売日（yyyy-MM-dd）。</param>
/// <param name="Cover">保存した表紙（絶対パス）。</param>
public sealed record SiteNaming(string Title, string? Circle, string? Date, AgeRating? Age, string? Cover, IReadOnlyList<string> Tags);

// ---- 音声作品の情報（調べるのは Collect/DlsiteInfoWatcher） ----
public sealed partial class LibraryService
{
    /// <summary>作者と発売日の値が、DLsite で調べた結果から来た印。</summary>
    public const string SitePattern = "dlsite";

    /// <summary>音声作品の場所に、調べた情報があれば返す（アプリが入れる。なければ重ねない）。</summary>
    public Func<string, WorkUnit, SiteNaming?>? SiteNames { get; set; }

    /// <summary>作品の名前を変えた（変える前の場所・あとの場所）。</summary>
    public Action<string, string, WorkUnit>? SiteRenamed { get; set; }

    private WorkCandidate WithSiteInfo(WorkCandidate work)
    {
        if (work.Kind != MediaKind.Audio || work.Unit == WorkUnit.Group || SiteNames?.Invoke(work.SourcePath, work.Unit) is not { } found)
            return work;
        var (thumb, mode) = CoverFor(work.ThumbnailPath, work.ThumbnailMode, found);
        return work with { Title = found.Title, Facts = WithSiteFacts(work.Facts, found), ThumbnailPath = thumb, ThumbnailMode = mode };
    }

    /// <summary>名前から読めた作者・日付があれば、そちらを使う。</summary>
    private static IReadOnlyList<NameFact> WithSiteFacts(IReadOnlyList<NameFact> facts, SiteNaming found)
    {
        var list = facts.ToList();
        if (found.Circle is { Length: > 0 } circle && !facts.Any(f => f.Field == NameFields.Author))
            list.Add(new(NameFields.Author, circle, SitePattern));
        if (found.Date is { } date && !facts.Any(f => f.Field == NameFields.Date))
            list.Add(new(NameFields.Date, date, SitePattern));
        return list;
    }

    /// <summary>中に絵のない作品にだけ、保存した表紙を使う（表紙は、曲にも絵がないと確かめたものだけ保存してある）。</summary>
    private static (string? Path, ThumbnailMode Mode) CoverFor(string? path, ThumbnailMode mode, SiteNaming? found)
    {
        var isOurs = path is not null && Path.IsPathRooted(path);
        if (mode is not (ThumbnailMode.None or ThumbnailMode.Shell) && !isOurs)
            return (path, mode);
        return found?.Cover is { } cover ? (cover, ThumbnailMode.Image) : isOurs ? (null, ThumbnailMode.None) : (path, mode);
    }

    /// <summary>
    /// もう取り込んである音声作品に、調べた題名・サークル・発売日・年齢区分・表紙・タグを入れる。手で直した値と、手で外したタグはそのまま。
    /// 「どれでもない」にした作品は、名前から作った題名に戻す（タグは残す）。変わった作品の ID を返す。
    /// </summary>
    public IReadOnlyList<string> ApplySiteInfo(IReadOnlyList<WorkSummary> works)
    {
        var parser = CreateNameParser();
        var values = new List<FoundInfo>();
        var tags = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var work in works.Where(w => w.Kind == MediaKind.Audio && w.Unit != WorkUnit.Group))
        {
            var found = SiteNames?.Invoke(work.SourcePath, work.Unit);
            var had = work.SiteAgeRating is not null || work.ThumbnailPath is { } path && Path.IsPathRooted(path) || work.Facts.Any(f => f.Pattern == SitePattern);
            if (found is null && !had)
                continue;
            var parsed = parser.Parse(work.SourcePath, work.Unit);
            var (thumb, mode) = CoverFor(work.ThumbnailPath, work.ThumbnailMode, found);
            values.Add(new(work.Id, found?.Title ?? parsed.Title, found?.Circle is { Length: > 0 } circle ? [circle] : [], new(found?.Date, found?.Age, thumb, mode)));
            if (found is { Tags.Count: > 0 })
                tags[work.Id] = found.Tags;
        }
        var changed = store.SetFound(values, SitePattern);
        if (tags.Count == 0 || store.ApplyAutoTags(tags) == 0)
            return changed;
        var now = works.ToDictionary(w => w.Id, w => w.Tags);
        return [.. changed.Union(tags.Where(t => t.Value.Except(now[t.Key], StringComparer.OrdinalIgnoreCase).Any()).Select(t => t.Key))];
    }
}
