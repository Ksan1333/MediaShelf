using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>設定の画面の「写し先」の 1 行（v0.63.0: メディアの対象フォルダーごと。選ぶのはメディアの歯車）。</summary>
public sealed class BackupRootRow(BackupPair pair, string name, string backupText, string stateText)
{
    public BackupPair Pair { get; } = pair;

    public string Name { get; } = name;

    public string BackupText { get; } = backupText;

    public string StateText { get; } = stateText;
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

    /// <summary>バックアップの画面（v0.79.0。前の整理の画面のバックアップと中断した操作）。</summary>
    public bool IsBackupPage => SelectedNav?.IsBackup == true;

    /// <summary>設定の画面・整理の画面を開いたときに読む。</summary>
    private async Task LoadBackupsAsync()
    {
        // あとから始めた読み込みが先に済んだら、古い結果では上書きしない
        var load = Interlocked.Increment(ref _backupsLoad);
        var data = await System.Threading.Tasks.Task.Run(ReadBackups);
        var mirrors = await System.Threading.Tasks.Task.Run(ReadMirrors);
        if (load == Volatile.Read(ref _backupsLoad))
        {
            FillBackups(data);
            FillMirrors(mirrors);
        }
    }

    private int _backupsLoad;

    /// <summary>同期で読む（画面書き出し・テスト用）。</summary>
    public void LoadBackups()
    {
        Interlocked.Increment(ref _backupsLoad);
        FillBackups(ReadBackups());
        FillMirrors(ReadMirrors());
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
        foreach (var folder in data.Folders.OrderBy(f => Name(f.Pair.RootId), StringComparer.CurrentCulture).ThenBy(f => f.Pair.SourcePath, StringComparer.CurrentCulture))
        {
            var place = folder.Pair.SourcePath.Length == 0 ? $"{Name(folder.Pair.RootId)}（全体）" : $"{Name(folder.Pair.RootId)}\\{folder.Pair.SourcePath}";
            BackupRoots.Add(new BackupRootRow(folder.Pair, place, folder.Path ?? folder.Pair.RelativePath, folder.Reason ?? "接続中"));
        }
        OnPropertyChanged(nameof(HasNoBackupPairs));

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

    /// <summary>写し先が 1 つもない（v0.63.0: 選ぶのはメディアの歯車の対象フォルダーごと）。</summary>
    public bool HasNoBackupPairs => BackupRoots.Count == 0;

    /// <summary>設定の画面「外す」: 写し先の登録を外す（写し先のファイルには触れない）。</summary>
    [RelayCommand]
    private async Task RemoveBackupFolderAsync(BackupRootRow? row)
    {
        if (row is null)
            return;
        if (!_dialogs.Confirm("写し先を外す",
                $"「{row.Name}」の写し先の登録を外します。写し先のファイルはそのまま残ります。まだ反映していない操作と削除予定は取り消します。",
                [row.BackupText], "外す"))
            return;
        await System.Threading.Tasks.Task.Run(() => _library.RemoveBackupPair(row.Pair.RootId, row.Pair.SourcePath));
        StatusText = $"「{row.Name}」の写し先を外しました";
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
            // v1.3.0: 反映するものがあるときだけ、進み具合（件数）の欄を出す
            var cancel = BeginBackupProgress("バックアップへ反映", null);
            var progress = BackupProgressReporter("バックアップへ反映");
            var result = await System.Threading.Tasks.Task.Run(() => _library.ProcessBackups(_library.GetRoots(), retryFailed, cancel, progress));
            if (always || result.Cancelled || result.Done + result.Deleted + result.Failed > 0)
            {
                var text = $"バックアップ: 反映 {result.Done:N0} 件・削除 {result.Deleted:N0} 件"
                    + (result.Waiting > 0 ? $"・未接続で待機 {result.Waiting:N0} 件" : "")
                    + (result.Failed > 0 ? $"・失敗 {result.Failed:N0} 件（バックアップの画面で理由を見られます）" : "")
                    + (result.Cancelled ? "・中止しました（残りは次の反映で行います）" : "");
                StatusText = always || string.IsNullOrEmpty(StatusText) ? text : $"{StatusText}。{text}";
            }
        }
        finally
        {
            EndBackupProgress();
            _backupRunning = false;
        }
        if (IsBackupPage || IsSettingsPage)
            await LoadBackupsAsync();
    }

    /// <summary>確認の画面に出す、1 つの種類の行の上限（多いと読めないので、残りは件数だけ）。</summary>
    private const int SyncListLimit = 40;

