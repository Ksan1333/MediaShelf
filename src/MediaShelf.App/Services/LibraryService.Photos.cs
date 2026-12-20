using System.Diagnostics;
using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Remote.Files;
using MediaKind = MediaShelf.Core.Model.MediaKind;
using FileKind = MediaShelf.Remote.Files.MediaKind;

namespace MediaShelf.App.Services;

/// <summary>写真の流れに出す 1 枚。</summary>
/// <param name="At">撮影日時（分からなければ、作品の日付）。</param>
public sealed record Photo(WorkSummary Work, DateTime At, double? Latitude, double? Longitude)
{
    public bool HasPlace => Latitude is not null && Longitude is not null;
}

/// <summary>「写真」に足すフォルダーと外すフォルダー（設定で選ぶ）。</summary>
public sealed record PhotoFolders(IReadOnlyList<string> Added, IReadOnlyList<string> Left)
{
    public static PhotoFolders None { get; } = new([], []);
}

/// <summary>写真の流れと地図（docs/design/features/photos-timeline-map.md）。元のファイルは頭の所を読むだけで、結果は index.db に置く。</summary>
public sealed partial class LibraryService
{
    /// <summary>カメラの記録を読むもの（テストでは偽物に替える）。</summary>
    public Func<string, PhotoInfo> PhotoReader { get; set; } = static path => MediaInfo.ReadPhoto(path, TimeZoneInfo.Local);

    /// <summary>画像・動画のうち、カメラで撮ったものかをまだ調べていないもの・変わったもの（走査で分かっているファイルから選ぶので、ディスクは読まない）。</summary>
    public IReadOnlyList<IndexFile> FindUnreadPhotos()
    {
        var all = GetRoots();
        var roots = all.Where(r => r.State == RootState.Online && r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        var known = _index.Value.GetPhotoStamps();
        var left = known.Keys.ToHashSet(StringComparer.Ordinal);
        var due = new List<IndexFile>();
        foreach (var (root, relative, size, modified) in store.GetSingleFiles(MediaKind.Image, MediaKind.Video))
        {
            if (!roots.TryGetValue(root, out var folder) || MediaInfo.KindOf(relative) == FileKind.File)
                continue;
            var file = new IndexFile(Path.Combine(folder, relative), size, modified);
            left.Remove(file.Key);
            if (!known.TryGetValue(file.Key, out var old) || old != (size, modified))
                due.Add(file);
        }
        if (roots.Count == all.Count)
            _index.Value.ForgetPhotos(left);
        return due;
    }

    /// <summary>カメラの記録を読んで残す（UI スレッドの外で呼ぶ）。10 秒ごとに残すので、止めても続きから読める。</summary>
    /// <param name="saved">残したとき（見ている画面を新しくする）。</param>
    public IndexResult ReadPhotos(IReadOnlyList<IndexFile> files, IProgress<int>? progress = null, CancellationToken cancellationToken = default, JobReads? reads = null, Action? saved = null)
    {
        var (done, failed) = (0, 0);
        var pending = new List<PhotoFact>();
        var clock = Stopwatch.StartNew();
        void Flush()
        {
            if (pending.Count > 0)
            {
                RetryWhileBusy(() => _index.Value.SavePhotos(pending));
                saved?.Invoke();
            }
            pending.Clear();
            clock.Restart();
        }
        try
        {
            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PhotoInfo info = default;
                void Read() => info = PhotoReader(file.Path);
                try
                {
                    if (reads is null)
                        Read();
                    else
                        reads.ReadHeavy(file.Path, Read);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++; // なくなった・使用中・外れた: 次の機会に読む
                    continue;
                }
                pending.Add(new(file.Key, file.Size, file.ModifiedAt, info.IsCamera, info.Taken, info.Place?.Lat, info.Place?.Lon));
                done++;
                progress?.Report(done);
                if (clock.Elapsed.TotalSeconds >= 10)
                    Flush();
            }
            return new(done, failed, false);
        }
        catch (OperationCanceledException)
        {
            return new(done, failed, true);
        }
        finally
        {
            Flush();
        }
    }

