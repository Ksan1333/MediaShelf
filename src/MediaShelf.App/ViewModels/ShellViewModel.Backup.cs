using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>設定の画面の「バックアップ先」の 1 行（ルートごと）。</summary>
public sealed class BackupRootRow(RootRecord root, BackupPair? pair, string backupText, string stateText)
{
    public RootRecord Root { get; } = root;

    public BackupPair? Pair { get; } = pair;

    public string Name => Root.DisplayName;

    public string BackupText { get; } = backupText;

    public string StateText { get; } = stateText;

    public bool HasPair => Pair is not null;

    public string SetText => Pair is null ? "バックアップ先を選ぶ…" : "変更…";
}

/// <summary>整理の画面の「バックアップへの反映」の 1 行。</summary>
public sealed class BackupTaskRow(BackupTask task, string summary)
{
    public BackupTask Task { get; } = task;

    public string Summary { get; } = summary;

    public bool IsFailed => Task.State == "failed";

    public string StateText => IsFailed ? "失敗" : "待機中";

    public string Detail => Task.Error ?? "";
}

/// <summary>整理の画面の「バックアップ削除予定」の 1 行。</summary>
public sealed class BackupDeletionRow(PendingBackupDeletion deletion, string rootName)
{
    public PendingBackupDeletion Deletion { get; } = deletion;

    public string PathText { get; } = rootName + "\\" + deletion.RelativePath;

    public string DueText => $"{Deletion.DueAtUtc.ToLocalTime():yyyy/MM/dd HH:mm} 以降"
        + (Deletion.State == "failed" ? "（失敗）" : "");

    public string Detail => Deletion.Error ?? $"{Deletion.DeletedAtUtc.ToLocalTime():yyyy/MM/dd} に保管先で削除";
}

// P4-2: バックアップ（D:）連動（§5.12）。ルートごとにバックアップ先を登録し、移動・名前の変更をバックアップ側へ反映する。
// 未接続なら待たせて、起動時・走査のあと・整理の実行のあと・「今すぐ反映」で行う。
// 保管先で削除したものは、バックアップ側では N 日後（既定 7 日）にごみ箱へ移す（設定で許可したときだけ完全削除）。
public sealed partial class ShellViewModel
{
    public static IReadOnlyList<int> BackupDayOptions { get; } = [1, 3, 7, 14, 30];

    private bool _backupRunning;

    /// <summary>設定: 保管先で削除したものを、バックアップ側で何日後に消すか（既定 7 日）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BackupDaysLabel))]
    public partial int BackupDeleteAfterDays { get; set; } = 7;

    partial void OnBackupDeleteAfterDaysChanged(int value)
    {
        if (_library is not null) // 画面の配置だけを試すテストでは null
            _library.BackupDeleteAfterDays = value;
        SaveSettings();
    }

    public string BackupDaysLabel => $"今の設定: 削除の {BackupDeleteAfterDays} 日後（これから削除するものから）";

    [RelayCommand]
    private void SetBackupDays(string? days)
    {
        if (int.TryParse(days, out var value) && BackupDayOptions.Contains(value))
            BackupDeleteAfterDays = value;
    }

    /// <summary>設定: 期限が来たバックアップ側のコピーを、ごみ箱を通さずに完全に削除する（既定は許可しない）。</summary>
    [ObservableProperty]
    public partial bool BackupPermanentDelete { get; set; }

    partial void OnBackupPermanentDeleteChanged(bool value)
    {
        if (_library is not null)
            _library.BackupPermanentDelete = value;
        SaveSettings();
    }

    /// <summary>設定の画面: ルートごとのバックアップ先。</summary>
    public ObservableCollection<BackupRootRow> BackupRoots { get; } = [];

    /// <summary>整理の画面: バックアップへの反映（待っているもの・失敗したもの）。</summary>
    public ObservableCollection<BackupTaskRow> BackupTasks { get; } = [];

