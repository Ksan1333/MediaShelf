using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- フォルダーの階層をエクスプローラーに近づける（2026-11-23 ユーザー指摘「全てのギャラリーでファイルのドラッグアンドドロップをできるようにしてほしい。
// ギャラリーのファイルをギャラリーのフォルダに移動できるようにしてほしい。これはメディア別でもそうです。後フォルダを作れてホシイ。
// 前にメディア別でもフォルダを下るように操作できるようにしてとお願いしたのに…エクスプローラーと程遠い」）----
// - 今のフォルダーのすぐ下の本物のフォルダー（空のフォルダー・メディアの作品がまだないフォルダーも）をカードに出す。前は作品の入っているフォルダーしか出なかった。
//   隠し・システムのフォルダー、作品そのものになっているフォルダー（マンガのフォルダーなど）、メディアで外したフォルダーは出さない。
//   中身はフォルダーに入るたびに裏で読む（画面のスレッドではディスクに聞かない）
// - 作品をドラッグしてフォルダーのカードに落とすと、そのフォルダーへ移す（フォルダー画面と同じ。作品として移すのでタグ・お気に入り・続きの位置は保つ。Ctrl+Z で戻す）
// - 一覧の何もないところの右クリック「新しいフォルダー…」・Ctrl+Shift+N で、今のフォルダーにフォルダーを作る（フォルダー画面と同じく名前を聞く）
public sealed partial class ShellViewModel
{
    /// <summary>フォルダーの階層のフォルダーのすぐ下にある本物のフォルダー（フォルダー → 子のフォルダー。入るたびに読み直す）。</summary>
    private readonly Dictionary<string, IReadOnlyList<string>> _treeDiskFolders = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _treeDiskLoading = new(StringComparer.OrdinalIgnoreCase);

    private Task _treeDiskTask = Task.CompletedTask;

    /// <summary>フォルダーの階層のフォルダーを読み終わるまで（テスト用）。</summary>
    public Task TreeFoldersLoading => _treeDiskTask;

