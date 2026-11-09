using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の「中断した操作」の 1 行。</summary>
public sealed class InterruptedRow(InterruptedOperation operation)
{
    public InterruptedOperation Operation { get; } = operation;

    public string Summary => Operation.Summary;

    public string Advice => Operation.Advice;

    public bool CanCleanUp => Operation.CanCleanUp;
}

// P4-1: 作品の移動（§5.11 ③〜⑥）と、中断した操作の復旧。v0.79.0 から受信箱の「入れる先」で確認なしですぐ移す（移動の計画はやめた）。
// 同じドライブは名前の付け替え、別のドライブはコピー → サイズと SHA-256 の照合 → 確定 → 元を消す（照合が済むまで元は消さない）。
// 再生中・表示中の作品は延期する（ほかのプロセスは終了させない）。
public sealed partial class ShellViewModel
{
    /// <summary>移している間 true（続けて押しても重ねて動かさない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotExecuting))]
    public partial bool IsExecuting { get; private set; }

    public bool IsNotExecuting => !IsExecuting;

    /// <summary>バックアップの画面: 途中で止まったファイル操作。</summary>
    public ObservableCollection<InterruptedRow> Interrupted { get; } = [];

    public bool HasInterrupted => Interrupted.Count > 0;

    /// <summary>再生中・表示中の作品（移動を延期する）。</summary>
    private HashSet<string> BusyWorkIds() =>
        new[] { _playerWork?.Work.Id, _viewerWork?.Work.Id }.OfType<string>().ToHashSet();

    /// <summary>
    /// 作品を順に入れる先へ移し、結果を状態欄に出してから一覧を読み直す。skipped は移さなかった（保管・ゲーム）件数。
    /// newFolder は「新しいフォルダーを作って入れる」の名前（入れる先の中に作る）。1 件でも移せたら、最近使った先に覚える。
    /// </summary>
    private async Task RunMovesAsync(IReadOnlyList<WorkSummary> works, MoveDestination destination, int nextIndex, int skipped, string? newFolder = null,
        Func<Task>? afterReload = null)
    {
        IsExecuting = true;
        var roots = _roots;
        var busy = BusyWorkIds();
        // 進み具合の報告はあとから届くことがあるので、終わったあとの報告は捨てる（結果の文を上書きしない）
        var finished = false;
        var status = new Progress<string>(text => { if (!Volatile.Read(ref finished)) StatusText = text; });
        var results = new List<(WorkSummary Work, MoveResult Result)>();
        try
        {
            await Task.Run(() =>
            {
                for (var i = 0; i < works.Count; i++)
                {
                    var work = works[i];
                    var label = $"移動中 {i + 1:N0} / {works.Count:N0}: {work.Title}";
                    ((IProgress<string>)status).Report(label);
                    var bytes = new Progress<long>(done => ((IProgress<string>)status).Report($"{label}（{MoveExecutor.FormatBytes(done)}）"));
                    results.Add((work, _library.MoveWorkTo(work, destination.RootId, destination.RelativePath, roots, busy.Contains(work.Id), bytes, default, newFolder)));
                }
            });
        }
        finally
        {
            IsExecuting = false;
            Volatile.Write(ref finished, true);
        }
        var moved = results.Where(r => r.Result.Succeeded).ToList();
        var failed = results.Where(r => !r.Result.Succeeded).ToList();
        var notes = results.Select(r => r.Result.Leftover).OfType<string>().ToList();
        var where = newFolder is null ? $"「{destination.FolderText}」" : $"「{destination.FolderText}\\{newFolder}」";
        var text = moved.Count switch
        {
            0 => "",
            1 => $"「{moved[0].Work.Title}」を{where}へ移しました",
            _ => $"{moved.Count:N0} 件を{where}へ移しました",
        };
        if (failed.Count > 0)
        {
            text += (text.Length > 0 ? "。" : "") + (failed.Count == 1 && moved.Count == 0
                ? $"「{failed[0].Work.Title}」は移せませんでした: {failed[0].Result.Error}"
                : $"{failed.Count:N0} 件は移せませんでした（「{failed[0].Work.Title}」: {failed[0].Result.Error}）");
        }
        if (skipped > 0)
            text += $"。{skipped:N0} 件は移しません（保管フォルダーの作品・ゲーム）";
        if (notes.Count > 0)
            text += $"。注意: {notes[0]}";
        StatusText = text;
        if (moved.Count > 0)
        {
            var path = newFolder is null ? destination.RelativePath : destination.RelativePath.Length == 0 ? newFolder : destination.RelativePath + "\\" + newFolder;
            if (newFolder is not null)
                _destinationIndex = null; // 作ったフォルダーを探せるように読み直す
            RememberDestination(destination.RootId, path);
        }
        // v1.1.0: 移した元（の親フォルダー）と入れた先のバックアップ先を揃える
        var destinationPath = newFolder is null ? destination.RelativePath
            : destination.RelativePath.Length == 0 ? newFolder : destination.RelativePath + "\\" + newFolder;
        var places = moved.Select(m => (m.Work.RootId, ParentOf(m.Work.SourcePath)))
            .Append((destination.RootId, destinationPath))
            .ToList();
        await AfterMovesAsync(nextIndex, moved.Count > 0 ? places : [], afterReload, [.. moved.Select(m => m.Work)], failed.Count > 0);
    }