    /// <summary>整理の画面: バックアップ削除予定。</summary>
    public ObservableCollection<BackupDeletionRow> BackupDeletions { get; } = [];

    public bool HasBackupTasks => BackupTasks.Count > 0;

    public bool HasBackupDeletions => BackupDeletions.Count > 0;

    public bool HasBackupWork => HasBackupTasks || HasBackupDeletions;

    public bool HasNoBackupWork => !HasBackupWork;

    /// <summary>設定の画面・整理の画面を開いたときに読む。</summary>
    private async Task LoadBackupsAsync()
    {
        // あとから始めた読み込みが先に済んだら、古い結果では上書きしない
        var load = Interlocked.Increment(ref _backupsLoad);
        var data = await System.Threading.Tasks.Task.Run(ReadBackups);
        if (load == Volatile.Read(ref _backupsLoad))
            FillBackups(data);
    }

    private int _backupsLoad;

    /// <summary>同期で読む（画面書き出し・テスト用）。</summary>
    public void LoadBackups()
    {
        Interlocked.Increment(ref _backupsLoad);
        FillBackups(ReadBackups());
    }

    private (IReadOnlyList<RootStatus>, IReadOnlyList<BackupPair>, IReadOnlyList<(BackupPair, string?, string?)>, IReadOnlyList<BackupTask>,
        IReadOnlyList<PendingBackupDeletion>) ReadBackups()
    {
        var pairs = _library.GetBackupPairs();
        return (_library.GetRoots(), pairs, pairs.Select(p => { var (path, reason) = _library.BackupFolderOf(p); return (p, path, reason); }).ToList(),
            _library.GetBackupTasks(), _library.GetPendingBackupDeletions());
    }

    private void FillBackups((IReadOnlyList<RootStatus> Roots, IReadOnlyList<BackupPair> Pairs, IReadOnlyList<(BackupPair Pair, string? Path, string? Reason)> Folders,
        IReadOnlyList<BackupTask> Tasks, IReadOnlyList<PendingBackupDeletion> Deletions) data)
    {
        var names = data.Roots.ToDictionary(r => r.Root.Id, r => r.Root.DisplayName);
        string Name(string rootId) => names.TryGetValue(rootId, out var name) ? name : "（削除したルート）";

        BackupRoots.Clear();
        foreach (var root in data.Roots)
        {
            var folder = data.Folders.FirstOrDefault(f => f.Pair.RootId == root.Root.Id);
            BackupRoots.Add(folder.Pair is null
                ? new BackupRootRow(root.Root, null, "未設定", "")
                : new BackupRootRow(root.Root, folder.Pair, folder.Path ?? folder.Pair.RelativePath, folder.Reason ?? "接続中"));
        }

        BackupTasks.Clear();
        foreach (var task in data.Tasks)
        {
            var summary = task.Operation == "copy"
                ? $"{Name(task.ToRootId)}: {task.ToPath}  →  バックアップへ写す（走査で見つけた新しいファイル）"
                : task.FromRootId == task.ToRootId
                ? $"{Name(task.FromRootId)}: {task.FromPath}  →  {task.ToPath}"
                : $"{Name(task.FromRootId)}\\{task.FromPath}  →  {Name(task.ToRootId)}\\{task.ToPath}";
            BackupTasks.Add(new BackupTaskRow(task, summary));
        }

        BackupDeletions.Clear();
        foreach (var deletion in data.Deletions)
            BackupDeletions.Add(new BackupDeletionRow(deletion, Name(deletion.RootId)));
        OnPropertyChanged(nameof(HasBackupTasks));
        OnPropertyChanged(nameof(HasBackupDeletions));
        OnPropertyChanged(nameof(HasBackupWork));
        OnPropertyChanged(nameof(HasNoBackupWork));
    }

