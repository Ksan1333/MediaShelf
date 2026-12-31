using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.Collect;

/// <summary>DLsite で調べてよい本（同人誌・CG 集）1 冊。Id と Title の、ある方だけを外へ送る。</summary>
/// <param name="Id">作品番号（分かっていれば。このときは題名で探さない）。</param>
/// <param name="Title">探す題名。題名を送ってはいけない本と、名前から題名が読めない本は null。</param>
/// <param name="People">サークルと作者（名前・読み取った値・作者のフォルダー）。</param>
/// <param name="Floor">探す売り場（home か maniax）。Title が null なら null。</param>
internal sealed record DlsiteBookSubject(WorkSummary Work, string? Id, string? Title, IReadOnlyList<string> People, string? Floor);

/// <summary>
/// 手元の作品から、名前を DLsite へ送ってよい本を選ぶ（docs/design/features/doujin-info.md）。外へ送るものはここだけで決める。
/// </summary>
internal static class DlsiteBookShelf
{
    /// <summary>本か：漫画と、画像のフォルダーで 1 作品にしたもの。1 枚ずつの画像と、何枚かの束は入れない。</summary>
    public static bool IsBook(WorkSummary work) => work.Unit != WorkUnit.Group && (work.Kind == MediaKind.Manga || work is { Kind: MediaKind.Image, Unit: WorkUnit.Folder });

    /// <summary>
    /// 調べてよい本。番号の分かる本はどのメディアでも、題名で探すのは picked のメディアの本だけ。鍵付き・隠したメディア・つながっていないドライブ・
    /// 巻をまとめた作品と、「漫画の題名と作者」で調べている巻のある漫画は入れない。
    /// </summary>
    /// <param name="picked">持ち主が選んだメディアの Id。</param>
    /// <param name="locked">鍵付きのコレクションの作品か（鍵を開けている間も true になるもの：<c>LockedWorks(evenOpened: true)</c>）。</param>
    /// <param name="adult">成人向けの売り場も見てよいか（「R-18 の店・品も見る」と R18 の表示の両方がオン）。</param>
    /// <param name="savedId">「集める」で保存した記録の作品番号。</param>
    public static IEnumerable<DlsiteBookSubject> SubjectsOf(IEnumerable<WorkSummary> works, IReadOnlyList<MediaDefinition> media, IReadOnlySet<string> picked,
        Func<WorkSummary, bool> locked, bool adult, Func<WorkSummary, string?>? savedId = null)
    {
        var matchers = media.Select(m => new MediaMatcher(m)).ToList();
        var isSeries = SeriesInfoWatcher.Covers(matchers);
        foreach (var work in works)
        {
            if (!IsBook(work) || work.Availability != Availability.Online || locked(work) || LibraryService.IsVolumeFolder(work))
                continue;
            var shelves = matchers.Where(m => m.Contains(work)).ToList();
            if (shelves.Count > 0 && shelves.All(m => m.Media.Hidden) || isSeries(work) && SeriesGrouper.Parse(work.Title).Number is not null)
                continue;
            var name = NameOf(work);
            var id = DlsiteLookup.IdIn(name) ?? savedId?.Invoke(work);
            var isPicked = shelves.Any(m => !m.Media.Hidden && picked.Contains(m.Media.Id));
            if (id is null && !isPicked)
                continue;
            var book = BookNames.Read(name);
            var floor = isPicked && book.Title is not null ? DlsiteBooks.FloorOf(ToAge(work.EffectiveAgeRating), adult) : null;
            if (id is not null || floor is not null)
                yield return new(work, id, floor is null ? null : book.Title, PeopleOf(work, book), floor);
        }
    }

    /// <summary>題名の入っている名前（「題名\画像」なら「題名」）。</summary>
    private static string NameOf(WorkSummary work)
    {
        var name = work.Unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(work.SourcePath) : Path.GetFileName(work.SourcePath);
        for (var at = work.SourcePath; DlsiteLookup.IsPartName(name) && Path.GetDirectoryName(at) is { Length: > 0 } parent; at = parent)
            name = Path.GetFileName(parent);
        return name;
    }

    private static List<string> PeopleOf(WorkSummary work, BookName book) =>
    [
        .. book.People
            .Concat(work.Facts.Where(f => f.Field is NameFields.Author or NameFields.Circle && f.Pattern != LibraryService.SitePattern).Select(f => f.Value))
            .Append(AuthorFolders.Find(work.SourcePath)?.Name ?? "")
            .Where(p => p.Length > 0).DistinctBy(CreatorSiteSearch.Key),
    ];

    private static BookAge ToAge(AgeRating rating) => rating switch { AgeRating.General => BookAge.General, AgeRating.R15 or AgeRating.R18 => BookAge.Adult, _ => BookAge.Unknown };
}
