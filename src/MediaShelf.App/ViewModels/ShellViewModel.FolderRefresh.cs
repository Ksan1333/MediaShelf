using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// フォルダーを開いたら、そのフォルダーの中身が変わっていないかを見て、変わっていればそのフォルダーだけを走査し直す
// （2026-11-13 ユーザー希望「いちいち走査しないと最新のデータを取れないの変な気がする。そのフォルダを開いたら ls した結果を最新にするってだけでもできないんだろうか」）。
// 変わっていなければ直下の一覧を 1 回読むだけ。
public sealed partial class ShellViewModel
{
    private FolderFreshness? _freshness;

    /// <summary>フォルダーを開いたら中身の変化を読むか（アプリでだけ true。テスト・見本の画面ではディスクを読まない）。</summary>
    public bool RefreshFoldersOnOpen { get; init; }

    /// <summary>見ている途中のフォルダー（同じフォルダーを重ねて見ない）。</summary>
    private string? _checkingFolder;

    /// <summary>次の走査が、開いたフォルダーの自動の読み直しか（状態欄の文言を変える）。</summary>
    private string? _autoRefreshName;

    private FolderFreshness Freshness => _freshness ??= new FolderFreshness(
        _dataDirectory is { Length: > 0 } dir ? Path.Combine(dir, "folder-checks.json") : null);

    /// <summary>フォルダーの画面で、開いているフォルダーの中身が変わっていたら、そのフォルダーだけを走査し直す。</summary>
    private async Task RefreshOpenFolderAsync()
    {
        // 2026-11-13: フォルダー画面は PC のフォルダーを見るので、登録したフォルダーの中を開いたときだけライブラリを読み直す
        if (!RefreshFoldersOnOpen || !IsFolderMode || IsScanning || !_location.IsDisk || LibraryLocationOf(_location.Path) is not { RootId: { } rootId } library
            || _roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath } root)
            return;
        var folder = library.Path;
        var key = rootId + "|" + folder;
        if (_checkingFolder == key)
            return;
        _checkingFolder = key;
        try
        {
            var absolute = folder.Length == 0 ? rootPath : Path.Combine(rootPath, folder);
            var children = LibraryChildren(rootId, folder);
            var (listing, stale) = await Task.Run(() =>
            {
                var read = FolderFreshness.Read(absolute);
                return (read, read is not null && Freshness.IsStale(key, read, root.Root.LastScanAt, children));
            });
            if (listing is null)
                return;
            if (!stale)
            {
                await Task.Run(() => Freshness.Remember(key, listing));
                return;
            }
            if (IsScanning)
                return; // ほかの走査が始まった（次に開いたときに見る）
            var leaf = Path.GetFileName(folder);
            _autoRefreshName = leaf.Length > 0 ? leaf : root.Root.DisplayName;
            _scanOnly = [rootId];
            _scanFolders = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [rootId] = [folder] };
            await ScanAllCommand.ExecuteAsync(null);
            // 走査のあとの一覧を覚える（走査を中止したときは覚えない。次に開いたときにまた見る）
            if (!StatusText.StartsWith("走査を中止", StringComparison.Ordinal) && await Task.Run(() => FolderFreshness.Read(absolute)) is { } after)
                await Task.Run(() => Freshness.Remember(key, after));
        }
        finally
        {
            _checkingFolder = null;
        }
    }

    /// <summary>ライブラリにある、このフォルダーの直下の名前（作品のファイル・フォルダーの名前の頭）。</summary>
    private HashSet<string> LibraryChildren(string rootId, string folder)
    {
        var prefix = folder.Length == 0 ? "" : folder.TrimEnd('\\') + "\\";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var work in _allWorks)
        {
            if (work.RootId != rootId || !work.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || work.SourcePath.Length <= prefix.Length)
                continue;
            var rest = work.SourcePath[prefix.Length..];
            var slash = rest.IndexOf('\\');
            names.Add(slash < 0 ? rest : rest[..slash]);
        }
        return names;
    }
}
