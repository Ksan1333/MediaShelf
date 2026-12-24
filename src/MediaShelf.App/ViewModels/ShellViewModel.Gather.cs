using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.App.ViewModels;

// ---- 今あるメディアのフォルダーを 1 か所に集める（2026-12-17 ユーザー決定「今あるファイルも 1 か所に集める」）----
// 大量の移動なので、必ず一覧を見せて選んでもらってから移す。同じドライブの中でフォルダーを丸ごと移すので、中身は書き直さない。
public sealed partial class ShellViewModel
{
    /// <summary>設定・メディア別の右クリックの「フォルダーを 1 か所に集める…」。</summary>
    [RelayCommand]
    private async Task GatherMediaFoldersAsync()
    {
        if (LibraryHomePath is not { } home)
            return;
        if (IsScanning)
        {
            StatusText = "走査中は移せません。走査が終わってから選んでください";
            return;
        }
        var roots = _roots;
        IReadOnlyList<GatherItem> plan;
        using (BeginLoading("メディアのフォルダーを調べています…"))
            plan = await Task.Run(() => _library.PlanGather(home, roots));
        if (plan.Count == 0)
        {
            StatusText = $"メディアのフォルダーは、もう全部「{home}」の中にあります";
            return;
        }
        if (_dialogs.ConfirmGather(home, plan) is { Count: > 0 } choices)
            await GatherAsync(choices);
    }

    internal async Task GatherAsync(IReadOnlyList<GatherChoice> choices)
    {
        var done = new List<(string From, string To)>();
        var errors = new List<string>();
        var (works, relinked, conflicts) = (0, 0, 0);
        var places = new List<string>();
        using (BeginLoading("フォルダーを移しています…"))
        {
            foreach (var choice in choices)
            {
                var item = choice.Item;
                if (choice.NewPlace is { } place)
                {
                    var result = await Task.Run(() => _library.RelinkFolder(item.From, place));
                    if (result.Error is { } wrong)
                    {
                        errors.Add($"{item.MediaNames}: {wrong}");
                        continue;
                    }
                    await MovedAsync(item.From, place);
                    places.Add(place);
                    (relinked, conflicts) = (relinked + result.Works, conflicts + result.Conflicts);
                    continue;
                }
                var moved = await Task.Run(() => _library.MoveFolderTree(item.From, item.To));
                if (moved.Error is { } error)
                {
                    errors.Add($"{item.MediaNames}: {error}");
                    continue;
                }
                await MovedAsync(item.From, item.To);
                works += moved.Works;
                done.Add((item.From, item.To));
            }
            await ReloadAsync();
        }
        _ = TakeInSavedAsync(places); // 「見つからない」だった作品を、読み直して見えるように戻す
        if (done.Count > 0)
            PushUndo(new UndoStep($"{done.Count} 個のフォルダーを集めた", "フォルダーを元の場所に戻しました", () => UngatherAsync(done)));
        List<string> texts = [];
        if (done.Count > 0)
            texts.Add($"{done.Count} 個のフォルダー（{works:N0} 件）を移しました");
        if (places.Count > 0)
            texts.Add($"{relinked:N0} 件の場所を直しました");
        if (conflicts > 0)
            texts.Add($"{conflicts:N0} 件は新しい場所にもう入っているので、そのままにしました");
        if (errors.Count > 0)
            texts.Add("できなかったもの：" + string.Join("、", errors));
        StatusText = string.Join("。", texts);
    }

    /// <summary>集めたフォルダーを、新しい順に元の場所へ戻す。戻せなかった理由を返す（null はすべて戻せた）。</summary>
    private async Task<string?> UngatherAsync(IReadOnlyList<(string From, string To)> done)
    {
        var errors = new List<string>();
        foreach (var (from, to) in done.Reverse())
        {
            if ((await Task.Run(() => _library.MoveFolderTree(to, from))).Error is { } error)
                errors.Add($"{to}: {error}");
            else
                await MovedAsync(to, from);
        }
        await ReloadAsync();
        return errors.Count == 0 ? null : string.Join("、", errors);
    }

    /// <summary>移した・名前を変えたフォルダーを指しているほかの記録（設定・集めるの保存の記録・指定した保存先）も付け替える。</summary>
    private async Task MovedAsync(string from, string to)
    {
        FollowMovedFolder(from, to, _roots, await Task.Run(_library.GetRoots));
        if (_dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return;
        try
        {
            await Task.Run(() => new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).RebaseSavedPaths(from, to));
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            MediaShelf.App.Collect.CrashLog.Write($"保存の記録を付け替えられません（{from} → {to}）: {ex.Message}");
        }
    }
}