    /// <summary>整理の画面「写し先をすべて揃える…」（v0.75.0）。</summary>
    [RelayCommand]
    private Task SyncAllBackupsAsync() => SyncBackupsAsync(_library.GetBackupPairs());

    /// <summary>
    /// 写し先を写す元と同じ構成にする（v0.75.0。2026-11-05 ユーザー希望「バックアップを実行して同じファイル構成にできるように」）。
    /// 待っている反映を先に行い → 比べて（裏で）→ 確認の画面 → 写す・削除予定にする。中身が違うものは写さずに知らせる。
    /// </summary>
    public async Task SyncBackupsAsync(IReadOnlyList<BackupPair> pairs, bool confirm = true)
    {
        if (pairs.Count == 0)
        {
            if (confirm)
                StatusText = "写し先がありません。設定の「メディア」の歯車 →「フォルダー」の「写し先…」で選べます";
            return;
        }
        if (_backupRunning)
        {
            if (confirm)
                StatusText = "バックアップの反映中です。終わってからもう一度押してください";
            return;
        }
        await ProcessBackupsAsync();
        // 整理のあと（confirm = false）は、整理の結果の文に続けて書く
        var before = confirm || string.IsNullOrEmpty(StatusText) ? "" : StatusText + "。";
        _backupRunning = true;
        try
        {
            var cancel = BeginBackupProgress("写し先を揃える", "写す元と写し先を比べています…");
            StatusText = before.TrimEnd('。');
            var roots = _library.GetRoots();
            var names = roots.ToDictionary(r => r.Root.Id, r => r.Root.DisplayName);
            string Place(BackupPair pair) => (names.TryGetValue(pair.RootId, out var name) ? name : "（削除したルート）")
                + (pair.SourcePath.Length > 0 ? "\\" + pair.SourcePath : "（全体）");
            var previews = await System.Threading.Tasks.Task.Run(() => pairs.Select(p => _library.PlanBackupSync(p, roots)).ToList());

            var ready = previews.Where(p => p.Plan is not null).ToList();
            var details = new List<string>();
            foreach (var preview in previews)
            {
                if (preview.Plan is not { } plan)
                {
                    details.Add($"■ {Place(preview.Pair)}: 揃えられません（{preview.Error}）");
                    continue;
                }
                details.Add($"■ {Place(preview.Pair)} → {preview.BackupFolder}");
                details.Add($"　写す {plan.CopyFiles:N0} 件（{MoveExecutor.FormatBytes(plan.CopyBytes)}）・"
                    + $"削除予定 {plan.ExtraFiles:N0} 件・中身が違う {plan.Different.Count:N0} 件・同じ {plan.SameFiles:N0} 件");
                if (preview.FreeBytes is { } free && free < plan.CopyBytes)
                    details.Add($"　× 写し先の空きが足りません（空き {MoveExecutor.FormatBytes(free)}）。入りきらないものは写せません");
                AddLines(details, plan.Copies.Select(c => $"　＋ {c.Path}{(c.IsDirectory ? $"\\（フォルダーごと {c.Files:N0} 件）" : "")}"));
                AddLines(details, plan.Extras.Select(e => $"　－ {e.Path}{(e.IsDirectory ? $"\\（{e.Files:N0} 件）" : "")}　… 写し先にだけある → {BackupDeleteAfterDays} 日後にごみ箱へ"));
                AddLines(details, plan.Different.Select(d => $"　≠ {d}　… 大きさか更新日時が違う → 写しません"));
                AddLines(details, plan.Unreadable.Select(u => $"　？ {u}　… 読めないので比べていません"));
            }

            if (!confirm)
            {
                // 整理のあと: 未接続の写し先は反映の待ちに任せて黙って飛ばす。揃っていれば整理の結果の文に戻す
                var autoDifferent = ready.Sum(p => p.Plan!.Different.Count);
                if (ready.All(p => p.Plan!.IsInSync))
                {
                    StatusText = autoDifferent == 0
                        ? before.TrimEnd('。')
                        : $"{before}写し先に中身が違うファイルが {autoDifferent:N0} 件あります（写していません。ホームの「すべてバックアップ」で一覧を見られます）";
                    return;
                }
            }
            else if (ready.All(p => p.Plan!.IsInSync))
            {
                var differentCount = ready.Sum(p => p.Plan!.Different.Count);
                StatusText = ready.Count == 0
                    ? "写し先を揃えられませんでした（" + string.Join("・", previews.Select(p => p.Error).Distinct()) + "）"
                    : differentCount == 0
                    ? "写し先は写す元と同じ構成です"
                    : $"写し先は揃っています。ただし中身が違うファイルが {differentCount:N0} 件あります（写していません）";
                if (differentCount > 0 || ready.Count < previews.Count)
                    _dialogs.Confirm("写し先を揃える", "写すもの・消すものはありません。", details, "閉じる");
                return;
            }
            if (confirm && BackupProgress is { } waitingView) waitingView.Current = "確認の画面で一覧を確かめてください";
            if (confirm && !_dialogs.Confirm("写し先を揃える",
                    "写し先を写す元と同じ構成にします。足りないものはコピーして照合してから置きます（上書きしません）。"
                    + $"写し先にだけあるものは削除予定にし、{BackupDeleteAfterDays} 日後にごみ箱へ移します（バックアップの画面で取り消せます）。"
                    + "中身が違うものは写しません。",
                    details, "揃える"))
            {
                StatusText = "写し先を揃えるのをやめました";
                return;
            }

            int copied = 0, failed = 0, scheduled = 0;
            var errors = new List<string>();
            var cancelled = false;
            var totalFiles = ready.Sum(p => p.Plan!.CopyFiles);
            var totalBytes = ready.Sum(p => p.Plan!.CopyBytes);
            int doneFiles = 0;
            long doneBytes = 0;
            var reporter = BackupProgressReporter("写し先を揃える");
            foreach (var preview in ready)
            {
                if (cancel.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                var progress = Offset(reporter, doneFiles, doneBytes, totalFiles, totalBytes);
                var result = await System.Threading.Tasks.Task.Run(() => _library.RunBackupSync(preview, progress, cancel));
                doneFiles += preview.Plan!.CopyFiles;
                doneBytes += preview.Plan.CopyBytes;
                copied += result.Copied;
                failed += result.Failed;
                scheduled += result.Scheduled;
                errors.AddRange(result.Errors);
                cancelled |= result.Cancelled;
            }
            var different = ready.Sum(p => p.Plan!.Different.Count);
            StatusText = $"{before}写し先を揃え{(cancelled ? "るのを中止しました" : "ました")}: 写した {copied:N0} 件・削除予定 {scheduled:N0} 件"
                + (different > 0 ? $"・中身が違うので写さなかった {different:N0} 件" : "")
                + (failed > 0 ? $"・写せなかった {failed:N0} 件（{errors.FirstOrDefault()}）" : "");
        }
        finally
        {
            EndBackupProgress();
            _backupRunning = false;
        }
        if (IsBackupPage || IsSettingsPage)
            await LoadBackupsAsync();
    }

    private readonly HashSet<BackupPair> _autoSyncPairs = [];

    private bool _autoSyncRunning;

    /// <summary>
    /// 整理のあと（入れる先へ移した・名前を変えた・ZIP のゲームを展開した）に、触れた場所の写し先を確認なしで揃える
    /// （v1.1.0。2026-11-06 ユーザー決定「整理のたびに揃える」）。places は（登録, ルートからの相対パス）。
    /// 写し先のない場所だけなら、待っている反映だけを行う。ほかの反映・揃える中なら、終わるのを待ってから行う。
    /// </summary>
    public async Task AfterOrganizeBackupAsync(IEnumerable<(string RootId, string Path)> places)
    {
        var pairs = _library.GetBackupPairs();
        var touched = places.Select(p => LibraryService.PairFor(pairs, p.RootId, p.Path)).OfType<BackupPair>().Distinct().ToList();
        if (touched.Count == 0)
        {
            await ProcessBackupsAsync();
            return;
        }
        foreach (var pair in touched)
            _autoSyncPairs.Add(pair);
        if (_autoSyncRunning)
            return; // 動いている方が続けて行う
        _autoSyncRunning = true;
        try
        {
            while (_autoSyncPairs.Count > 0)
            {
                while (_backupRunning)
                    await System.Threading.Tasks.Task.Delay(200);
                var batch = _autoSyncPairs.ToList();
                _autoSyncPairs.Clear();
                await SyncBackupsAsync(batch, confirm: false);
            }
        }
        finally
        {
            _autoSyncRunning = false;
        }
    }

    /// <summary>ルートからの相対パスの親フォルダー（ルートの直下なら ""）。</summary>
    private static string ParentOf(string path) => System.IO.Path.GetDirectoryName(path.Replace('/', '\\').TrimEnd('\\')) ?? "";

    private static void AddLines(List<string> details, IEnumerable<string> lines)
    {
        var list = lines.ToList();
        details.AddRange(list.Take(SyncListLimit));
        if (list.Count > SyncListLimit)
            details.Add($"　… ほか {list.Count - SyncListLimit:N0} 件");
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