    /// <summary>移したあと: 一覧を直して次を選ぶ → afterReload（ビューアを開き直す。v1.4.1: バックアップ先を揃えるのを待たない）→ バックアップ先を揃える。</summary>
    private async Task AfterMovesAsync(int nextIndex, IReadOnlyList<(string RootId, string Path)> places, Func<Task>? afterReload,
        IReadOnlyList<WorkSummary> moved, bool anyFailed)
    {
        await RefreshMovedWorksAsync(moved, anyFailed);
        SelectNextInInbox(nextIndex);
        if (afterReload is not null)
            await afterReload();
        await LoadInterruptedAsync();
        await AfterOrganizeBackupAsync(places);
    }

    /// <summary>
    /// 移したあとの一覧の直し（v1.4.2。2026-11-07 ユーザー「移動時の動作がもっさりしてる」）: 移した作品だけを DB から読み直して差し替える。
    /// 前は全部を読み直して、すべての作品の行を作り直していた（カードを作り直してサムネイルも読み直すので、一覧がちらついて重かった）。
    /// 別の登録（ルート）へ移した作品があるときは、ルートの件数も変わるので全部を読み直す。
    /// 移せなかった作品があるときは、今までどおり全部を読み直す。
    /// </summary>
    private async Task RefreshMovedWorksAsync(IReadOnlyList<WorkSummary> moved, bool anyFailed)
    {
        if (anyFailed)
        {
            await ReloadAsync(); // 移せなかった作品があるときは、念のため全部を読み直す（前と同じ）
            return;
        }
        if (moved.Count == 0)
            return;
        var ids = moved.Select(w => w.Id).ToHashSet();
        var updated = await Task.Run(() => _library.ListWorks(ids));
        if (updated.Count != ids.Count || updated.Any(u => moved.First(m => m.Id == u.Id).RootId != u.RootId))
        {
            await ReloadAsync();
            return;
        }
        Interlocked.Increment(ref _worksVersion);
        var byId = updated.ToDictionary(w => w.Id);
        _allWorks = _allWorks.Select(w => byId.TryGetValue(w.Id, out var u) ? u : w).ToList();
        foreach (var id in ids)
            _rowCache.Remove(id);
        RaisePageTabs();
        // 入れた先にフォルダー（フォルダーの作品・作ったフォルダー）が増えたかもしれないので、中のフォルダーと探す一覧は次に開くときに読み直す
        foreach (var top in Destinations)
            top.Forget();
        _destinationIndex = null;
        ApplyFilter();
        if (IsHomePage)
            _ = RefreshHomeAsync();
    }

    private async Task LoadInterruptedAsync() => FillInterrupted(await Task.Run(_library.FindInterrupted));

    /// <summary>同期で読む（画面書き出し・テスト用）。</summary>
    public void LoadInterrupted() => FillInterrupted(_library.FindInterrupted());

    private readonly object _interruptedFill = new();

    private void FillInterrupted(IReadOnlyList<InterruptedOperation> list)
    {
        // 画面のスレッドがないとき（テスト・画面書き出し）は、非同期の読み込みの続きが別のスレッドで動く。消して足す間に割り込まれると行が重なる
        lock (_interruptedFill)
        {
            Interrupted.Clear();
            foreach (var operation in list)
                Interrupted.Add(new InterruptedRow(operation));
        }
        OnPropertyChanged(nameof(HasInterrupted));
    }

    /// <summary>中断した操作の「片付ける」: 途中のコピーを消す（元のファイルには触れない）。</summary>
    [RelayCommand]
    private async Task CleanUpInterruptedAsync(InterruptedRow? row)
    {
        if (row is null)
            return;
        var error = await Task.Run(() => _library.CleanUpInterrupted(row.Operation));
        StatusText = error ?? $"片付けました: {row.Summary}";
        await LoadInterruptedAsync();
    }

    /// <summary>中断した操作の「確認した」: 一覧から外す（ファイルには触れない）。</summary>
    [RelayCommand]
    private async Task ResolveInterruptedAsync(InterruptedRow? row)
    {
        if (row is null)
            return;
        await Task.Run(() => _library.ResolveInterrupted(row.Operation));
        await LoadInterruptedAsync();
    }
}
