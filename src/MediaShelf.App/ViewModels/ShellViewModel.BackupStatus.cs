using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の先頭に出す今の状態。</summary>
public sealed record BackupState(string Title, string Detail, bool NeedsAttention);

// v1.8.0（2026-11-09 ユーザー指摘「バックアップの UIUX がわかりにくすぎる」）: 画面の先頭で今の状態と次にすることが分かるようにした。
// 中身を比べるまで「揃っている」とは言えないので、分かっていること（待っている作業・失敗・つながっていない先）だけを書く。
public sealed partial class ShellViewModel
{
    /// <summary>登録の数と作業の数から、画面の先頭の文を決める。先に手当てが要るものから出す。</summary>
    public static BackupState DescribeBackup(int pairs, int mirrors, int failed, int waiting, int offline)
    {
        if (pairs + mirrors == 0)
            return new("バックアップ先がまだありません", "下の「自動でバックアップ」か「完全バックアップ」から、バックアップ先を決めてください。", true);
        if (failed > 0)
            return new($"{failed:N0} 件を処理できませんでした", "下の一覧で理由を確かめて、「試し直す」を押してください。", true);
        if (offline > 0)
            return new($"{offline:N0} 件のバックアップ先がつながっていません", "ドライブをつないでください。つなぐまで、その分の作業は待っています。", true);
        var counts = (pairs > 0 ? $"自動 {pairs:N0} フォルダー" : "") + (pairs > 0 && mirrors > 0 ? "・" : "") + (mirrors > 0 ? $"完全バックアップ {mirrors:N0} 組" : "");
        return waiting > 0
            ? new($"{waiting:N0} 件が順番を待っています", $"自動で行います（{counts}）。", false)
            : new("待っている作業はありません", $"{counts} を登録しています。全体を確かめるときは「すべてバックアップ」を押してください。", false);
    }

    private BackupState CurrentBackupState => DescribeBackup(BackupRoots.Count, Mirrors.Count,
        BackupTasks.Count(t => t.IsFailed) + BackupDeletions.Count(d => d.IsFailed),
        BackupTasks.Count(t => !t.IsFailed),
        BackupRoots.Count(r => !r.IsConnected) + Mirrors.Count(m => !m.IsConnected));

    public string BackupStateTitle => CurrentBackupState.Title;

    public string BackupStateDetail => CurrentBackupState.Detail;

    public bool BackupNeedsAttention => CurrentBackupState.NeedsAttention;

    /// <summary>1 つの組の最後の実行（2026-11-09 ユーザー希望「バックアップをいつ実行したかわかるようにしてほしい」）。</summary>
    public static string DescribeRun(BackupRun? run, DateTime nowUtc)
    {
        if (run is null)
            return "実行の記録はまだありません";
        var result = run.State switch
        {
            BackupRun.Partial => "・一部できませんでした",
            BackupRun.Cancelled => "・中止しました",
            _ => "",
        };
        return $"最後の実行: {run.AtUtc.ToLocalTime():yyyy/MM/dd HH:mm}（{Ago(nowUtc - run.AtUtc)}{result}）";
    }

    /// <summary>画面の先頭の文: いちばん新しい実行と、記録のない組の数。組がなければ空。</summary>
    public static string DescribeLastRun(IReadOnlyList<BackupRun?> runs, DateTime nowUtc)
    {
        if (runs.Count == 0)
            return "";
        var latest = runs.OfType<BackupRun>().MaxBy(r => r.AtUtc);
        var without = runs.Count(r => r is null);
        return DescribeRun(latest, nowUtc) + (latest is not null && without > 0 ? $"　記録のないもの {without:N0} 件" : "");
    }

    private static string Ago(TimeSpan elapsed) =>
        elapsed.TotalMinutes < 1 ? "たった今"
        : elapsed.TotalHours < 1 ? $"{(int)elapsed.TotalMinutes} 分前"
        : elapsed.TotalDays < 1 ? $"{(int)elapsed.TotalHours} 時間前"
        : $"{(int)elapsed.TotalDays:N0} 日前";

    public string BackupLastRunText => DescribeLastRun(BackupRoots.Select(r => r.LastRun).Concat(Mirrors.Select(m => m.LastRun)).ToList(), DateTime.UtcNow);

    public bool HasBackupLastRunText => BackupRoots.Count + Mirrors.Count > 0;

    public bool HasBackupFailures => BackupTasks.Any(t => t.IsFailed) || BackupDeletions.Any(d => d.IsFailed);

    public bool HasBackupWaiting => BackupTasks.Any(t => !t.IsFailed);

    public bool HasManyMirrors => Mirrors.Count > 1;

    public bool HasBackupRoots => BackupRoots.Count > 0;

    public string BackupTasksHeading => $"未完了の作業（{BackupTasks.Count:N0} 件）";

    public string BackupDeletionsHeading => $"消す予定（{BackupDeletions.Count:N0} 件）";

    /// <summary>消す予定の説明。いつ消えるかを、一覧を開かなくても分かるようにする。</summary>
    public string BackupDeletionsNote
    {
        get
        {
            if (BackupDeletions.Count == 0)
                return "";
            var next = BackupDeletions.Min(d => d.Deletion.DueAtUtc).ToLocalTime();
            var failed = BackupDeletions.Count(d => d.IsFailed);
            return $"元のフォルダーから消したもののコピーです。いちばん早いものは {next:yyyy/MM/dd} 以降にバックアップ先のごみ箱へ移します。"
                + (failed > 0 ? $"うち {failed:N0} 件は失敗しています。" : "")
                + "残したいものは一覧で取り消せます。";
        }
    }

    /// <summary>消す予定の一覧を開いているか（件数が多くなるので、既定は閉じておく）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackupDeletionsToggleText))]
    public partial bool IsBackupDeletionsOpen { get; set; }

    public string BackupDeletionsToggleText => IsBackupDeletionsOpen ? "一覧を閉じる" : "一覧を見る";

    [RelayCommand]
    private void ToggleBackupDeletions() => IsBackupDeletionsOpen = !IsBackupDeletionsOpen;

    /// <summary>自動の行の右クリック「今すぐ揃える…」。</summary>
    [RelayCommand]
    private Task SyncBackupPairAsync(BackupRootRow? row) => row is null ? Task.CompletedTask : SyncBackupsAsync([row.Pair]);

    /// <summary>「バックアップ先を選ぶ…」: 選ぶ場所（設定のメディアの歯車）を開く。</summary>
    [RelayCommand]
    private void OpenBackupSettings()
    {
        SelectedNav = _nav.First(n => n.Label == "設定");
        SettingsSection = "メディア";
        StatusText = "メディアの歯車 →「フォルダー」の「バックアップ先…」で選びます";
    }

    private void RaiseBackupState()
    {
        foreach (var name in new[]
                 {
                     nameof(BackupStateTitle), nameof(BackupStateDetail), nameof(BackupNeedsAttention), nameof(BackupLastRunText), nameof(HasBackupLastRunText), nameof(HasBackupFailures), nameof(HasBackupWaiting), nameof(HasManyMirrors),
                     nameof(HasBackupRoots), nameof(BackupTasksHeading), nameof(BackupDeletionsHeading), nameof(BackupDeletionsNote),
                 })
            OnPropertyChanged(name);
    }
}
