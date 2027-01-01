using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Bundles;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.Collect;

/// <summary>調べてよい本（同人誌・CG 集）1 冊。DLsite へ送るのは、Id と Title の、ある方だけ。</summary>
/// <param name="Id">作品番号（分かっていれば。このときは題名で探さない）。</param>
/// <param name="Title">探す題名。題名を送ってはいけない本と、名前から題名が読めない本は null。</param>
/// <param name="People">サークルと作者（名前・読み取った値・作者のフォルダー）。</param>
/// <param name="Floor">探す売り場（home か maniax）。Title が null なら null。</param>
/// <param name="Romanized">People のうち、保存したサイトが付けた英字の作者の名前（ファイルの名前にはないもの）。</param>
internal sealed record DlsiteBookSubject(WorkSummary Work, string? Id, string? Title, IReadOnlyList<string> People, string? Floor, IReadOnlyList<string>? Romanized = null)
{
    /// <summary>覚えておくときの鍵（<see cref="DlsiteBookShelf.KeyOf"/>）。</summary>
    public string? Key { get; } = DlsiteBookShelf.KeyOf(Work.SourcePath, Work.Unit);

    /// <summary>画面に出す名前。</summary>
    public string Name { get; } = DlsiteBookShelf.TitleOf(Work);

    /// <summary>題名で見つけた品から、1 つに決める。</summary>
    public DlsiteBookChoice Choose(string title, IEnumerable<DlsiteCandidate> found) =>
        DlsiteBooks.Choose(title, [.. People.Except(Romanized ?? [])], DlsiteBooks.Rank(title, People, found), Romanized);
}

/// <summary>
/// 手元の作品から、名前を DLsite へ送ってよい本を選ぶ（docs/design/features/doujin-info.md）。外へ送るものはここだけで決める。
/// </summary>
internal static class DlsiteBookShelf
{
    /// <summary>本か：漫画と、画像のフォルダーで 1 作品にしたもの。1 枚ずつの画像と、何枚かの束は入れない。</summary>
    public static bool IsBook(WorkSummary work) => IsBook(work.Kind, work.Unit);

    public static bool IsBook(MediaKind kind, WorkUnit unit) => unit != WorkUnit.Group && (kind == MediaKind.Manga || kind == MediaKind.Image && unit == WorkUnit.Folder);

    /// <summary>名前に同人誌の印（即売会・DL 版など）かサークルがある本か。</summary>
    public static bool LooksLikeDoujin(WorkSummary work) => SplitNames.HasDoujinMark(work.Title) || work.FirstFact(NameFields.Circle) is not null;

    /// <summary>
    /// 調べてよい本。番号の分かる本はどのメディアでも、題名で探すのは picked のメディアの本だけ。鍵付き・隠したメディア・つながっていないドライブ・
    /// 巻をまとめた作品と、「漫画の題名と作者」で調べている巻のある漫画は入れない。
    /// </summary>
    /// <param name="picked">持ち主が選んだメディアの Id。</param>
    /// <param name="locked">鍵付きのコレクションの作品か（鍵を開けている間も true になるもの：<c>LockedWorks(evenOpened: true)</c>）。</param>
    /// <param name="adult">成人向けの売り場も見てよいか（「R-18 の店・品も見る」と R18 の表示の両方がオン）。</param>
    /// <param name="savedId">「集める」で保存した記録の作品番号。</param>
    /// <param name="pressed">持ち主が右クリックで押した本（選んでいないメディアの本でもよい）。</param>
    public static IEnumerable<DlsiteBookSubject> SubjectsOf(IEnumerable<WorkSummary> works, IReadOnlyList<MediaDefinition> media, IReadOnlySet<string> picked,
        Func<WorkSummary, bool> locked, bool adult, Func<WorkSummary, string?>? savedId = null, bool pressed = false)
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
            var name = NameOf(work.SourcePath, work.Unit);
            var id = DlsiteLookup.IdIn(name) ?? savedId?.Invoke(work);
            var isPicked = pressed || shelves.Any(m => !m.Media.Hidden && picked.Contains(m.Media.Id));
            if (id is null && !isPicked)
                continue;
            var book = BookNames.Read(name);
            var floor = isPicked && book.Title is not null ? DlsiteBooks.FloorOf(ToAge(work.EffectiveAgeRating), adult) : null;
            if (id is not null || floor is not null)
                yield return new(work, id, floor is null ? null : book.Title, PeopleOf(work, book), floor, RomanizedOf(work, book));
        }
    }

    /// <summary>題名の入っている名前（「題名\画像」なら「題名」）。</summary>
    private static string NameOf(string path, WorkUnit unit)
    {
        var name = unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        for (var at = path; DlsiteLookup.IsPartName(name) && Path.GetDirectoryName(at) is { Length: > 0 } parent; at = parent)
            name = Path.GetFileName(parent);
        return name;
    }

    public static string TitleOf(WorkSummary work) => BookTitleOf(work) ?? NameOf(work.SourcePath, work.Unit);

    /// <summary>名前から読んだ題名（読めなければ null）。</summary>
    public static string? BookTitleOf(WorkSummary work) => BookNames.Read(NameOf(work.SourcePath, work.Unit)).Title;

    /// <summary>覚えておくときの鍵。場所だけから決める（走査の途中でも引けるように）。題名が読めなければ null。</summary>
    public static string? KeyOf(string path, WorkUnit unit)
    {
        var name = NameOf(path, unit);
        var book = BookNames.Read(name);
        return BookInfos.KeyOf(DlsiteLookup.IdIn(name), book.Title, book.People.Append(AuthorFolders.Find(path)?.Name ?? ""));
    }

    /// <summary>保存したサイト（hitomi.la など）が付けた、英字の作者の名前。同じ名前がファイルの名前にもあれば、本人の書き方なので入れない。</summary>
    private static List<string> RomanizedOf(WorkSummary work, BookName book)
    {
        var written = book.People.Concat(work.Facts.Where(f => f.Field is NameFields.Author or NameFields.Circle && f.Pattern != CatalogStore.PagePattern).Select(f => f.Value))
            .Append(AuthorFolders.Find(work.SourcePath)?.Name ?? "").Select(CreatorSiteSearch.Key).ToHashSet(StringComparer.Ordinal);
        return [.. work.Facts.Where(f => f is { Field: NameFields.Author, Pattern: CatalogStore.PagePattern } && DlsiteBooks.IsRomanized(f.Value) && !written.Contains(CreatorSiteSearch.Key(f.Value))).Select(f => f.Value)];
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
