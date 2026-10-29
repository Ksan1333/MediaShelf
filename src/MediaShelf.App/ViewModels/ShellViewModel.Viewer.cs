using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

// アプリ内で開く（P2-1: マンガ ZIP/CBZ・画像フォルダーのマンガ・画像/写真、P2-2: PDF）。
// マンガは続きから（開いたページを保存）。画像は表示中の一覧の画像を前後に移る。
public sealed partial class ShellViewModel
{
    private ReaderOptions _readerOptions = new(true, true, true);
    private WorkRow? _viewerWork;
    private IReadOnlyList<WorkRow> _viewerImages = [];
    private Task _progressSave = Task.CompletedTask;

    /// <summary>開いているビューア（なければ null）。</summary>
    [ObservableProperty]
    public partial ViewerViewModel? Viewer { get; private set; }

    public bool IsViewerOpen => Viewer is not null;

    partial void OnViewerChanged(ViewerViewModel? value) => OnPropertyChanged(nameof(IsViewerOpen));

    /// <summary>アプリ内で開ける作品か（それ以外は既定のアプリで開く）。</summary>
    public static bool CanOpenInApp(WorkSummary work) => work.Kind switch
    {
        MediaKind.Manga => work.Unit == WorkUnit.Folder || FileClassifier.Classify(work.SourcePath) is FileCategory.Archive or FileCategory.Pdf,
        MediaKind.Image or MediaKind.Photo => IsImageFile(work),
        _ => false,
    };

    private static bool IsImageFile(WorkSummary work) =>
        work.Unit == WorkUnit.File && FileClassifier.Classify(work.SourcePath) == FileCategory.Image;

    /// <summary>続きからの保存が終わるまで待つ（テスト用）。</summary>
    public Task WhenProgressSaved() => _progressSave;

    private async Task OpenViewerAsync(WorkRow row)
    {
        if (row.Work.Kind == MediaKind.Manga)
            await OpenBookAsync(row);
        else
            OpenImages(row);
    }

    private async Task OpenBookAsync(WorkRow row)
    {
        var work = row.Work;
        var roots = _roots;
        var (source, progress, error) = await Task.Run(() =>
        {
            var (book, reason) = _library.OpenBook(work, roots);
            return (book, book is null ? null : _library.GetProgress(work), reason);
        });
        if (source is null)
        {
            StatusText = $"「{row.Title}」をアプリ内で開けません: {error}";
            return;
        }
        CloseViewer(); // 次の巻は読み込めてから切り替える（一覧に戻らない）
        var start = Math.Clamp(progress?.Page ?? 0, 0, source.Pages.Count - 1);
        var viewer = new ViewerViewModel(row.Title, source, isBook: true, _readerOptions, start);
        viewer.PageChanged += page => SaveProgress(work, page);
        viewer.OptionsChanged += options =>
        {
            _readerOptions = options;
            SaveSettings();
        };
        viewer.VolumeRequested += delta => _ = OpenVolumeAsync(delta);
        viewer.CloseRequested += CloseViewer;
        _viewerWork = row;
        Viewer = viewer;
        SaveProgress(work, viewer.CurrentPage); // 最後に開いた日時も残す
        StatusText = start > 0
            ? $"「{row.Title}」を {start + 1} ページ目から開きました（続きから）"
            : $"「{row.Title}」を開きました";
    }

    /// <summary>画像: 表示中の一覧にある画像を順に見られるようにして、row から開く。</summary>
    private void OpenImages(WorkRow row)
    {
        CloseViewer();
        var rows = Works.Where(r => IsImageFile(r.Work) && RootPathOf(r) is not null).ToList();
        var index = rows.IndexOf(row);
        if (index < 0)
        {
            rows = [row];
            index = 0;
        }
        var paths = rows.Select(r => Path.Combine(RootPathOf(r)!, r.Work.SourcePath)).ToList();
        var viewer = new ViewerViewModel(row.Title, new FilePageSource(paths, rows.Select(r => r.Title).ToList()), isBook: false, _readerOptions, index);
        viewer.CloseRequested += CloseViewer;
        _viewerImages = rows;
        Viewer = viewer;
        StatusText = $"「{row.Title}」を開きました（{index + 1} / {rows.Count}）";
    }

    /// <summary>Ctrl+← / → : 一覧で前後にあるマンガを開く。</summary>
    private async Task OpenVolumeAsync(int delta)
    {
        if (_viewerWork is not { } current)
            return;
        var books = Works.Where(r => r.Work.Kind == MediaKind.Manga && CanOpenInApp(r.Work)).ToList();
        var index = books.FindIndex(r => r.Work.Id == current.Work.Id) + delta;
        if (index < 0 || index >= books.Count)
        {
            StatusText = delta > 0 ? "一覧の最後のマンガです" : "一覧の最初のマンガです";
            return;
        }
        await OpenViewerAsync(books[index]);
    }

    /// <summary>ビューアを閉じ、見ていた作品を一覧で選ぶ。</summary>
    [RelayCommand]
    private void CloseViewer()
    {
        if (Viewer is not { } viewer)
            return;
        WorkRow? last = null;
        if (_viewerWork is { } book)
        {
            SaveProgress(book.Work, viewer.CurrentPage);
            last = book;
        }
        else if (viewer.CurrentPage < _viewerImages.Count)
        {
            last = _viewerImages[viewer.CurrentPage];
        }
        viewer.Dispose();
        Viewer = null;
        _viewerWork = null;
        _viewerImages = [];
        if (last is not null && Works.Contains(last))
            SelectedItem = last;
    }

    /// <summary>続きからのページを裏で保存する（順番どおりに、1 つずつ）。</summary>
    private void SaveProgress(WorkSummary work, int page)
    {
        _progressSave = _progressSave.ContinueWith(_ =>
        {
            try
            {
                _library.SaveProgress(work, page, null);
            }
            catch (DbException)
            {
                // 保存できなくても読むのは続ける（次のページで再び保存する）
            }
        }, TaskScheduler.Default);
    }
}
