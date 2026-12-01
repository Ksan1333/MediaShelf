using CommunityToolkit.Mvvm.Input;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// 巻ごとの書庫をまとめた書庫は 1 巻ずつ開き、ほかの巻はサイドバーの見ている作品の下に枝で出す（ADR 0012。2026-11-29 ユーザー希望
// 「rar で複数入った書庫がある場合は、その巻だけビュワーを開いて残りはサイドバーで枝分かれさせて他の巻をひらけるようにして」）。
// 巻の情報はビューアが持つ（ViewerViewModel.Volumes）ので、タブにしまったビューアにもついて回る。
public sealed partial class ShellViewModel
{
    /// <summary>枝の表紙を読む巻の数の上限（それより後ろの巻は種類のアイコンのまま）。</summary>
    private const int MaxVolumeCovers = 200;

    /// <summary>枝の表紙を縮めて読む幅（表示は 22 px。高 DPI でもぼやけない大きさ）。</summary>
    private const int VolumeCoverWidth = 72;

    /// <summary>サイドバーで、見ている作品の行の下に枝で出す巻（まとめた書庫の巻を開いているときだけ）。</summary>
    public IReadOnlyList<BookVolumeItem> ViewerVolumes => Viewer?.Volumes?.Items ?? [];

    /// <summary>巻を枝で出す作品の ID（サイドバーで、この作品の行の下にだけ出す）。</summary>
    public string? ViewerVolumesOwner => Viewer?.Volumes?.WorkId;

    /// <summary>
    /// 本のビューアを作る。巻ごとの書庫をまとめた書庫（読める巻が 2 つ以上）なら、page（書庫の全体での番号）を含む巻だけを開き、
    /// ほかの巻はサイドバーの枝に出す。library: ライブラリの作品（続きから・しおり・一覧の前後の作品を使う）。
    /// </summary>
    private ViewerViewModel CreateBookViewer(WorkRow row, IPageSource source, int page, IReadOnlyList<int> bookmarks, bool library)
    {
        if (source is NestedArchivePageSource { Volumes.Count: > 1 } bundle)
        {
            ViewerViewModel volumeViewer;
            BookVolumeSet set;
            try
            {
                set = new BookVolumeSet(bundle, row.Work.Id, library ? bookmarks : []);
                var volume = bundle.VolumeOf(page);
                volumeViewer = CreateVolumeViewer(row, set, volume, page - bundle.Volumes[volume].FirstPage, library);
            }
            finally
            {
                bundle.Dispose(); // 開いた分を返す（取り出した巻は、巻のビューアを閉じるまで残る）
            }
            _ = LoadVolumeCoversAsync(set);
            return volumeViewer;
        }
        var viewer = new ViewerViewModel(row.DisplayName, source, isBook: true, _readerOptions, page);
        WireBookViewer(viewer, row, library);
        if (library)
            viewer.LoadBookmarks(bookmarks);
        return viewer;
    }

    /// <summary>まとめた書庫の volume 巻目だけのビューア（page は巻の中の番号）。</summary>
    private ViewerViewModel CreateVolumeViewer(WorkRow row, BookVolumeSet set, int volume, int page, bool library)
    {
        var info = set.Bundle.Volumes[volume];
        var source = set.Bundle.OpenVolume(volume);
        ViewerViewModel viewer;
        try
        {
            viewer = new ViewerViewModel($"{row.DisplayName} › {set.Items[volume].Label}", source, isBook: true, _readerOptions,
                Math.Clamp(page, 0, info.PageCount - 1))
            {
                Volumes = set,
                PageOffset = info.FirstPage,
            };
        }
        catch
        {
            source.Dispose();
            throw;
        }
        set.SetCurrent(volume);
        WireBookViewer(viewer, row, library);
        if (library)
            viewer.LoadBookmarks(set.Bookmarks.Where(p => p >= info.FirstPage && p < info.FirstPage + info.PageCount).Select(p => p - info.FirstPage));
        return viewer;
    }

