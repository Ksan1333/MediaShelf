using System.IO;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- グループをまとめて削除する（2026-11-23 ユーザー希望「ファンのグループを右クリックして削除できるようにしたい（アーティストごととか）」）----
// まとまりの右クリック（CardMenu。グループのカード・見出し・作者・タグなど）の「ごみ箱へ」（ShellViewModel.CardMenu の DeleteCard）。
// 中の作品をふつうの削除と同じく確認なしでごみ箱へ移し（Ctrl+Z で戻せる。保管フォルダーの作品は移さない）、空になった作品の親フォルダー（作者のフォルダー）は消す。
public sealed partial class ShellViewModel
{
    /// <summary>
    /// Delete キー: 選んだグループのカード（メディア・作者・フォルダーのカード。複数選択ならすべて）の中の作品をごみ箱へ
    /// （2026-11-24 ユーザー指摘「新着を整理で削除できない」。前はカードを選んで Delete を押しても何も起きなかった。右クリックの「ごみ箱へ」と同じ）。
    /// </summary>
    [RelayCommand]
    private Task DeleteSelectedGroupsAsync() => DeleteGroupWorksAsync(WorksInSelectedGroups());

    private async Task DeleteGroupWorksAsync(IReadOnlyList<WorkRow> works)
    {
        if (works.Count == 0 || IsScanning)
        {
            if (IsScanning)
                StatusText = "走査中は削除できません。走査が終わってからもう一度押してください";
            return;
        }
        // 作品の親フォルダー（作者のフォルダー）。消したあと空になっていたら消す（作品を戻すとフォルダーも戻る）
        var parents = works.Where(w => !IsLoose(w.Work)).Select(w => FullPathOf(w) is { } full ? Path.GetDirectoryName(full) : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var protectedFolders = _roots.Select(r => r.CurrentPath).OfType<string>().Select(Path.TrimEndingDirectorySeparator)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (await PrepareDeleteAsync(works) is not { } change)
            return;
        await change.Run();
        await Task.Run(() =>
        {
            using var own = _library.OwnChanges.Begin();
            foreach (var parent in parents)
                RemoveIfEmpty(parent, protectedFolders);
        });
    }

    /// <summary>空のフォルダーなら消す（登録したフォルダーそのもの・@tmp・中に何かあるフォルダーは消さない）。</summary>
    private static void RemoveIfEmpty(string folder, IReadOnlySet<string> keep)
    {
        var path = Path.TrimEndingDirectorySeparator(folder);
        if (keep.Contains(path) || string.Equals(Path.GetFileName(path), Core.Catalog.FolderPolicyResolver.TempFolderName, StringComparison.OrdinalIgnoreCase))
            return;
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 消せなくても作品は消えている（空のフォルダーが残るだけ）
        }
    }
}
