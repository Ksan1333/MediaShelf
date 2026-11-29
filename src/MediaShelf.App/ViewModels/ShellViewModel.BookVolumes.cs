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
