using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>設定の画面の「ライブラリから解除した作品」の 1 行。</summary>
public sealed class ExcludedRow(ExcludedWork excluded, string rootName)
{
    public ExcludedWork Excluded { get; } = excluded;

    public string Title => Excluded.Title;

    public string PathText { get; } = rootName + "\\" + excluded.SourcePath;

    public string DateText => Excluded.ExcludedAtUtc.ToLocalTime().ToString("yyyy/MM/dd HH:mm");
}

// P3-3: 受信箱の R（年齢区分）・1 件ずつ大きく見るプレビュー、完全削除（設定で許可したときだけ）、
// 「ライブラリから解除」（ファイルは残す）。v0.79.0 で計画の行の作者の入力はなくした（年齢区分は v0.79.0 で外し、v0.80.0 でユーザー希望により戻した）。
public sealed partial class ShellViewModel
{
    // 2026-11-21: 手で決めない項目は、AI が決めた区分（なければフォルダーの既定）を使うので「AI・フォルダーに従う」
    private static readonly string[] AgeOptions = ["AI・フォルダーに従う", "未分類", "一般", "R15", "R18"];
    private static readonly string?[] AgeValues = ["inherit", "unrated", "general", "r15", "r18"];

    /// <summary>受信箱: 選んだ作品を右に大きく出す（1 件ずつ確認する表示）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInboxPreview), nameof(InboxPreviewText), nameof(ShowDetailPane))]
    public partial bool IsInboxPreview { get; set; }

    public bool ShowInboxPreview => IsInboxPage && IsInboxPreview;

    public string InboxPreviewText => IsInboxPreview ? "大きく表示をやめる" : "大きく表示";

    partial void OnIsInboxPreviewChanged(bool value) => SaveSettings();

    /// <summary>設定: アプリ内の完全削除を許可する（§5.13。既定は許可しない）。</summary>
    [ObservableProperty]
    public partial bool AllowPermanentDelete { get; set; }

    partial void OnAllowPermanentDeleteChanged(bool value)
    {
        SaveSettings();
        PermanentDeleteCommand.NotifyCanExecuteChanged();
    }

    /// <summary>設定の画面: ライブラリから解除した作品。</summary>
    public ObservableCollection<ExcludedRow> ExcludedWorks { get; } = [];

    public bool HasExcludedWorks => ExcludedWorks.Count > 0;

    public bool HasNoExcludedWorks => ExcludedWorks.Count == 0;

    [RelayCommand]
    private void ToggleInboxPreview() => IsInboxPreview = !IsInboxPreview;

    /// <summary>受信箱の R: 年齢区分を選んで付ける（複数選択中はまとめて）。</summary>
    [RelayCommand]
    private async Task ChooseAgeRatingAsync()
    {
        var targets = TargetsOf(null);
        if (targets.Count == 0)
            return;
        var first = targets[0].Work;
        var current = !first.AgeRatingIsManual ? AgeOptions[0] : AgeLabels.For(first.AgeRating);
        var label = targets.Count > 1 ? $"{targets.Count:N0} 件" : $"「{targets[0].Title}」";
        var choice = _dialogs.Choose($"{label}の年齢区分",
            "選んだ年齢区分は再走査でも消えません。「AI・フォルダーに従う」で手で決めた区分をやめ、AI が決めた区分（なければフォルダーの既定）に戻します。",
            AgeOptions, AgeOptions.Contains(current) ? current : AgeOptions[0], "決定");
        if (choice is null)
            return;
        await SetWorkAgeRatingAsync(AgeValues[Array.IndexOf(AgeOptions, choice)]);
    }

    /// <summary>
    /// 右クリックの「完全に削除…」（Shift+Delete）。設定で許可したときだけ使える。ごみ箱を通さないので元に戻せない。
    /// 確認の画面に件数・容量を出す。保管フォルダーの作品は消さない。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPermanentDelete))]
    private async Task PermanentDeleteAsync(WorkRow? row)
    {
        if (IsBesideViewer)
        {
            await ChangeBesideViewerAsync(TargetsOf(row), PreparePermanentDeleteAsync); // 2026-11-22: ギャラリーと並べた左のギャラリーから
            return;
        }
        if (await PreparePermanentDeleteAsync(TargetsOf(row)) is { } change)
            await change.Run();
    }

