using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- ファンサイトの投稿の一覧（v1.15.0。2026-11-11 ユーザー希望「一覧では一行ずつ表示し、ファイル名（タイトル）と年月日、ファイル一覧、サムネイルを表示」）----
// 基本メディア「ファンサイト」で作品（投稿）が並ぶところは、カード・詳細の代わりに 1 投稿 1 行の一覧にする（グループのカードの段はカードのまま）。
// 行は詳細（リスト）表示と同じ ListItems を使い、選択・右クリック・少しずつの表示も同じ。ファイルの一覧は並べた行の分だけ裏で読む。
public sealed partial class ShellViewModel
{
    /// <summary>今見ているのがファンサイトのメディアか（左の一覧、または「すべて」で入ったメディアのカード）。</summary>
    public bool IsFanMedia => CurrentMedia?.BuiltinKey == BuiltinMedia.Fan && !IsInboxPage; // 新着の整理のファンサイトのカードはふつうのカード

    /// <summary>
    /// 投稿の一覧で並べるか（ファンサイトで、作品が並ぶ段）。2026-11-22: フォルダーの階層でフォルダーのカードと作品が並ぶ段はカードのまま
    /// （フォルダーは昇順なら先・降順なら後ろなので、最初と最後がどちらも作品なら作品だけ）。
    /// </summary>
    public bool IsPostView => IsFanMedia && IsGalleryPage && !IsFolderMode && Items.Count > 0 && Items[0] is WorkRow && Items[^1] is WorkRow;

    /// <summary>カード表示の行を使うか（投稿の一覧のときは使わない）。</summary>
    private bool UsesCardRows => IsGridView && !IsPostView;

    /// <summary>カード表示を出すか。</summary>
    public bool ShowCardList => IsGridView && !IsMasonry && !IsPostView;

    /// <summary>詳細（リスト）表示を出すか。</summary>
    public bool ShowDetailList => IsListView && !IsPostView;

    private void RaisePostView()
    {
        OnPropertyChanged(nameof(IsFanMedia));
        OnPropertyChanged(nameof(IsPostView));
        OnPropertyChanged(nameof(ShowCardList));
        OnPropertyChanged(nameof(ShowMasonryList));
        OnPropertyChanged(nameof(ShowDetailList));
        RaiseRescanScope();
    }

    private Task _postFilesLoad = Task.CompletedTask;

    /// <summary>投稿のファイルの一覧を読み終えるまで待つ（画面書き出し用）。</summary>
    public Task WhenPostFilesLoaded() => _postFilesLoad;

    /// <summary>並べた投稿のファイルの一覧を裏で読む（まだ読んでいない行だけ）。</summary>
    private void LoadPostFiles(IEnumerable<GalleryItem> items)
    {
        if (!IsPostView)
            return;
        var rows = items.OfType<WorkRow>().Where(r => r.PostFiles is null).ToList();
        if (rows.Count == 0)
            return;
        if (SynchronizationContext.Current is null)
        {
            // テスト（UI のスレッドがない）: その場で読む
            foreach (var row in rows)
                row.PostFiles = _library.GetWorkFileNames(row.Work);
            return;
        }
        foreach (var row in rows)
            row.PostFiles = []; // 読んでいる間にもう一度頼まない
        var ui = TaskScheduler.FromCurrentSynchronizationContext();
        var previous = _postFilesLoad; // 前に頼んだ分も待てるようにする（グループに入る・見せ方を変えるなどで続けて頼む）
        var load = Task.Run(() => rows.Select(r => (Row: r, Files: _library.GetWorkFileNames(r.Work))).ToList())
            .ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully)
                {
                    foreach (var (row, files) in task.Result)
                        row.PostFiles = files;
                }
                else
                {
                    foreach (var row in rows)
                        row.PostFiles = null; // 読めなかった: 次に並べたときに読み直す
                }
            }, ui);
        _postFilesLoad = Task.WhenAll(previous, load);
    }
}
