using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>即売会の詳しい欄に出す、作者の手元の作品。</summary>
/// <param name="Newest">新しいもの（投稿日・発行日の順。絵のあるものを先に）。</param>
/// <param name="Count">全部の数。</param>
internal sealed record AuthorHoldings(IReadOnlyList<WorkSummary> Newest, int Count)
{
    public static AuthorHoldings None { get; } = new([], 0);
}

// ---- 即売会に出す、手元の作品（2026-12-29 ユーザー指摘「作者別の人っていう区分があるのに、作者の作品が出てないのがある」）----
public sealed partial class ShellViewModel
{
    /// <summary>作品の一覧が替わった（読み終えた・足された・消えた）。即売会が、手元の作品を出し直す。</summary>
    internal event Action? WorksChanged;

    /// <summary>作者の手元の作品の、新しいものから most 件（作者のページと同じ作品。作者の索引がまだなら、裏で作るのを待つ）。</summary>
    internal async Task<AuthorHoldings> OwnWorksOfAsync(string author, int most)
    {
        if (!HasCurrentAuthorIndex && !BuildAuthors())
            await WhenAuthorsBuilt();
        if (!HasCurrentAuthorIndex)
            return AuthorHoldings.None; // 作っている間に作品を読み直した
        var works = WorksOfAuthor(AuthorKeysOf(author)).Select(w => w.Work).ToList();
        var newest = ByPostDate(works, w => (w, WorkRow.SortDateOf(w)), newestFirst: true).OrderBy(w => w.ThumbnailMode is ThumbnailMode.None or ThumbnailMode.Icon);
        return new([.. newest.Take(most)], works.Count);
    }

    /// <summary>手元の作品の絵（裏で読む。なければ null）。</summary>
    internal async Task<ImageSource?> OwnPictureAsync(WorkSummary work)
    {
        if (_thumbnails is not { } thumbnails || _roots.FirstOrDefault(r => r.Root.Id == work.RootId) is not { State: RootState.Online, CurrentPath: { } root })
            return null;
        try { return await Task.Run(() => thumbnails.Load(work, root)); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException) { return null; }
    }

    /// <summary>手元の作品を開く（一覧で押したときと同じ）。</summary>
    internal void OpenOwnWork(WorkSummary work)
    {
        var row = RowFor(work);
        if (OpenItemCommand.CanExecute(row))
            OpenItemCommand.Execute(row);
    }

    /// <summary>手元の作品をぼかす強さ（0 ならぼかさない）。</summary>
    internal double OwnBlurOf(WorkSummary work) => ShouldBlur(work) ? BlurRadius : 0;
}
