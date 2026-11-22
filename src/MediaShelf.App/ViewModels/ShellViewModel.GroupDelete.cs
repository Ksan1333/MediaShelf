using System.IO;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- グループをまとめて削除する（2026-11-23 ユーザー希望「ファンのグループを右クリックして削除できるようにしたい（アーティストごととか）」）----
// グループのカード（フォルダーの階層のフォルダー・作家ごとのまとまり）の右クリックと、見出し（新着の整理のファンサイトの作者など）の右クリックに「ごみ箱へ」。
// 中の作品をふつうの削除と同じく確認なしでごみ箱へ移し（Ctrl+Z で戻せる。保管フォルダーの作品は移さない）、空になった作品の親フォルダー（作者のフォルダー）は消す。
public sealed partial class ShellViewModel
{
    /// <summary>見出しの右クリックのメニューの文（「「名前」の 3 件をごみ箱へ」）。</summary>
    public static string GroupDeleteText(GroupHeaderRow header) => $"「{header.Label}」の {header.Count:N0} 件をごみ箱へ";

    /// <summary>グループのカードの右クリックの「ごみ箱へ」: 選んだグループの中の作品をまとめて。</summary>
    [RelayCommand]
    private Task DeleteSelectedGroupsAsync() => DeleteGroupWorksAsync(WorksInSelectedGroups());

    /// <summary>見出しの右クリックの「ごみ箱へ」: その見出しの下の作品をまとめて。</summary>
    [RelayCommand]
    private Task DeleteHeaderGroupAsync(GroupHeaderRow? header) =>
        header is null ? Task.CompletedTask : DeleteGroupWorksAsync([.. Works.Where(w => w.GroupLabel == header.Label)]);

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
