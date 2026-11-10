using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Reading;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// ほかのアプリ（Hiroi など）から渡されたファイル・フォルダーを開く（<c>--open-file &lt;パス&gt;</c>。v1.13.0）。
/// ライブラリの作品ならその作品をふつうに開き、ライブラリの外ならライブラリには足さずにそのファイルだけを見る・再生する
/// （2026-11-10 ユーザー決定「その場で再生」）。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>ライブラリの外のファイルを開いたときの作品の RootId（DB にはない。続きからや最後に開いた日時は残さない）。</summary>
    public const string LooseRootId = "loose:";

    /// <summary>ライブラリの外のファイルを開いた作品か。</summary>
    public static bool IsLoose(WorkSummary work) => work.RootId == LooseRootId;

    /// <summary>
    /// パスのファイル・フォルダーを開く。ライブラリの作品はその作品を、外のものはそのファイルだけを開く。
    /// libraryLoading は起動直後の一覧の読み込み（20 万件では 10 秒以上かかる）。外のファイルはそれを待たずにすぐ開き、
    /// ライブラリのファイルは読み込み終わってから開く（2026-11-10 ユーザー指摘「MediaShelfは開かれるけどビュワーが開かない」）。
    /// </summary>
    public async Task OpenFileAsync(string path, Task? libraryLoading = null)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            StatusText = $"開けないパスです: {path}";
            return;
        }
        var name = Path.GetFileName(full);
        if (!File.Exists(full) && !Directory.Exists(full))
        {
            StatusText = $"「{name}」が見つかりません";
            return;
        }
        if (libraryLoading is { IsCompleted: false })
        {
            var roots = await Task.Run(_library.GetRoots);
            if (!LibraryService.IsInRoots(full, roots))
            {
                await OpenLooseAsync(full, name);
                return;
            }
            StatusText = $"ライブラリを読み込んでいます。読み込み終わったら「{name}」を開きます";
            await libraryLoading;
        }
        if (LibraryService.FindWorkByPath(full, _allWorks, _roots) is { } work)
        {
            var row = RowFor(work);
            if (Works.Contains(row))
                SelectedItem = row;
            // 画像は、同じフォルダーの画像を名前順に並べて前後へ送れるようにする（今の一覧にない画像でも。2026-11-10 ユーザー指摘「スライドできない」）
            if (IsImageFile(work) && !ShownWorks.Contains(row) && RootPathOf(row) is not null)
            {
                OpenImages(row, ImagesBeside(work));
                return;
            }
            await OpenAsync(row);
            return;
        }
        await OpenLooseAsync(full, name);
    }

    private async Task OpenLooseAsync(string path, string name)
    {
        var isFolder = Directory.Exists(path);
        var (images, media) = isFolder
            ? await Task.Run(() => FolderContents(path))
            : FileClassifier.Classify(path) switch
            {
                // 同じフォルダーの画像を名前順に並べ、開いた画像から前後へ送れるようにする
                FileCategory.Image => (await Task.Run(() => ImagesBeside(path)), new List<string>()),
                FileCategory.Video or FileCategory.Audio => (new List<string>(), new List<string> { path }),
                _ => (new List<string>(), new List<string>()),
            };
        var category = isFolder ? FileCategory.Other : FileClassifier.Classify(path);
        var kind = images.Count > 0 || category is FileCategory.Archive or FileCategory.Pdf ? (category == FileCategory.Image ? MediaKind.Image : MediaKind.Manga)
            : media.Any(p => FileClassifier.Classify(p) == FileCategory.Video) ? MediaKind.Video
            : media.Count > 0 ? MediaKind.Audio
            : MediaKind.Mixed;
        var title = isFolder ? name : Path.GetFileNameWithoutExtension(name);
        var work = new WorkSummary("loose:" + path, LooseRootId, path, isFolder ? WorkUnit.Folder : WorkUnit.File, kind, title,
            AgeRating.Unrated, false, null, Availability.Online, isFolder ? 0 : new FileInfo(path).Length, DateTime.Now);
        var row = new WorkRow(work, "ライブラリの外", RootState.Online);

        if (kind is MediaKind.Video or MediaKind.Audio && _players is not null)
        {
            var items = media.Select(p => new PlaylistItem(p, isFolder ? Path.GetRelativePath(path, Path.ChangeExtension(p, null)).Replace(Path.DirectorySeparatorChar.ToString(), " / ", StringComparison.Ordinal)
                : title)).ToList();
            if (StartPlayer(row, items, 0, 0, _ => null))
                StatusText = $"「{title}」を再生します（ライブラリの外のファイル）";
            return;
        }
        if (kind is MediaKind.Image or MediaKind.Manga)
        {
            var (source, error) = await Task.Run(() => OpenLooseBook(path, category, images));
            if (source is not null)
            {
                var start = category == FileCategory.Image ? Math.Max(0, images.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) : 0;
                ShowLooseViewer(row, source, isBook: kind == MediaKind.Manga, start);
                return;
            }
            if (category is not (FileCategory.Archive or FileCategory.Pdf))
            {
                StatusText = $"「{title}」をアプリ内で開けません: {error}";
                return;
            }
        }
        // アプリ内で開けない形式（と、画像の入っていない ZIP）は既定のアプリで開く
        StatusText = _opener.Open(path) switch
        {
            OpenResult.Opened => $"「{title}」を開きました",
            OpenResult.NotFound => $"「{title}」が見つかりません",
            OpenResult.Blocked => "実行ファイルは開きません",
            _ => $"「{title}」を開けませんでした",
        };
    }

    /// <summary>画像と同じフォルダーにある画像（名前の自然順。読めなければその画像だけ）。</summary>
    private static List<string> ImagesBeside(string image)
    {
        try
        {
            var folder = Path.GetDirectoryName(image)!;
            var images = Directory.EnumerateFiles(folder)
                .Where(p => FileClassifier.Classify(p) == FileCategory.Image)
                .Order(NaturalStringComparer.Instance)
                .ToList();
            return images.Count > 0 ? images : [image];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [image];
        }
    }

    /// <summary>ライブラリの画像の作品と同じフォルダーにある画像の作品（名前の自然順）。</summary>
    private List<WorkRow> ImagesBeside(WorkSummary work)
    {
        var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
        return _allWorks
            .Where(w => w.RootId == work.RootId && IsImageFile(w)
                && string.Equals(Path.GetDirectoryName(w.SourcePath) ?? "", folder, StringComparison.OrdinalIgnoreCase))
            .OrderBy(w => w.SourcePath, NaturalStringComparer.Instance)
            .Select(RowFor)
            .ToList();
    }

    /// <summary>フォルダーの中の画像と、動画・音声（下のフォルダーも。浅い階層から自然順）。</summary>
    private static (List<string> Images, List<string> Media) FolderContents(string folder)
    {
        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .OrderBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
                .ThenBy(p => p, NaturalStringComparer.Instance)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], []);
        }
        var images = files.Where(p => FileClassifier.Classify(p) == FileCategory.Image).ToList();
        var media = files.Where(p => FileClassifier.Classify(p) == FileCategory.Video)
            .Concat(files.Where(p => FileClassifier.Classify(p) == FileCategory.Audio))
            .ToList();
        return (images, media);
    }

    private static (IPageSource? Source, string? Error) OpenLooseBook(string path, FileCategory category, List<string> images)
    {
        try
        {
            return category switch
            {
                FileCategory.Archive => (ZipPageSource.Open(path), null),
                FileCategory.Pdf => (PdfPageSource.Open(path), null),
                _ => images.Count == 0 ? (null, "画像がありません")
                    : (new FilePageSource(images, images.Select(p => Path.GetFileNameWithoutExtension(p)).ToList()), null),
            };
        }
        catch (ReadingException ex)
        {
            return (null, ex.Message);
        }
    }

    /// <summary>ライブラリの外のファイルをビューアで開く（続きから・しおり・次の巻は使わない）。</summary>
    private void ShowLooseViewer(WorkRow row, IPageSource source, bool isBook, int start = 0)
    {
        ++_viewerOpen;
        _viewerLoadingId = null;
        BeginViewedSwap();
        if (IsVideoOpen)
            StopPlayer();
        DisposeViewer();
        var viewer = new ViewerViewModel(row.Title, source, isBook, _readerOptions, start);
        viewer.OptionsChanged += options =>
        {
            _readerOptions = isBook ? options : _readerOptions with { SlideshowSeconds = options.SlideshowSeconds };
            SaveSettings();
        };
        Attach(viewer);
        // 画像を何枚並べても、見ているのはこの 1 件（左の一覧の選択がほかの作品へ移らないように）
        _viewerWork = row;
        Viewer = viewer;
        SetViewerCurrent(row);
        EndViewedSwap();
        StatusText = source.Pages.Count > 1
            ? $"「{row.Title}」を開きました（{start + 1} / {source.Pages.Count}・ライブラリの外のファイル）"
            : $"「{row.Title}」を開きました（ライブラリの外のファイル）";
    }
}
