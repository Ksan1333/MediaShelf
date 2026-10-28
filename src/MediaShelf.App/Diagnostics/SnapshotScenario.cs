using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Platform;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面書き出しの手順。一時フォルダーに DB（と --demo なら架空ライブラリ）を作り、
/// 本物の走査・保存・一覧を通してから描画する。ユーザーのライブラリ DB には触れない。STA スレッドで呼ぶ。
/// </summary>
public static class SnapshotScenario
{
    public static void Run(SnapshotOptions options)
    {
        var temp = Path.Combine(Path.GetTempPath(), "MediaShelf.Snapshot", Guid.NewGuid().ToString("N"));
        try
        {
            var library = AppComposition.CreateLibrary(Path.Combine(temp, "data"));
            if (options.Demo)
            {
                var root = DemoLibrary.Create(temp);
                var added = library.AddRoot(root);
                if (added.Error is not null)
                    throw new InvalidOperationException(added.Error);
                foreach (var status in library.GetRoots())
                    library.ScanRoot(status);
            }

            var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService());
            shell.Reload();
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