    /// <summary>本のビューアの知らせをつなぐ（読み方の設定はいつも、続きから・しおり・前後の作品はライブラリの作品だけ）。</summary>
    private void WireBookViewer(ViewerViewModel viewer, WorkRow row, bool library)
    {
        viewer.OptionsChanged += options =>
        {
            _readerOptions = options;
            SaveSettings();
        };
        if (library)
        {
            var work = row.Work;
            viewer.PageChanged += page => SaveProgress(work, viewer.PageOffset + page);
            viewer.BookmarkChanged += (page, on) =>
            {
                var bookPage = viewer.PageOffset + page;
                if (viewer.Volumes is { } set && !(on ? set.Bookmarks.Add(bookPage) : set.Bookmarks.Remove(bookPage)))
                    return; // 変わっていない
                SaveBookmark(work, bookPage, on);
            };
        }
        // ライブラリの外のファイルは、まとめた書庫の中の巻だけを移る（一覧の前後の作品へは移らない。前と同じ）
        if (library || viewer.Volumes is not null)
            viewer.VolumeRequested += delta => _ = OpenVolumeAsync(delta);
    }

    /// <summary>サイドバーの枝で巻を選んだ: その巻を開く。</summary>
    [RelayCommand]
    private void OpenViewerVolume(BookVolumeItem? item)
    {
        if (item is not null)
            ShowViewerVolume(item.Index);
    }

    /// <summary>
    /// サイドバーの枝の巻の右クリック「名前の変更…」（2026-12-01。ADR 0015。2026-12-01 ユーザー希望「MediaShelf内のサイドバーから巻の削除や名前変更もできるようにしたい」）。
    /// まとめた zip の中の名前を変え、書庫を開き直して同じ巻を出す。
    /// </summary>
    [RelayCommand]
    private async Task RenameViewerVolumeAsync(BookVolumeItem? item)
    {
        if (item is null || !CanEditVolumes(out var row))
            return;
        var current = System.IO.Path.GetFileNameWithoutExtension(item.Name);
        var extension = System.IO.Path.GetExtension(item.Name);
        var name = _dialogs.PromptRename($"巻「{item.Label}」の名前を変更", current, extension,
            input => new Services.RenamePreview(input == current ? "" : MediaShelf.Organizing.WorkFileOperations.ValidateName(input.Trim()),
                input == current ? [] : [$"{item.Name}  →  {input.Trim()}{extension}"]));
        if (name is null || name == current)
            return;
        var roots = _roots;
        var work = row.Work;
        string? error;
        using (BeginLoading($"巻の名前を変えています（zip を書き直しています）…"))
            error = await Task.Run(() => _library.RenameBookVolume(work, roots, item.Name, name.Trim() + extension));
        if (error is not null)
        {
            StatusText = $"巻の名前を変えられませんでした: {error}";
            return;
        }
        await ReopenVolumesAsync(row, name.Trim() + extension);
        StatusText = $"巻の名前を「{name.Trim()}」に変えました";
    }

    /// <summary>
    /// サイドバーの枝の巻の右クリック「削除」（2026-12-01。ADR 0015）。まとめた zip から巻を取り出してごみ箱へ移し（ごみ箱から戻せる）、書庫を開き直す。
    /// </summary>
    [RelayCommand]
    private async Task DeleteViewerVolumeAsync(BookVolumeItem? item)
    {
        if (item is null || !CanEditVolumes(out var row) || Viewer?.Volumes is not { } set)
            return;
        if (!_dialogs.Confirm($"巻「{item.Label}」を削除しますか？", "zip から巻を取り出して、ごみ箱へ移します（ごみ箱から戻せます）。",
                [$"巻: {item.Name}（{item.PageCount:N0} ページ）", $"作品: {row.Title}", "zip を書き直すので、大きい zip は時間がかかります"], "削除"))
            return;
        // 消したあとは、次の巻（最後の巻なら前の巻）を出す
        var next = set.Items.Where(i => i.Index != item.Index).OrderBy(i => i.Index <= item.Index ? 1 : 0).ThenBy(i => Math.Abs(i.Index - item.Index)).FirstOrDefault();
        var roots = _roots;
        var work = row.Work;
        string? error;
        using (BeginLoading($"巻を削除しています（zip を書き直しています）…"))
            error = await Task.Run(() => _library.DeleteBookVolume(work, roots, item.Name));
        if (error is not null)
        {
            StatusText = $"巻を削除できませんでした: {error}";
            return;
        }
        await ReopenVolumesAsync(row, item.Index == set.Current ? next?.Name : set.Items[set.Current].Name);
        StatusText = $"巻「{item.Label}」をごみ箱へ移しました";
    }

