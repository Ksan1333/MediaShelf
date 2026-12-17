using System.IO;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// 右クリックのメニューに足すエクスプローラーの項目（Views/ExplorerMenu）の相手（2026-12-17）。メニューのほかの項目と同じものを相手にする。
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 右クリックの相手のファイル・フォルダーのフルパス。ドライブがつながっていないもの、作者・タグ・見出しのように 1 つのファイルやフォルダーではないものは空。
    /// </summary>
    /// <param name="viewed">ビューア・動画の上の右クリック（相手は見ている作品か、左の一覧で選んだもの）。</param>
    public IReadOnlyList<string> MenuPaths(bool viewed)
    {
        if (viewed)
            return PathsOf(IsLooseAction ? LooseTargets : ActionTargets);
        switch (_menuCard)
        {
            case FolderItem { Location.IsDisk: true } folder:
                // フォルダー画面では、一緒に選んだフォルダー・ファイルも（左のツリーの行なら、その行だけ）
                var folders = DiskFolderTargets(folder);
                return [.. folders.Select(f => f.Location.Path), .. folders.Count > 1 || folder.IsSelected ? PathsOf(DiskTargets(null)) : []];
            case FolderItem { Location: { RootId: { } rootId } location }:
                return FolderIn(rootId, location.Path);
            case GroupCard { IsTreeFolder: true, FolderKey: { } key } when key.IndexOf(TreeRootMark) is >= 0 and var mark:
                return FolderIn(key[..mark], key[(mark + 1)..]);
            case null:
                var targets = IsFolderMode && SelectedItem is WorkRow row && IsLoose(row.Work) ? DiskTargets(row) : TargetsOf(null);
                // フォルダー画面で、ファイルと一緒に選んだフォルダーも
                return [.. IsFolderMode ? Items.OfType<FolderItem>().Where(f => f is { IsSelected: true, Location.IsDisk: true }).Select(f => f.Location.Path) : [], .. PathsOf(targets)];
            case WorkRow:
                return PathsOf(TargetsOf(null));
            default:
                return [];
        }
    }

    private IReadOnlyList<string> PathsOf(IEnumerable<WorkRow> rows) =>
        [.. rows.Select(r => IsLoose(r.Work) ? r.Work.SourcePath : _library.FullPathOf(r.Work, _roots)).OfType<string>()
            .Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>ライブラリのフォルダーの中のフォルダー。</summary>
    private IReadOnlyList<string> FolderIn(string rootId, string relative) =>
        _roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } root } ? [Path.TrimEndingDirectorySeparator(Path.Combine(root, relative))] : [];
}
