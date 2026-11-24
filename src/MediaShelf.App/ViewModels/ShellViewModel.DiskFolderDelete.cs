using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- フォルダー画面でフォルダーを削除する（2026-11-22 ユーザー希望「フォルダー画面でフォルダーを削除できるようにしてほしい」）----
// ファイルと同じく、確認なしでごみ箱へ移し（Ctrl+Z で戻せる）、すぐ一覧から外す。中にライブラリの作品があれば、作品として消す
// （ほかの画面の一覧からも外し、戻すとタグ・お気に入りなども戻る）。保管フォルダーの作品が入ったフォルダー・登録したフォルダーそのもの
// （とその上のフォルダー）・ドライブは消さない。
public sealed partial class ShellViewModel
{
    /// <summary>消す相手のフォルダー（右クリックしたフォルダー、なければ選んでいるフォルダー）。</summary>
    private List<FolderItem> DiskFolderTargets(FolderItem? clicked)
    {
        if (!IsFolderMode)
            return [];
        var selected = Items.OfType<FolderItem>().Where(f => f.IsSelected && f.Location.IsDisk).ToList();
        if (clicked is { Location.IsDisk: true } && !selected.Contains(clicked))
            return [clicked];
        if (selected.Count == 0 && SelectedItem is FolderItem { Location.IsDisk: true } one)
            return [one];
        return selected;
    }

    /// <summary>Delete キーで消せるフォルダーを選んでいるか。</summary>
    public bool HasDiskFolderSelection => DiskFolderTargets(null).Count > 0;

    /// <summary>右クリックの「ごみ箱へ」を出すか（フォルダー画面のディスクのフォルダー）。</summary>
    public bool CardCanDeleteFolder => IsFolderMode && _menuCard is FolderItem { Location.IsDisk: true };

    /// <summary>消せないフォルダーなら理由（ドライブ・登録したフォルダーとその上・保管フォルダーの作品がある）。</summary>
    private string? FolderDeleteProblem(string path, out List<WorkSummary> works)
    {
        works = [];
        var name = Path.GetFileName(path);
        if (Path.GetPathRoot(path) is { } drive && string.Equals(Path.TrimEndingDirectorySeparator(drive), path, StringComparison.OrdinalIgnoreCase))
            return $"ドライブ（{path}）は削除できません";
        foreach (var root in _roots)
            if (root.CurrentPath is { Length: > 0 } rootPath
                && (string.Equals(Path.TrimEndingDirectorySeparator(rootPath), path, StringComparison.OrdinalIgnoreCase)
                    || rootPath.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                return $"「{name}」は登録したフォルダー（またはその上のフォルダー）なので削除しません。登録をやめるのは設定から";
        if (LibraryLocationOf(path) is { RootId: { } rootId, Path: var relative })
        {
            works = [.. _allWorks.Where(w => w.RootId == rootId
                && (string.Equals(w.SourcePath, relative, StringComparison.OrdinalIgnoreCase)
                    || w.SourcePath.StartsWith(relative + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))];
            if (works.Exists(w => w.IsKept))
                return $"「{name}」には保管フォルダーの作品があるので削除しません";
        }
        return null;
    }

    /// <summary>右クリックの「ごみ箱へ」（フォルダーのカード）。</summary>
    [RelayCommand]
    private Task DeleteCardFolderAsync() =>
        DeleteDiskFoldersAsync(DiskFolderTargets(_menuCard as FolderItem), DiskTargets(null));

    /// <summary>Delete キー（選んでいるフォルダーと、一緒に選んだファイル）。</summary>
    [RelayCommand]
    private Task DeleteSelectedFoldersAsync() =>
        DeleteDiskFoldersAsync(DiskFolderTargets(null), DiskTargets(null));

    /// <summary>フォルダー（と一緒に選んだファイル）をごみ箱へ移す。</summary>
    private async Task DeleteDiskFoldersAsync(IReadOnlyList<FolderItem> folders, IReadOnlyList<WorkRow> files)
    {
        if (folders.Count == 0)
            return;
        if (IsScanning)
        {
            StatusText = "走査中はフォルダーを削除できません。走査が終わってからもう一度押してください";
            return;
        }
        var rows = new List<WorkRow>(files.Select(t => LibraryRowOf(t) ?? t));
        var paths = new List<string>();
        foreach (var folder in folders)
        {
            var path = Path.TrimEndingDirectorySeparator(folder.Location.Path);
            if (FolderDeleteProblem(path, out var works) is { } problem)
            {
                StatusText = problem;
                return;
            }
            rows.AddRange(works.Select(RowFor)); // 中の作品は作品として（ファイルは作品ごとにごみ箱へ。戻すとタグなども戻る）
            rows.Add(LooseRow(path, isFolder: true, MediaKind.Mixed)); // 残ったフォルダーごと
            paths.Add(path);
        }
        if (IsBesideViewer)
            foreach (var path in paths)
                CloseViewedInside(path); // 見ているファイルの入ったフォルダーなら、ビューアを閉じる

        if (await PrepareDeleteAsync(rows) is { } change)
        {
            await change.Run();
            await RefreshDiskTreeAsync(); // 2026-11-24: 消したフォルダーを左のツリーからも外す（左のツリーから消したときも）
        }
    }
}