    /// <summary>
    /// works のうち、写真の流れに出すもの（新しい順）。カメラで撮った、1 つのファイルの画像と動画。作者の付いたもの（集めたもの）・新着の整理・
    /// スクリーンショットは入れない。足したフォルダーの中は、カメラの記録がなくても入れる。works は、鍵の作品を外した一覧を渡す。
    /// </summary>
    public IReadOnlyList<Photo> FindPhotos(IReadOnlyList<WorkSummary> works, PhotoFolders folders)
    {
        var facts = _index.Value.GetPhotos();
        var roots = GetRoots().Where(r => r.State == RootState.Online && r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        var found = new List<Photo>();
        foreach (var work in works)
        {
            if (work.Unit != WorkUnit.File || work.Kind is not (MediaKind.Image or MediaKind.Video) || work.IsInInbox || !roots.TryGetValue(work.RootId, out var root))
                continue;
            var path = Path.Combine(root, work.SourcePath);
            if (folders.Left.Any(f => IsUnderFolder(path, f)))
                continue;
            var fact = facts.GetValueOrDefault(CatalogStore.PathKey(path));
            if (!folders.Added.Any(f => IsUnderFolder(path, f)) && (fact is null || IsCollected(work) || IsScreenshot(path)))
                continue;
            found.Add(new(work, fact?.Taken ?? WorkDates.Of(work).ToDateTime(default), fact?.Latitude, fact?.Longitude));
        }
        found.Sort((a, b) => b.At.CompareTo(a.At) is not 0 and var order ? order : string.CompareOrdinal(a.Work.SourcePath, b.Work.SourcePath));
        return found;
    }

    /// <summary>「○年前の今日」の帯に出す数。</summary>
    public const int MemoryLimit = 14;

    /// <summary>
    /// 「○年前の今日」（なければ null）。全部の作品を読むと何秒もかかるので、撮った日の合うファイルの作品だけを読む（スマホ用のサーバーが使う）。
    /// </summary>
    /// <param name="shown">出してよい作品か（鍵・年齢区分・隠したメディア）。</param>
    public (string Title, List<Photo> Items)? FindMemories(PhotoFolders folders, DateOnly today, Func<WorkSummary, bool> shown)
    {
        var facts = _index.Value.GetPhotos();
        var roots = GetRoots().Where(r => r.State == RootState.Online && r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        bool MayFit(string path) => facts.GetValueOrDefault(CatalogStore.PathKey(path)) is { } fact
            ? fact.Taken is not { } taken || PhotoDays.YearsAgo(DateOnly.FromDateTime(taken), today) > 0
            : folders.Added.Any(f => IsUnderFolder(path, f));
        var ids = store.GetFileWorks(MediaKind.Image, MediaKind.Video).Where(w => roots.TryGetValue(w.RootId, out var root) && MayFit(Path.Combine(root, w.SourcePath)))
            .Select(w => w.Id).ToList();
        return ids.Count == 0 ? null : PickMemories(FindPhotos([.. ListWorks(ids, includeMissing: false).Where(shown)], folders), p => p.At, today, MemoryLimit);
    }

    /// <summary>「○年前の今日」に出すもの（なければ null）。いくつかの年にあるときは、どの年も出るように、1 枚ずつ順に取る。</summary>
    public static (string Title, List<T> Items)? PickMemories<T>(IEnumerable<T> photos, Func<T, DateTime> takenAt, DateOnly today, int most)
    {
        var past = photos.Select(p => (Item: p, Years: PhotoDays.YearsAgo(DateOnly.FromDateTime(takenAt(p)), today))).Where(p => p.Years > 0).ToList();
        if (past.Count == 0)
            return null;
        var years = past.Select(p => p.Years).Distinct().Order().ToList();
        return ($"{string.Join("・", years.Select(y => $"{y}年前"))}の今日",
            [.. past.GroupBy(p => p.Years).SelectMany(g => Spread(g.Select(p => p.Item).ToList(), most).Select((item, n) => (item, n, g.Key)))
                .OrderBy(p => p.n).ThenBy(p => p.Key).Take(most).OrderBy(p => p.Key).Select(p => p.item)]);
    }

    /// <summary>続けて撮った似た写真ばかりにならないよう、全体から間をあけて選ぶ。</summary>
    private static IEnumerable<T> Spread<T>(IReadOnlyList<T> items, int most) =>
        items.Count <= most ? items : Enumerable.Range(0, most).Select(i => items[(int)((long)i * items.Count / most)]);

    private static bool IsCollected(WorkSummary work) => work.FirstFact(NameFields.Author) is not null || work.FirstFact(NameFields.Circle) is not null
        || AuthorFolders.Find(work.SourcePath) is not null;

    private static bool IsScreenshot(string path) =>
        path.Contains("Screenshot", StringComparison.OrdinalIgnoreCase) || path.Contains("スクリーンショット", StringComparison.Ordinal);
}
