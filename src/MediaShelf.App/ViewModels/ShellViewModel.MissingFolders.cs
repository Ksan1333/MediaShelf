using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

// ---- なくなったフォルダーを直す（2026-12-17 ユーザー希望「ルートなし系どうにかならない？」。LibraryService.MissingFolders.cs）----
public sealed partial class ShellViewModel
{
    /// <summary>一覧に出す作品の元（テスト用）。</summary>
    internal IReadOnlyList<MediaShelf.Core.Catalog.WorkSummary> LibraryWorks => _allWorks;

    /// <summary>ドライブはつながっているのに見つからない登録のフォルダーがある（お手入れのいちばん上に知らせを出す）。</summary>
    public bool HasMissingFolders => _roots.Any(r => r.State == RootState.Missing);

    public string MissingFoldersText => $"見つからないフォルダーがあります（{_roots.Count(r => r.State == RootState.Missing):N0} 個。中の作品は一覧に出していません）";

    /// <summary>前に知らせた、見つからないフォルダー。</summary>
    private HashSet<string> _toldMissing = [];

    /// <summary>登録のフォルダーを読み直した: 知らせを出し直し、新しくなくなったものは状態欄でも伝える。</summary>
    private void MissingFoldersChanged()
    {
        OnPropertyChanged(nameof(HasMissingFolders));
        OnPropertyChanged(nameof(MissingFoldersText));
        var missing = _roots.Where(r => r.State == RootState.Missing).ToDictionary(r => r.Root.Id, r => r.Root.DisplayName);
        if (missing.Where(m => !_toldMissing.Contains(m.Key)).Select(m => m.Value).ToList() is { Count: > 0 } names)
            StatusText = $"「{names[0]}」{(names.Count > 1 ? $"など {names.Count:N0} 個のフォルダー" : "")}が見つからないので、中の作品を一覧から外しています。「お手入れ」で直せます";
        _toldMissing = [.. missing.Keys];
    }

    /// <summary>お手入れの「見つからないフォルダーがあります」: 一覧を出し、今の場所に直すか、記録を消すかを選んでもらう。</summary>
    [RelayCommand]
    private async Task FixMissingFoldersAsync()
    {
        if (IsScanning)
        {
            StatusText = "走査中は直せません。走査が終わってから選んでください";
            return;
        }
        IReadOnlyList<MissingFolder> folders;
        using (BeginLoading("今の場所を探しています…"))
            folders = await Task.Run(_library.FindMissingFolders);
        if (folders.Count == 0)
        {
            await ReloadAsync(); // 開いているあいだに戻っていた
            StatusText = "見つからないフォルダーは、もうありません";
            return;
        }
        if (_dialogs.ConfirmMissingFolders(folders) is not { Count: > 0 } choices)
            return;

        var removed = 0;
        foreach (var folder in choices.Where(c => c.NewPlace is null).Select(c => c.Folder))
        {
            if (await Task.Run(() => Directory.Exists(folder.Path)))
                continue; // 選んでいるあいだに戻ったものは消さない
            await Task.Run(() => _library.RemoveRoot(folder.RootId));
            ForgetRoot(folder.RootId);
            removed++;
        }
        List<GatherChoice> moved = [.. choices.Where(c => c.NewPlace is not null)
            .Select(c => new GatherChoice(new GatherItem(c.Folder.Name, c.Folder.RootId, "", c.Folder.Path, "", c.Folder.Works, GatherState.Missing), c.NewPlace))];
        if (moved.Count > 0)
            await GatherAsync(moved);
        else
            await ReloadAsync();
        if (removed > 0)
            StatusText = (moved.Count > 0 ? StatusText + "。" : "") + $"{removed:N0} 個のフォルダーの記録を消しました";
    }

    /// <summary>登録を外したフォルダーを、走査の待ちと最近使った入れる先からも除く。</summary>
    private void ForgetRoot(string rootId)
    {
        if (_pendingRescans.Remove(rootId) | _recentDestinations.RemoveAll(r => r.RootId == rootId) > 0)
            SaveSettings();
    }
}