    /// <summary>設定の画面「バックアップ先を選ぶ」: ルートのバックアップ先のフォルダーを選ぶ（同じ構成の写しがあるフォルダー）。</summary>
    [RelayCommand]
    private async Task SetBackupFolderAsync(BackupRootRow? row)
    {
        if (row is null)
            return;
        var folder = _dialogs.PickFolder($"「{row.Name}」のバックアップ先（同じ構成で写しを置いているフォルダー）");
        if (folder is null)
            return;
        var error = await System.Threading.Tasks.Task.Run(() => _library.SetBackupPair(row.Root, folder));
        StatusText = error ?? $"「{row.Name}」のバックアップ先を登録しました。これからの移動・名前の変更・削除をバックアップ側にも反映します";
        await LoadBackupsAsync();
    }

    /// <summary>設定の画面「外す」: バックアップ先の登録を外す（バックアップ側のファイルには触れない）。</summary>
    [RelayCommand]
    private async Task RemoveBackupFolderAsync(BackupRootRow? row)
    {
        if (row?.Pair is null)
            return;
        if (!_dialogs.Confirm("バックアップ先を外す",
                $"「{row.Name}」のバックアップ先の登録を外します。バックアップ側のファイルはそのまま残ります。まだ反映していない操作と削除予定は取り消します。",
                [row.BackupText], "外す"))
            return;
        await System.Threading.Tasks.Task.Run(() => _library.RemoveBackupPair(row.Root.Id));
        StatusText = $"「{row.Name}」のバックアップ先を外しました";
        await LoadBackupsAsync();
    }

    /// <summary>整理の画面「今すぐ反映」: 待っている反映と期限が来た削除を行う（失敗したものも試し直す）。</summary>
    [RelayCommand]
    private Task ProcessBackupsNowAsync() => ProcessBackupsAsync(retryFailed: true, always: true);

    /// <summary>
    /// バックアップへの反映を裏で行う。起動時・走査のあと・整理の実行のあとに呼ぶ。何かしたときだけ状態欄に出す（always なら必ず）。
    /// 同時には 1 つだけ動かす。
    /// </summary>
    public async Task ProcessBackupsAsync(bool retryFailed = false, bool always = false)
    {
        if (_backupRunning)
            return;
        _backupRunning = true;
        try
        {
            var result = await System.Threading.Tasks.Task.Run(() => _library.ProcessBackups(_library.GetRoots(), retryFailed));
            if (always || result.Done + result.Deleted + result.Failed > 0)
            {
                var text = $"バックアップ: 反映 {result.Done:N0} 件・削除 {result.Deleted:N0} 件"
                    + (result.Waiting > 0 ? $"・未接続で待機 {result.Waiting:N0} 件" : "")
                    + (result.Failed > 0 ? $"・失敗 {result.Failed:N0} 件（整理の画面で理由を見られます）" : "");
                StatusText = always || string.IsNullOrEmpty(StatusText) ? text : $"{StatusText}。{text}";
            }
        }
        finally
        {
            _backupRunning = false;
        }
        if (IsPlanPage || IsSettingsPage)
            await LoadBackupsAsync();
    }

    /// <summary>整理の画面: 失敗した反映を一覧から外す（バックアップ側は手で直したとき）。</summary>
    [RelayCommand]
    private async Task DiscardBackupTaskAsync(BackupTaskRow? row)
    {
        if (row is null)
            return;
        await System.Threading.Tasks.Task.Run(() => _library.DiscardBackupTask(row.Task));
        await LoadBackupsAsync();
    }

    /// <summary>整理の画面: バックアップ削除予定を取り消す（バックアップ側のコピーは残る）。</summary>
    [RelayCommand]
    private async Task CancelBackupDeletionAsync(BackupDeletionRow? row)
    {
        if (row is null)
            return;
        await System.Threading.Tasks.Task.Run(() => _library.CancelBackupDeletion(row.Deletion));
        StatusText = $"バックアップ削除予定を取り消しました: {row.PathText}";
        await LoadBackupsAsync();
    }
}
