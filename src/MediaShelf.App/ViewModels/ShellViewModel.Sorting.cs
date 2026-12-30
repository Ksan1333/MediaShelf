using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// 新着の整理でよく消す作者（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害するとかの仕組みが欲しい」）。
// 消した・残したことは LibraryService が覚え（SortingRecord）、保存を止めるのは集める（DownloadService）。
public sealed partial class ShellViewModel
{
    /// <summary>これまでの整理を、操作の記録から数える（この PC で 1 度だけ。起動のあと、裏で）。</summary>
    public async Task CountPastSortingAsync()
    {
        if (IsDetachedWindow || _library.Sorting is not { } sorting)
            return;
        var roots = _roots;
        var reviewed = _allWorks;
        await sorting.CountPastAsync(() => _library.PastSorting(roots,
            [.. reviewed.Where(w => w.ReviewedAt is not null && (w.Policy.Handling == FolderHandling.Inbox || w.AwaitsReview))]));
    }

    /// <summary>消したことで、その作者の保存を止めることになったら、状態欄の文に足す。</summary>
    private async Task NoteStoppedAuthorsAsync()
    {
        if (_library.Sorting is not { } sorting || await sorting.TakeStoppedAsync() is not { Count: > 0 } stopped)
            return;
        var name = (stopped[0] with { Name = UndoName(stopped[0].Name) }).Label;
        StatusText += (stopped.Count == 1 ? $"。{name}は {stopped[0].CountText}ので" : $"。{name}など {stopped.Count:N0} 人は、よく消しているので")
            + "、次からは保存しません（設定の「集める」で変えられます）";
    }
}
