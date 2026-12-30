using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.Services;

// ---- 新着の整理で決めたこと（消した・残した）を覚える。よく消す作者の保存を止めるのに使う ----
public sealed partial class LibraryService
{
    /// <summary>覚える所（なければ覚えない）。</summary>
    public SortingRecord? Sorting { get; set; }

    /// <summary>作品を移した: 新着の整理の外へ出したら「残した」、中へ戻したら「まだ決めていない」にする。</summary>
    private void NoteMoved(WorkSummary work, IReadOnlyList<PlannedMove> moves, string rootId, string relativePath)
    {
        if (Sorting is null)
            return;
        var toInbox = GetFolderPolicies().Resolve(rootId, relativePath).Handling == FolderHandling.Inbox;
        if (work.IsInInbox && !toInbox)
            Sorting.Add([.. moves.Select(m => m.From)], kept: true);
        else if (!work.IsInInbox && toInbox)
            Sorting.Add([.. moves.Select(m => m.To)], kept: null);
    }

    /// <summary>
    /// 操作の記録にある、これまでの整理: 新着の整理のフォルダーから、ごみ箱へ移したものと外へ移したもの。
    /// reviewed は、置いたまま「確認済み」にした作品。
    /// </summary>
    public IEnumerable<(string Path, bool Kept, DateTimeOffset At)> PastSorting(IReadOnlyList<RootStatus> roots, IReadOnlyList<WorkSummary> reviewed)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string RootId, string Folder), FolderPolicy>();
        bool IsInbox(string rootId, string relative) => policies.Resolve(rootId, relative, cache).Handling == FolderHandling.Inbox;
        var online = roots.Where(r => r.CurrentPath is not null).Select(r => (r.Root.Id, Path: r.CurrentPath!)).ToList();
        bool IsInboxPath(string full) => online.Any(r => full.StartsWith(r.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
            && IsInbox(r.Id, Path.GetRelativePath(r.Path, full)));

        foreach (var entry in journal?.ReadDone("recycle", "move", "copy-move") ?? [])
        {
            var at = new DateTimeOffset(DateTime.SpecifyKind(entry.AtUtc, DateTimeKind.Utc));
            foreach (var move in entry.Moves.Where(m => m.From.Length > 0))
            {
                if (entry.Operation != "recycle")
                {
                    if (IsInboxPath(move.From) && !IsInboxPath(move.To))
                        yield return (move.From, true, at);
                    continue;
                }
                // ごみ箱へ移した記録は、登録したフォルダーからの相対パス（どのフォルダーかは書いていないので、合うものを全部試す）
                foreach (var root in online.Where(r => !Path.IsPathRooted(move.From) && IsInbox(r.Id, move.From)))
                    yield return (Path.Combine(root.Path, move.From), false, at);
            }
        }
        foreach (var work in reviewed)
        {
            foreach (var file in SomeFilesOf(work, roots))
                yield return (file, true, new DateTimeOffset(DateTime.SpecifyKind(work.ReviewedAt ?? DateTime.UtcNow, DateTimeKind.Utc)));
        }
    }
}