    /// <summary>フォルダーの階層のフォルダーの PC のパス（ドライブがなければ null）。</summary>
    private string? TreeDiskPath(string key)
    {
        var mark = key.IndexOf(TreeRootMark);
        if (mark < 0)
            return null;
        var rootId = key[..mark];
        return _roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } rootPath }
            ? Path.Combine(rootPath, key[(mark + 1)..])
            : null;
    }

    /// <summary>key のすぐ下の本物のフォルダーを足したカード（読んでいなければ裏で読み、読み終わったら並べ直す）。</summary>
    private IEnumerable<(GroupCard Card, List<WorkRow> Rows)> TreeDiskCards(string folder, IReadOnlyDictionary<string, List<WorkRow>> children)
    {
        if (!_treeDiskFolders.TryGetValue(folder, out var disk))
        {
            _treeDiskTask = LoadTreeDiskFoldersAsync(folder);
            yield break;
        }
        foreach (var key in disk)
        {
            if (!children.ContainsKey(key) && !FolderWorkKeys().Contains(key)) // 読んだあとで 1 作品にまとまったフォルダーは、作品のカードだけ
                yield return (new GroupCard(TreeFolderName(key), 0, 0, null, null) { FolderKey = key }, []);
        }
    }

    /// <summary>空のフォルダーなど作品のないフォルダーでも、本物のフォルダーとして知っているか（入ったままにする）。</summary>
    private bool IsKnownTreeFolder(string key) =>
        !IsInsideFolderWork(key)
        && (_treeDiskFolders.ContainsKey(key)
            || (TreeParentKey(key) is { } parent && _treeDiskFolders.TryGetValue(parent, out var list) && list.Contains(key, StringComparer.OrdinalIgnoreCase)));

    private HashSet<string> _folderWorkKeys = [];
    private IReadOnlyList<WorkSummary>? _folderWorkKeysOf;

    /// <summary>フォルダーで 1 作品になっているフォルダー（フォルダーの階層と同じ表し方）。作品の一覧が変わったら作り直す。</summary>
    private HashSet<string> FolderWorkKeys()
    {
        if (!ReferenceEquals(_folderWorkKeysOf, _allWorks))
        {
            _folderWorkKeys = _allWorks.Where(w => w.Unit == WorkUnit.Folder && w.Availability == Availability.Online)
                .Select(w => w.RootId + TreeRootMark + w.SourcePath.Replace('/', '\\').Trim('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _folderWorkKeysOf = _allWorks;
        }
        return _folderWorkKeys;
    }

    /// <summary>フォルダーが、フォルダーで 1 作品になっているもの（かその中）か。</summary>
    private bool IsInsideFolderWork(string key)
    {
        for (var at = key; at is not null; at = TreeParentKey(at))
        {
            if (FolderWorkKeys().Contains(at))
                return true;
        }
        return false;
    }

    private async Task LoadTreeDiskFoldersAsync(string key)
    {
        if (!_treeDiskLoading.Add(key))
            return;
        try
        {
            var path = TreeDiskPath(key);
            var mark = key.IndexOf(TreeRootMark);
            var (rootId, relative) = (key[..mark], key[(mark + 1)..]);
            var works = _allWorks;
            var excluded = CurrentMedia?.ExcludedFolders ?? [];
            var found = path is null ? [] : await Task.Run(() => ReadTreeChildFolders(path, rootId, relative, works, excluded));
            _treeDiskFolders[key] = found;
            // 今そのフォルダーを見ていて、まだ出していないフォルダーがあれば並べ直す
            if (IsTreeView && string.Equals(TreeFolder, key, StringComparison.OrdinalIgnoreCase)
                && found.Any(f => !Items.OfType<GroupCard>().Any(c => string.Equals(c.FolderKey, f, StringComparison.OrdinalIgnoreCase))))
            {
                var selected = SelectedItem;
                ApplyGrouping();
                if (selected is not null && Items.Contains(selected))
                    SelectedItem = selected;
            }
        }
        finally
        {
            _treeDiskLoading.Remove(key);
        }
    }

    /// <summary>フォルダーのすぐ下のフォルダー（裏のスレッドで動く）。隠し・システム・「.」で始まるもの・作品のフォルダー・外したフォルダーは除く。</summary>
    private static List<string> ReadTreeChildFolders(string path, string rootId, string relative, IReadOnlyList<WorkSummary> works,
        IReadOnlyList<MediaFolder> excluded)
    {
        var prefix = relative.Length == 0 ? "" : relative + "\\";
        var workFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var work in works)
        {
            if (work.RootId == rootId && work.Unit != WorkUnit.File && work.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                workFolders.Add(work.SourcePath.Replace('/', '\\').Trim('\\'));
        }
        var skipped = excluded.Where(f => f.RootId == rootId).Select(f => f.RelativePath.Replace('/', '\\').Trim('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        try
        {
            foreach (var dir in new DirectoryInfo(path).EnumerateDirectories())
            {
                if ((dir.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || dir.Name.StartsWith('.'))
                    continue;
                var child = prefix + dir.Name;
                if (!workFolders.Contains(child) && !skipped.Contains(child))
                    result.Add(rootId + TreeRootMark + child);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
        return result;
    }

    // ---- 新しいフォルダー ----

    /// <summary>今の場所にフォルダーを作れるか（フォルダー画面の PC のフォルダー・フォルダーの階層の今のフォルダー）。</summary>
    public bool CanCreateFolder => (IsFolderMode && _location.IsDisk && _location.RootId is not null)
        || (!IsFolderMode && IsTreeView && TreeFolder is not null && !HasTreeSearch);

    /// <summary>フォルダーの階層の今のフォルダーに新しいフォルダーを作る（名前を聞く。NewFolderAsync から）。</summary>
    private async Task NewTreeFolderAsync()
    {
        if (TreeFolder is not { } treeKey || TreeDiskPath(treeKey) is not { } parent)
        {
            StatusText = "フォルダーのドライブが接続されていません";
            return;
        }
        var taken = await NamesInAsync(parent);
        var name = _dialogs.PromptText("新しいフォルダー", $"「{TreeLabel(treeKey)}」の中に作るフォルダーの名前", UniqueFolderName(taken, "新しいフォルダー"), "作る", [],
            text => NewFolderProblem(taken, text))?.Trim();
        if (name is null)
            return;
        var error = await Task.Run(() => _library.OwnChanges.Run(() => MakeNewFolder(Path.Combine(parent, name))));
        if (error is not null)
        {
            StatusText = $"フォルダーを作れませんでした: {error}";
            return;
        }
        _treeDiskFolders.Remove(treeKey);
        await (_treeDiskTask = LoadTreeDiskFoldersAsync(treeKey));
        var newKey = treeKey + (treeKey[^1] == TreeRootMark ? "" : "\\") + name;
        if (Items.OfType<GroupCard>().FirstOrDefault(c => string.Equals(c.FolderKey, newKey, StringComparison.OrdinalIgnoreCase)) is { } card)
        {
            EnsureShown(card);
            SelectedItem = card;
        }
        StatusText = $"フォルダー「{name}」を作りました";
    }

    // ---- 作品をフォルダーのカードへドラッグして移す ----

    /// <summary>フォルダーの階層の一覧で、作品をドラッグしてフォルダーのカードへ移せるか。</summary>
    public bool CanDragLibraryWorks => IsTreeView && !IsFolderMode && !HasTreeSearch;

    /// <summary>rows（ライブラリの作品）をフォルダーの階層のフォルダー key へ落とせるか。今そこにある作品・自分の中へは落とせない。</summary>
    public bool CanDropOnTreeFolder(IReadOnlyList<WorkRow> rows, string? key)
    {
        if (key is null || rows.Count == 0 || !CanDragLibraryWorks || IsExecuting || key.IndexOf(TreeRootMark) is not (var mark and >= 0))
            return false;
        var rootId = key[..mark];
        var relative = key[(mark + 1)..];
        return rows.All(r => !IsLoose(r.Work) && r.Work.RootId == rootId
            && !string.Equals(Path.GetDirectoryName(r.Work.SourcePath) ?? "", relative, StringComparison.OrdinalIgnoreCase)
            && !(r.Work.Unit != WorkUnit.File && (string.Equals(r.Work.SourcePath, relative, StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith(r.Work.SourcePath + "\\", StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>作品をフォルダーの階層のフォルダーへ移す（フォルダーのカードにドラッグして落とした）。</summary>
    public async Task DropOnTreeFolderAsync(IReadOnlyList<WorkRow> rows, string key)
    {
        if (!CanDropOnTreeFolder(rows, key))
            return;
        if (IsBesideViewer)
        {
            // ギャラリーと並べた左のギャラリーから: 見ている作品なら、先に次の作品を開いてから移す（フォルダー画面と同じ）
            await ChangeViewedAsync(rows, _ => MoveWorksToTreeFolderAsync(rows, key));
            RebindViewedRows();
            return;
        }
        await MoveWorksToTreeFolderAsync(rows, key);
    }

    private async Task MoveWorksToTreeFolderAsync(IReadOnlyList<WorkRow> rows, string key)
    {
        var mark = key.IndexOf(TreeRootMark);
        var (rootId, relative) = (key[..mark], key[(mark + 1)..]);
        var roots = _roots;
        var busy = BusyWorkIds();
        var name = TreeFolderName(key);
        var works = rows.Select(r => r.Work).ToList();
        List<(WorkSummary Work, string? Error)> results;
        IsExecuting = true;
        try
        {
            using var loading = BeginLoading(rows.Count == 1 ? $"「{rows[0].Title}」を「{name}」へ移しています…" : $"{rows.Count:N0} 件を「{name}」へ移しています…");
            results = await Task.Run(() => works.Select(w => (w, _library.MoveWorkTo(w, rootId, relative, roots, busy.Contains(w.Id)).Error)).ToList());
        }
        finally
        {
            IsExecuting = false;
        }
        var moved = results.Where(r => r.Error is null).Select(r => r.Work).ToList();
        var failed = results.Where(r => r.Error is not null).ToList();
        if (moved.Count > 0)
        {
            await MergeWorksAsync([.. moved.Select(w => w.Id)]); // 作品の場所を新しくする（一覧のフォルダーも移る）
            PushUndo(new UndoStep(
                moved.Count == 1 ? $"「{UndoName(moved[0].Title)}」を「{UndoName(name)}」へ移した" : $"{moved.Count:N0} 件を「{UndoName(name)}」へ移した",
                moved.Count == 1 ? $"「{UndoName(moved[0].Title)}」を元の場所へ戻しました" : $"{moved.Count:N0} 件を元の場所へ戻しました",
                async () =>
                {
                    var ids = moved.Select(w => w.Id).ToHashSet();
                    var undoRoots = _roots;
                    var errors = await Task.Run(() =>
                    {
                        var current = _library.ListWorks(ids).ToDictionary(w => w.Id);
                        return moved.Select(w => current.TryGetValue(w.Id, out var now)
                            ? _library.MoveWorkTo(now, w.RootId, Path.GetDirectoryName(w.SourcePath) ?? "", undoRoots).Error
                            : $"「{w.Title}」が見つかりません").ToList();
                    });
                    await MergeWorksAsync(ids);
                    return errors.FirstOrDefault(e => e is not null);
                }));
        }
        var undo = moved.Count > 0 ? "（Ctrl+Z で元に戻せます）" : "";
        var text = moved.Count switch
        {
            0 => "",
            1 => $"「{UndoName(moved[0].Title)}」を「{UndoName(name)}」へ移しました{undo}",
            _ => $"{moved.Count:N0} 件を「{UndoName(name)}」へ移しました{undo}",
        };
        if (failed.Count > 0)
            text += (text.Length > 0 ? "。" : "") + (failed.Count == 1 && moved.Count == 0
                ? $"「{failed[0].Work.Title}」を移せませんでした: {failed[0].Error}"
                : $"{failed.Count:N0} 件は移せませんでした（「{failed[0].Work.Title}」: {failed[0].Error}）");
        StatusText = text;
    }
}