    /// <summary>まとめた zip の巻を変えられるか（ライブラリの作品で、保管のフォルダーでなく、zip のとき）。</summary>
    private bool CanEditVolumes(out WorkRow row)
    {
        row = _viewerWork!;
        if (Viewer?.Volumes is null || _viewerWork is null)
            return false;
        if (IsLoose(row.Work))
        {
            StatusText = "ライブラリの外のファイルの巻は変えられません";
            return false;
        }
        if (row.Work.IsKept)
        {
            StatusText = $"「{row.Title}」は保管フォルダーの作品なので、巻を変えません";
            return false;
        }
        if (!string.Equals(System.IO.Path.GetExtension(row.Work.SourcePath), ".zip", StringComparison.OrdinalIgnoreCase))
        {
            StatusText = "巻の名前の変更・削除は、zip にまとめた書庫だけできます（rar・7z は書き換えられません）";
            return false;
        }
        return true;
    }

    /// <summary>巻を変えたあと、書庫を開き直して volumeName の巻を出す（なければ続きの巻）。</summary>
    private async Task ReopenVolumesAsync(WorkRow row, string? volumeName)
    {
        await OpenBookAsync(row);
        if (volumeName is not null && Viewer?.Volumes is { } set && set.Items.FirstOrDefault(i => i.Name == volumeName) is { } target)
            ShowViewerVolume(target.Index);
    }

    /// <summary>
    /// 開いている書庫の別の巻へ移る（取り出し直さない。この間に開いた巻なら、最後に見ていたページから）。
    /// まとめた書庫の巻を開いていなければ false。
    /// </summary>
    private bool ShowViewerVolume(int volume)
    {
        if (Viewer is not { Volumes: { } set } current || _viewerWork is not { } row || volume < 0 || volume >= set.Items.Count)
            return false;
        if (volume == set.Current)
            return true;
        set.LastPages[set.Current] = current.CurrentPage;
        var library = !IsLoose(row.Work);
        var viewer = CreateVolumeViewer(row, set, volume, set.LastPages.GetValueOrDefault(volume), library);
        ++_viewerOpen; // 読み込み中のほかの作品は、あとから開かない
        _viewerLoadingId = null;
        BeginViewedSwap();
        current.Dispose(); // 前の巻を返す（書庫は、開いた巻が使っている間は閉じない）
        Attach(viewer);
        Viewer = viewer;
        SetViewerCurrent(row);
        EndViewedSwap();
        if (library)
            SaveProgress(row.Work, viewer.BookPage);
        StatusText = $"「{row.Title}」{VolumeText(viewer)}を開きました";
        return true;
    }

    /// <summary>「の 第02巻（2 / 4 巻）」（まとめた書庫の巻を開いていなければ空）。</summary>
    private static string VolumeText(ViewerViewModel viewer) =>
        viewer.Volumes is { } set ? $"の {set.Items[set.Current].Label}（{set.Current + 1} / {set.Items.Count} 巻）" : "";

    /// <summary>枝の巻の表紙を、上から順に裏で読む（ビューアを閉じて書庫を閉じたらやめる）。</summary>
    private static async Task LoadVolumeCoversAsync(BookVolumeSet set)
    {
        foreach (var item in set.Items.Take(MaxVolumeCovers))
        {
            try
            {
                item.Thumbnail = await Task.Run(() => set.ReadCover(item.Index, VolumeCoverWidth));
            }
            catch (ObjectDisposedException)
            {
                return;
            }
        }
    }
}
