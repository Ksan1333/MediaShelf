using System.ComponentModel;
using System.IO;

namespace MediaShelf.App.ViewModels;

// ---- 場所をフォルダー画面で開く（2026-12-17 ユーザー希望「これもアプリのフォルダー画面で開くように」）----
// 「ファイルの場所を開く」「保存先を開く」「作者のフォルダーを開く」は、エクスプローラーではなく新しいタブのフォルダー画面で開く。
// 今見ている画面（ビューア・重複の一覧など）は元のタブに残る。同じフォルダーのタブがあれば、そちらへ移る。
public sealed partial class ShellViewModel
{
    /// <summary>ファイル・フォルダーの入っているフォルダーを開き、それを選ぶ。name は状態欄に出す名前。</summary>
    public void ShowPlaceOf(string path, string? name = null) => _shellOpen = ShowPlacesAsync([path], name ?? Path.GetFileName(path.TrimEnd('\\')), select: true);

    /// <summary>フォルダーを開く。</summary>
    public void ShowFolder(string path, string? name = null) => ShowFolders([path], name ?? DiskName(path));

    /// <summary>フォルダーを 1 つずつタブで開く（最初のものを前に出す）。</summary>
    private void ShowFolders(IReadOnlyList<string> paths, string name) => _shellOpen = ShowPlacesAsync(paths, name, select: false);

    private async Task ShowPlacesAsync(IReadOnlyList<string> paths, string name, bool select)
    {
        try
        {
            // 止まっている HDD は回り出すまで返らないので、あるかどうかは裏で確かめる
            var found = await _drives.QueryAsync(() => paths.Where(p => Directory.Exists(p) || (select && File.Exists(p))).ToList());
            if (found.Count == 0)
            {
                StatusText = select ? $"「{name}」が見つかりません" : $"「{name}」のフォルダーが見つかりません（ドライブが接続されていないかもしれません）";
                return;
            }
            await LeaveViewerOnlyAsync(); // ほかのアプリから開いた 1 枚だけの窓なら、ふつうの MediaShelf になってから
            foreach (var path in found.AsEnumerable().Reverse())
                OpenFolderTab(FolderLocation.OnDisk(select && Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : path), inPlace: false);
            StatusText = select ? $"「{name}」の場所を開きました" : $"「{name}」のフォルダーを開きました";
            if (select)
                await SelectOnDiskAsync(found[0]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            StatusText = $"開けませんでした: {ex.Message}";
        }
    }

    /// <summary>フォルダー画面の一覧から path を選び、見える位置までスクロールする。</summary>
    private async Task SelectOnDiskAsync(string path)
    {
        var place = _location;
        await FolderLoading;
        if (FindOnDisk(path) is null && _location == place)
        {
            // 前から開いていたタブ: 検索で隠れている・あとから増えたファイル
            SearchText = "";
            await RereadFolderAsync();
        }
        if (_location != place || FindOnDisk(path) is not { } item)
            return; // 待つ間にほかへ移った・隠しファイル
        SelectedItem = item;
        OnSelectionChanged();
        RevealItemRequested?.Invoke(item);
    }

    private GalleryItem? FindOnDisk(string path)
    {
        path = path.TrimEnd('\\');
        return Items.FirstOrDefault(i => i switch
        {
            FolderItem { Location.IsDisk: true } folder => string.Equals(folder.Location.Path.TrimEnd('\\'), path, StringComparison.OrdinalIgnoreCase),
            WorkRow { IsDiskFile: true } file => string.Equals(file.Work.SourcePath, path, StringComparison.OrdinalIgnoreCase),
            _ => false,
        });
    }
}
