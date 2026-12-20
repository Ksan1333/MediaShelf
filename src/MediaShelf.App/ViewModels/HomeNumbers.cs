using System.Data.Common;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Creating;

namespace MediaShelf.App.ViewModels;

/// <summary>ホームのカードに出す数（裏で読む。読めなかったものは null）。</summary>
/// <param name="Inbox">新着の整理の作品。</param>
/// <param name="Downloads">保存を待っている・保存している数と、取れなかった数。</param>
/// <param name="Unrated">★を付けていない生成結果（失敗の判定・ライブラリに入れたものを除く）。</param>
/// <param name="AwayCopyUtc">別の場所のコピーをそろえた時（いちばん古いもの。別の場所の組がなければ null）。</param>
/// <param name="Backups">完全バックアップの組ごとの、最後の実行（なければ null）。</param>
public sealed record HomeNumbers(int? Inbox, (int Active, int Failed)? Downloads, int? Unrated, IReadOnlyList<BackupRun?>? Backups, DateTime? AwayCopyUtc = null)
{
    public static readonly HomeNumbers Unknown = new(null, null, null, null);

    internal static Func<HomeNumbers> Reader(LibraryService library, string? dataDirectory, KilnStore? created, string? createdLibrary, Func<int?> inbox) => () => new(
        inbox(),
        Try(() => ReadDownloads(dataDirectory)),
        Try<int>(() => created?.CountUnrated(createdLibrary) ?? 0),
        TryRead(() => ReadBackups(library)),
        Try<DateTime>(() => BackupPlaces.OldestAway(library.GetMirrorPairs(), library.GetMirrorRuns()) ?? throw new InvalidOperationException()));

    private static (int, int) ReadDownloads(string? dataDirectory) =>
        dataDirectory is null || !CollectTakeover.IsOwned(dataDirectory) ? (0, 0) : new Store(Path.Combine(dataDirectory, CollectImport.FileName)).CountDownloads();

    private static List<BackupRun?> ReadBackups(LibraryService library)
    {
        var runs = library.GetMirrorRuns();
        return [.. library.GetMirrorPairs().Select(p => runs.GetValueOrDefault(p.Id))];
    }

    private static T? Try<T>(Func<T> read) where T : struct
    {
        try { return read(); }
        catch (Exception e) when (IsReadFailure(e)) { return null; }
    }

    private static T? TryRead<T>(Func<T> read) where T : class
    {
        try { return read(); }
        catch (Exception e) when (IsReadFailure(e)) { return null; }
    }

    private static bool IsReadFailure(Exception e) => e is DbException or IOException or UnauthorizedAccessException or InvalidOperationException;
}
