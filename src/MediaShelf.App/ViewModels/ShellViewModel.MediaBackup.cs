using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// v0.63.0（2026-11-04 ユーザー決定: バックアップはメディアの対象フォルダーごと）: メディアの「変える…」で、対象フォルダーごとに
/// 写し先（同じ構成で写しを置くフォルダー）を選ぶ。動画と音声を別のドライブへ写せる。中のフォルダーに写し先があれば、そちらを使う。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>今の写し先（開いたときに 1 回読む）から、対象フォルダーの写し先の説明を作る。</summary>
    private Func<MediaFolder, MediaBackupInfo> BackupDescriber()
    {
        var pairs = _library.GetBackupPairs();
        var places = pairs.ToDictionary(p => p, p => _library.BackupFolderOf(p));
        return folder =>
        {
            if (IsPendingFolder(folder))
                return new MediaBackupInfo("写しなし", false);
            if (LibraryService.PairFor(pairs, folder.RootId, folder.RelativePath) is not { } pair)
                return new MediaBackupInfo("写しなし", false);
            var (path, reason) = places[pair];
            var place = (path ?? pair.RelativePath) + (reason is null ? "" : $"（{reason}）");
            var own = Data.CatalogStore.PathKey(pair.SourcePath) == Data.CatalogStore.PathKey(folder.RelativePath);
            return own
                ? new MediaBackupInfo($"写し先: {place}", true)
                : new MediaBackupInfo($"写し先: 上の「{DescribeMediaFolder(new MediaFolder(pair.RootId, pair.SourcePath))}」の写し先 {place} の中", false);
        };
    }

    private string? PickBackupFolder(MediaFolder folder) =>
        _dialogs.PickFolder($"「{DescribeMediaFolder(folder)}」の写し先（同じ構成で写しを置くフォルダー。別のドライブなど）");

    /// <summary>
    /// 変えた写し先を登録する・外す（対象フォルダーは登録したあとの場所）。うまくいかなかったものは理由を返す。
    /// </summary>
    private async Task<IReadOnlyList<string>> ApplyMediaBackupsAsync(IReadOnlyDictionary<MediaFolder, string?> backups)
    {
        var roots = _library.GetRoots().ToDictionary(r => r.Root.Id, r => r.Root);
        var errors = new List<string>();
        foreach (var (folder, path) in backups)
        {
            if (!roots.TryGetValue(folder.RootId, out var root))
                continue;
            var error = await Task.Run(() =>
            {
                if (path is not null)
                    return _library.SetBackupPair(root, folder.RelativePath, path);
                _library.RemoveBackupPair(root.Id, folder.RelativePath);
                return null;
            });
            if (error is not null)
                errors.Add($"「{DescribeMediaFolder(folder)}」の写し先: {error}");
        }
        return errors;
    }
}
