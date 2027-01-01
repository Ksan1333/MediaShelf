using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>サイト（DLsite か hitomi.la）で調べて分かった、作品の情報。</summary>
/// <param name="Title">題名（手元の名前のままにするなら null）。</param>
/// <param name="Date">発売日（yyyy-MM-dd）。</param>
/// <param name="Cover">保存した表紙（絶対パス）。</param>
public sealed record SiteNaming(string? Title, string? Circle, string? Date, AgeRating? Age, string? Cover, IReadOnlyList<string> Tags)
{
    /// <summary>作家（本だけ。作家が分からなければサークル）。null なら、サークルを作者にする（音声作品）。</summary>
    public IReadOnlyList<string>? Authors { get; init; }

    public IReadOnlyList<string> People => Authors ?? (Circle is { Length: > 0 } circle ? [circle] : []);

    /// <summary>作者と別に覚えるサークル（本だけ）。</summary>
    public IReadOnlyList<string> Circles => Authors is not null && Circle is { Length: > 0 } circle ? [circle] : [];
}

// ---- 音声作品・本・品番のある動画の情報（調べるのは Collect/DlsiteInfoWatcher と BookInfoWatcher。動画は ShellViewModel.VideoInfo） ----
public sealed partial class LibraryService
{
    /// <summary>作者と発売日の値が、DLsite で調べた結果から来た印。</summary>
    public const string SitePattern = "dlsite";

    /// <summary>音声作品・本・動画の場所に、調べた情報があれば返す（アプリが入れる。なければ重ねない）。</summary>
    public Func<string, WorkUnit, MediaKind, SiteNaming?>? SiteNames { get; set; }

    /// <summary>作品の名前を変えた（変える前の場所・あとの場所）。</summary>
    public Action<string, string, WorkUnit, MediaKind>? SiteRenamed { get; set; }

    private static bool TakesSiteInfo(MediaKind kind, WorkUnit unit) => kind is MediaKind.Audio or MediaKind.Video && unit != WorkUnit.Group || DlsiteBookShelf.IsBook(kind, unit);

    private SiteNaming? SiteNamingOf(string path, WorkUnit unit, MediaKind kind) => TakesSiteInfo(kind, unit) ? SiteNames?.Invoke(path, unit, kind) : null;

    private static WorkCandidate WithSiteInfo(WorkCandidate work, SiteNaming found)
    {
        var (thumb, mode) = CoverFor(work.ThumbnailPath, work.ThumbnailMode, found);
        return work with { Title = found.Title ?? work.Title, Facts = WithSiteFacts(work.Facts, found), ThumbnailPath = thumb, ThumbnailMode = mode };
    }

    /// <summary>名前から読めた作者・日付があれば、そちらを使う。</summary>
    private static IReadOnlyList<NameFact> WithSiteFacts(IReadOnlyList<NameFact> facts, SiteNaming found)
    {
        var list = facts.ToList();
        void Add(string field, IEnumerable<string> values)
        {
            if (!facts.Any(f => f.Field == field))
                list.AddRange(values.Select(v => new NameFact(field, v, SitePattern)));
        }
        Add(NameFields.Author, found.People);
        Add(NameFields.Circle, found.Circles);
        Add(NameFields.Date, found.Date is { } date ? [date] : []);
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
    /// もう取り込んである音声作品と本に、調べた題名・サークル・発売日・年齢区分・表紙・タグを入れる。手で直した値と、手で外したタグはそのまま。
    /// 「どれでもない」にした作品は、名前から作った題名に戻す（タグは残す）。変わった作品の ID を返す。
    /// </summary>
    public IReadOnlyList<string> ApplySiteInfo(IReadOnlyList<WorkSummary> works)
    {
        works = WithoutCovers(works);
        var parser = CreateNameParser();
        var values = new List<FoundInfo>();
        var tags = new Dictionary<string, IReadOnlyList<string>>();
        var renamed = new List<(string WorkId, string Title, IReadOnlyList<string> Authors)>();
        foreach (var work in works.Where(w => TakesSiteInfo(w.Kind, w.Unit)))
        {
            var found = SiteNamingOf(work.SourcePath, work.Unit, work.Kind);
            var had = work.SiteAgeRating is not null || work.ThumbnailPath is { } path && Path.IsPathRooted(path) || work.Facts.Any(f => f.Pattern == SitePattern);
            if (found is null && !had)
                continue;
            var parsed = parser.Parse(work.SourcePath, work.Unit);
            var (thumb, mode) = CoverFor(work.ThumbnailPath, work.ThumbnailMode, found);
            var title = found?.Title ?? WithSeriesName(parsed.Title, parsed.Facts, work.Kind).Title;
            if (found?.Title is not null && work.Facts.Any(f => f.Pattern == SeriesPattern))
                renamed.Add((work.Id, title, [])); // 「漫画の題名と作者」で入れた作者より、売り場の作者を使う
            // 本は、フォルダーや AI の区分より低い区分にはしない（R18 のフォルダーの本が、全年齢として出ないように）
            var age = work.Kind != MediaKind.Audio && found?.Age < (work.AiAgeRating ?? work.Policy.AgeRating) ? null : found?.Age;
            values.Add(new(work.Id, title, found?.People ?? [], new(found?.Date, age, thumb, mode) { Circles = found?.Circles ?? [] }));
            if (found is { Tags.Count: > 0 })
                tags[work.Id] = found.Tags;
        }
        store.SetSeriesNames(renamed, SeriesPattern);
        var changed = store.SetFound(values, SitePattern);
        if (tags.Count == 0 || store.ApplyAutoTags(tags) == 0)
            return changed;
        var now = works.ToDictionary(w => w.Id, w => w.Tags);
        return [.. changed.Union(tags.Where(t => t.Value.Except(now[t.Key], StringComparer.OrdinalIgnoreCase).Any()).Select(t => t.Key))];
    }
}
