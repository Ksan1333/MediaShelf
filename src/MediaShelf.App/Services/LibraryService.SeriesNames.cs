using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

/// <summary>調べて分かった、作品の題名と作者。</summary>
public sealed record SeriesNaming(string Title, IReadOnlyList<string> Authors);

// ---- 漫画の題名と作者（2026-12-19。調べるのは Collect/SeriesInfoWatcher） ----
public sealed partial class LibraryService
{
    /// <summary>作者の値が、調べた結果から来た印（名前の読み取りの番号 P1〜P22 と同じ所に入れる）。</summary>
    public const string SeriesPattern = "series";

    /// <summary>名前から作った題名に、調べた題名と作者があれば返す（アプリが入れる。なければ重ねない）。</summary>
    public Func<string, SeriesNaming?>? SeriesNames { get; set; }

    private IReadOnlyList<WorkCandidate> WithSeriesNames(IReadOnlyList<WorkCandidate> works) =>
        SeriesNames is null && SiteNames is null ? works : [.. works.Select(w =>
        {
            var site = SiteNamingOf(w.SourcePath, w.Unit, w.Kind);
            if (site?.Title is not null)
                return WithSiteInfo(w, site); // 売り場の題名があれば、「漫画の題名と作者」は重ねない
            var (title, facts) = WithSeriesName(w.Title, w.Facts, w.Kind);
            var work = w with { Title = title, Facts = facts };
            return site is null ? work : WithSiteInfo(work, site);
        })];

    private (string Title, IReadOnlyList<NameFact> Facts) WithSeriesName(string title, IReadOnlyList<NameFact> facts, MediaKind kind)
    {
        if (kind != MediaKind.Manga || SeriesNames?.Invoke(title) is not { } naming)
            return (title, facts);
        return (naming.Title, facts.Any(f => f.Field == NameFields.Author) ? facts : [.. facts, .. naming.Authors.Select(a => new NameFact(NameFields.Author, a, SeriesPattern))]);
    }

    /// <summary>名前か場所を変えた作品の題名と値。書庫の中から読んだ題名（番号だけの名前の音声）は、名前からは作れないので今のものを使う。</summary>
    private ParsedName ReadName(NameParser parser, WorkSummary work, string path)
    {
        var parsed = ReadName(parser, path, work.Unit, work.Kind, work.SourcePath);
        return work is { Kind: MediaKind.Audio, Unit: WorkUnit.File } && WorkDetector.IsBareIdArchive(path) && WorkDetector.IsBareIdArchive(work.SourcePath)
            && SiteNamingOf(path, work.Unit, work.Kind) is null
                ? new(work.Title, parsed.Facts) : parsed;
    }

    /// <summary>作品の名前を読み、調べた題名と作者があれば重ねる。</summary>
    /// <param name="from">名前を変えたときの、変える前の場所（調べた情報を引き継ぐ）。</param>
    private ParsedName ReadName(NameParser parser, string path, WorkUnit unit, MediaKind kind, string? from = null)
    {
        var parsed = parser.Parse(path, unit);
        if (from is not null && TakesSiteInfo(kind, unit))
            SiteRenamed?.Invoke(from, path, unit, kind);
        var site = SiteNamingOf(path, unit, kind);
        var (title, facts) = site?.Title is { } found ? (found, parsed.Facts) : WithSeriesName(parsed.Title, parsed.Facts, kind);
        return new(title, site is null ? facts : WithSiteFacts(facts, site));
    }

    /// <summary>名前から作った題名（調べた題名を重ねる前。走査で付くものと同じ）。</summary>
    public string NameTitleOf(WorkSummary work) => CreateNameParser().Parse(work.SourcePath, work.Unit).Title;

    /// <summary>
    /// もう取り込んである漫画の題名と作者を、名前から読み直して、調べた結果を重ねる（手で直した題名と作者・名前から読めた作者は変えない。
    /// 「元の名前のまま」にしたシリーズは、名前から作った題名に戻る）。変わった作品の ID を返す。
    /// </summary>
    public IReadOnlyList<string> ApplySeriesNames(IReadOnlyList<WorkSummary> works)
    {
        var parser = CreateNameParser();
        return store.SetSeriesNames([.. works.Where(w => w.Kind == MediaKind.Manga && w.Unit != WorkUnit.Group).Select(w =>
        {
            var read = ReadName(parser, w.SourcePath, w.Unit, w.Kind);
            return (w.Id, read.Title, (IReadOnlyList<string>)[.. read.Facts.Where(f => f.Pattern == SeriesPattern).Select(f => f.Value)]);
        })], SeriesPattern);
    }
}
