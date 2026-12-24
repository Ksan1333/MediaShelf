using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// ---- 切り取り・コピー・貼り付けと新しいフォルダー（2026-11-22 ユーザー希望「整理の 1: 切り取り・コピー・貼り付け（Ctrl+X/C/V）」
// 「整理の 2: 一覧の中で『新しいフォルダー』（Ctrl+Shift+N）」）----
// Ctrl+C・Ctrl+X は選んだ作品・ファイル・フォルダーを Windows のクリップボードに置く（エクスプローラーと同じ形なので、エクスプローラーにも貼れる）。
// Ctrl+V はクリップボードのファイル・フォルダーを、エクスプローラーから落としたときと同じ先へ入れる（フォルダー画面は開いているフォルダー、
// ほかの画面は新着の整理のフォルダー）。切り取ったものは移し（上書きしない。作品は作品として移す）、コピーしたものはコピーする。Ctrl+Z で戻せる。
// Ctrl+Shift+N はフォルダー画面の開いているフォルダーに新しいフォルダーを作る（名前を聞く）。
public sealed partial class ShellViewModel
{
    /// <summary>ファイルのクリップボード（テストでは差し替える）。</summary>
    public IFileClipboard FileClipboard { get; set; } = new SystemFileClipboard();

    /// <summary>右クリック・キーの対象のファイル・フォルダーのフルパス（ドライブがつながっていないものは除く）。</summary>
    private List<string> SelectedFilePaths()
    {
        var paths = new List<string>();
        var items = Items.Where(i => i.IsSelected).ToList();
        if (SelectedItem is { } anchor && !items.Contains(anchor))
            items.Add(anchor);
        foreach (var item in items)
        {
            switch (item)
            {
                case FolderItem { Location: { IsDisk: true, Path.Length: > 0 } location }:
                    paths.Add(location.Path);
                    break;
                case WorkRow row:
                    if ((IsLoose(row.Work) ? row.Work.SourcePath : _library.FullPathOf(row.Work, _roots)) is { Length: > 0 } path)
                        paths.Add(path);
                    break;
                case GroupCard { IsTreeFolder: true } or GroupCard { IsAlbum: true }: // エクスプローラーと同じく、フォルダーそのもの
                    paths.AddRange(TreeFolderPaths([(GroupCard)item]));
                    break;
                case GroupCard:
                    foreach (var work in WorksInSelectedGroups())
                        if (_library.FullPathOf(work.Work, _roots) is { Length: > 0 } inside)
                            paths.Add(inside);
                    break;
            }
        }
        return [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Ctrl+C（cut が false）・Ctrl+X（true）。</summary>
    [RelayCommand]
    private void CopyToClipboard(string? mode)
    {
        if (GalleryPage is { } page)
        {
            if (mode != "cut" && page.HasSelection)
                page.CopySelection();
            return;
        }
        PutOnClipboard(SelectedFilePaths(), mode == "cut");
    }

    /// <summary>左のツリーで選んだフォルダーの Ctrl+X・Ctrl+C（2026-11-24 ユーザー指摘「フォルダー上で Ctrl+X や C、V がきかない」）。</summary>
    public void CopyFolderToClipboard(string path, bool cut)
    {
        if (Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).Length == 0)
        {
            StatusText = "ドライブは切り取り・コピーできません";
            return;
        }
        PutOnClipboard([path], cut);
    }

    internal void PutOnClipboard(IReadOnlyList<string> paths, bool cut)
    {
        if (paths.Count == 0)
        {
            StatusText = "コピーするものを選んでください（ドライブがつながっていない作品はコピーできません）";
            return;
        }
        if (!FileClipboard.SetFiles(paths, cut))
        {
            StatusText = "クリップボードを使えませんでした（ほかのアプリが使っています）。もう一度試してください";
            return;
        }
        MarkCut(cut ? paths : []);
        var label = paths.Count > 1 ? $"{paths.Count:N0} 個" : $"「{Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0]))}」";
        StatusText = cut ? $"{label}を切り取りました（Ctrl+V で貼ると移します）" : $"{label}をコピーしました（Ctrl+V で貼れます）";
    }

    /// <summary>Ctrl+V: クリップボードのファイル・フォルダーを入れる（エクスプローラーから落としたときと同じ先）。</summary>
    [RelayCommand]
    private Task PasteFromClipboardAsync() => PasteIntoAsync(null);

    /// <summary>クリップボードのファイル・フォルダーを入れる。into があればそのフォルダーへ（フォルダーの右クリックの「貼り付け」。2026-11-24）。</summary>
    internal async Task PasteIntoAsync(string? into)
    {
        if (FileClipboard.GetFiles() is not { } content)
        {
            StatusText = "クリップボードにファイル・フォルダーがありません";
            return;
        }
        if (into is not null)
        {
            if (DropProblem(content.Paths, into) is { } intoProblem)
            {
                StatusText = intoProblem == "同じフォルダーにあります" ? "同じフォルダーには貼れません" : intoProblem;
                return;
            }
            await ImportDroppedAsync(content.Paths, into, $"「{DiskName(into)}」", content.Cut, creates: false);
            if (content.Cut && await AreGoneAsync(content.Paths))
            {
                FileClipboard.Clear();
                MarkCut([]);
            }
            return;
        }
        var destination = ResolveDrop(null, IsFolderMode ? null : await InboxDropsRead());
        _inboxDrops = null;
        if (destination.Problem is { } problem)
        {
            StatusText = problem;
            return;
        }
        var (folder, name, creates) = (destination.Folder, destination.Name, destination.Creates);
        if (folder is null)
        {
            if (ChooseInboxDrop(destination.Choices, content.Paths.Count) is not { } chosen)
                return;
            (folder, name, creates) = (chosen.Path, InboxDropName(chosen.MediaId), !chosen.Exists);
        }
        if (DropProblem(content.Paths, folder) is { } bad)
        {
            StatusText = bad == "同じフォルダーにあります" ? "同じフォルダーには貼れません（ほかのフォルダーを開いてから貼ってください）" : bad;
            return;
        }
        await ImportDroppedAsync(content.Paths, folder, name, content.Cut, creates);
        if (content.Cut && await AreGoneAsync(content.Paths))
        {
            FileClipboard.Clear(); // 切り取ったものを移し終えたら空にする（エクスプローラーと同じ。もう一度貼っても何も起きない）
            MarkCut([]);
        }
    }

    private Task<bool> AreGoneAsync(IReadOnlyList<string> paths) => _drives.QueryAsync(() => paths.All(p => !File.Exists(p) && !Directory.Exists(p)));

    /// <summary>Ctrl+Shift+N: フォルダー画面の開いているフォルダーに新しいフォルダーを作る（名前を聞く）。2026-11-23: メディア別などのフォルダーの階層でも作れる。</summary>
    [RelayCommand]
    private async Task NewFolderAsync()
    {
        if (!IsFolderMode && CanCreateFolder)
        {
            await NewTreeFolderAsync();
            return;
        }
        if (!IsFolderMode || _location is not { IsDisk: true, Path.Length: > 0 } location)
        {
            StatusText = "新しいフォルダーは、フォルダー画面か、メディア別などのフォルダーの中で作れます";
            return;
        }
        await CreateDiskFolderAsync(location.Path);
    }

    /// <summary>
    /// PC のフォルダーの中に新しいフォルダーを作る（名前を聞く）。開いているフォルダーなら一覧で選び、
    /// 左のツリーにも出してその行を開く（2026-11-24 ユーザー指摘「サイドバー右クリックでフォルダ追加とかできない」「サイドバーに反映されない」）。
    /// </summary>
    private async Task CreateDiskFolderAsync(string parent)
    {
        var taken = await NamesInAsync(parent);
        var initial = UniqueFolderName(taken, "新しいフォルダー");
        var name = _dialogs.PromptText("新しいフォルダー", $"「{DiskName(parent)}」の中に作るフォルダーの名前", initial, "作る", [],
            text => NewFolderProblem(taken, text));
        if (name is null)
            return;
        var path = Path.Combine(parent, name.Trim());
        if (await _drives.QueryAsync(() => MakeNewFolder(path)) is { } error)
        {
            StatusText = $"フォルダーを作れませんでした: {error}";
            return;
        }
        if (_location is { IsDisk: true } here && SamePath(here.Path, parent))
        {
            await RereadFolderAsync();
            if (Items.OfType<FolderItem>().FirstOrDefault(f => string.Equals(f.Location.Path, path, StringComparison.OrdinalIgnoreCase)) is { } created)
                SelectedItem = created;
        }
        else
        {
            await RefreshDiskTreeAsync();
        }
        ExpandDiskTree(parent);
        StatusText = $"フォルダー「{name.Trim()}」を作りました";
    }

    /// <summary>フォルダーの中にあるものの名前（読めなければ空。作るときに理由が分かる）。</summary>
    private Task<IReadOnlySet<string>> NamesInAsync(string folder) => _drives.QueryAsync<IReadOnlySet<string>>(() =>
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return new HashSet<string>();
        }
    });

    /// <summary>新しいフォルダーを作る（作れなければ理由）。</summary>
    private static string? MakeNewFolder(string path)
    {
        try
        {
            if (Directory.Exists(path) || File.Exists(path))
                return "同じ名前のフォルダー・ファイルがあります";
            Directory.CreateDirectory(path);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return e.Message;
        }
    }

    /// <summary>作れない名前の理由（よければ null）。taken はそのフォルダーにある名前。</summary>
    internal static string? NewFolderProblem(IReadOnlySet<string> taken, string? text)
    {
        var name = text?.Trim() ?? "";
        if (name.Length == 0)
            return "名前を入れてください";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "\\ / : * ? \" < > | は名前に使えません";
        if (name is "." or ".." || name.EndsWith('.'))
            return "最後を「.」にはできません";
        return taken.Contains(name) ? "同じ名前のフォルダー・ファイルがあります" : null;
    }

    /// <summary>「新しいフォルダー」「新しいフォルダー (2)」…のうち、まだないもの。</summary>
    internal static string UniqueFolderName(IReadOnlySet<string> taken, string baseName)
    {
        var name = baseName;
        for (var n = 2; taken.Contains(name); n++)
            name = $"{baseName} ({n})";
        return name;
    }
}