    /// <summary>完全削除の計画を作って確認する（取り消した・消せる作品がないときは null）。ファイルを変えるのは Run。</summary>
    private async Task<PreparedChange?> PreparePermanentDeleteAsync(IReadOnlyList<WorkRow> requested)
    {
        if (!AllowPermanentDelete)
            return null;
        var targets = requested.Where(t => !t.Work.IsKept).ToList();
        if (targets.Count == 0)
        {
            StatusText = "保管フォルダーの作品は削除しません";
            return null;
        }
        var roots = _roots;
        var plans = await Task.Run(() => targets.Select(r => (Row: r, Plan: _library.PlanPermanentDelete(r.Work, roots))).ToList());
        var ready = plans.Where(p => p.Plan.IsValid).ToList();
        if (ready.Count == 0)
        {
            StatusText = $"削除できる作品がありません（「{plans[0].Row.Title}」: {plans[0].Plan.Error}）";
            return null;
        }
        var items = ready.Sum(p => p.Plan.Paths.Count);
        var size = WorkRow.FormatSize(ready.Sum(p => p.Plan.TotalBytes));
        var message = (ready.Count == 1 ? $"「{ready[0].Row.Title}」" : $"{ready.Count:N0} 件の作品") +
            $"を完全に削除します（{items:N0} 項目・{size}）。ごみ箱には入らず、元に戻せません。";
        var skipped = plans.Where(p => !p.Plan.IsValid).ToList();
        if (skipped.Count > 0)
            message += $"削除できない {skipped.Count:N0} 件は除きます。";
        if (!_dialogs.Confirm("完全に削除", message, [.. ready.SelectMany(p => p.Plan.Paths), .. skipped.Select(p => $"（削除しない）{p.Row.Title}: {p.Plan.Error}")],
                "完全に削除"))
            return null;

        return new PreparedChange([.. ready.Select(p => p.Row)], async () =>
        {
            var results = await Task.Run(() => ready.Select(p => (p.Row, p.Plan, Error: _library.PermanentDelete(p.Row.Work, p.Plan))).ToList());
            var failed = results.Where(r => r.Error is not null).ToList();
            var removed = results.Where(r => r.Error is null).Select(r => r.Row).ToList();
            StatusText = failed.Count == 0
                ? $"{removed.Count:N0} 件を完全に削除しました"
                : $"{removed.Count:N0} 件を完全に削除しました。{failed.Count:N0} 件は削除できませんでした（「{failed[0].Row.Title}」: {failed[0].Error}）";
            if (SelectedWork is { } selected && removed.Contains(selected))
                SelectedWork = null;
            ForgetDiskPaths([.. results.Where(r => r.Error is null).SelectMany(r => r.Plan.Paths.Select(p => Path.Combine(r.Plan.RootPath, p)))]);
            if (failed.Count > 0)
                await ReloadAsync();
            else
                await RemoveWorksAsync(removed.Select(r => r.Work.Id).ToHashSet());
        });
    }

    private bool CanPermanentDelete(WorkRow? row) => AllowPermanentDelete && !IsScanning && TargetsOf(row).Any(t => !t.Work.IsKept);

    /// <summary>右クリックの「ライブラリから解除」: 一覧から外し、再走査でも取り込まない。ファイルは消さない（設定の画面から戻せる）。</summary>
    [RelayCommand]
    private async Task ExcludeFromLibraryAsync(WorkRow? row)
    {
        if (IsBesideViewer)
        {
            // 2026-11-22: ギャラリーと並べた左のギャラリーから。見ている作品なら、ビューアの帯と同じく先に次の作品を開く
            await RunViewedChangeAsync(PrepareExclude(TargetsOf(row)));
            RebindViewedRows();
            return;
        }
        if (PrepareExclude(TargetsOf(row)) is { } change)
            await change.Run();
    }

    /// <summary>ライブラリからの解除を確認する（取り消したら null）。</summary>
    private PreparedChange? PrepareExclude(IReadOnlyList<WorkRow> targets)
    {
        if (targets.Count == 0)
            return null;
        var label = targets.Count > 1 ? $"{targets.Count:N0} 件の作品" : $"「{targets[0].Title}」";
        if (!_dialogs.Confirm("ライブラリから解除", $"{label}をライブラリから外します。ファイルは消えません。再走査しても一覧に出しません。" +
                "付けたタグ・お気に入り・続きの位置は消えます。設定の画面の「ライブラリから解除した作品」から戻せます。", [], "解除"))
            return null;
        return new PreparedChange(targets, async () =>
        {
            var next = FirstIndexOf(targets.Select(t => t.Work.Id).ToHashSet());
            var works = targets.Select(t => t.Work).ToList();
            await Task.Run(() => _library.ExcludeWorks(works));
            StatusText = $"{label}をライブラリから解除しました（ファイルはそのままです）";
            if (SelectedWork is { } selected && targets.Contains(selected))
                SelectedWork = null;
            await RemoveWorksAsync(works.Select(w => w.Id).ToHashSet());
            SelectNextAfterRemoval(next);
            await LoadExcludedAsync();
        });
    }

    /// <summary>設定の画面: 解除を取り消す（次の走査でまた取り込む）。</summary>
    [RelayCommand]
    private async Task RestoreExcludedAsync(ExcludedRow? row)
    {
        if (row is null)
            return;
        await Task.Run(() => _library.RestoreExcludedWork(row.Excluded));
        StatusText = $"「{row.Title}」をライブラリに戻します（次の走査で一覧に出ます）";
        await LoadExcludedAsync();
    }

    private async Task LoadExcludedAsync() => FillExcluded(await Task.Run(_library.GetExcludedWorks));

    /// <summary>同期で読む（画面書き出し用）。</summary>
    public void LoadExcluded() => FillExcluded(_library.GetExcludedWorks());

    private void FillExcluded(IReadOnlyList<ExcludedWork> list)
    {
        ExcludedWorks.Clear();
        foreach (var excluded in list)
            ExcludedWorks.Add(new ExcludedRow(excluded, _roots.FirstOrDefault(r => r.Root.Id == excluded.RootId)?.Root.DisplayName ?? "?"));
        OnPropertyChanged(nameof(HasExcludedWorks));
        OnPropertyChanged(nameof(HasNoExcludedWorks));
    }
}
