using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Platform;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面書き出しの手順。一時フォルダーに DB（と --demo なら架空ライブラリ）を作り、
/// 本物の走査・保存・一覧・サムネイル生成を通してから描画する。ユーザーのライブラリ DB には触れない。STA スレッドで呼ぶ。
/// </summary>
public static class SnapshotScenario
{
    public static void Run(SnapshotOptions options)
    {
        var temp = Path.Combine(Path.GetTempPath(), "MediaShelf.Snapshot", Guid.NewGuid().ToString("N"));
        try
        {
            var data = Path.Combine(temp, "data");
            var library = AppComposition.CreateLibrary(data);
            if (options.Demo)
            {
                var root = DemoLibrary.Create(temp);
                var added = library.AddRoot(root);
                if (added.Error is not null)
                    throw new InvalidOperationException(added.Error);
                foreach (var status in library.GetRoots())
                    library.ScanRoot(status);
            }

            using var shellThumbnails = new WindowsShellThumbnailProvider();
            var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService(),
                new ThumbnailService(Path.Combine(data, "thumbs"), shellThumbnails));
            shell.CardSize = options.CardSize;
            shell.GroupBy = options.GroupBy;
            shell.IsGridView = !options.List;
            shell.Reload();
            if (options.Page is { } page)
            {
                shell.SelectedNav = shell.NavItems.FirstOrDefault(n => n.Label == page)
                    ?? throw new InvalidOperationException("サイドバーにない項目: " + page);
                shell.LoadPatterns();
                if (shell.IsFolderMode && options.Folder is { } folder && library.GetRoots().FirstOrDefault() is { } first)
                    shell.NavigateTo(new FolderLocation(first.Root.Id, folder.Trim('\\')));
            }
            shell.LoadAllThumbnails();
            if (options.Demo)
                shell.StatusText = "デモ: 架空のライブラリを表示しています";
            SnapshotRenderer.RenderToPng(new ShellView { DataContext = shell }, options.Width, options.Height, options.Scale, options.OutputPath);
        }
        finally
        {
            if (Directory.Exists(temp))
                Directory.Delete(temp, recursive: true);
        }
    }
}
