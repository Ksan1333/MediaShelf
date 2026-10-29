using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>整理の画面の「中断した操作」の 1 行。</summary>
public sealed class InterruptedRow(InterruptedOperation operation)
{
    public InterruptedOperation Operation { get; } = operation;

    public string Summary => Operation.Summary;

    public string Advice => Operation.Advice;

    public bool CanCleanUp => Operation.CanCleanUp;
}

// P4-1: 移動の計画の実行（§5.11 ③〜⑥）と、受信箱の「すぐ移動」（§5.10 の実行方法の両方）、中断した操作の復旧。
// 同じドライブは名前の付け替え、別のドライブはコピー → サイズと SHA-256 の照合 → 確定 → 元を消す（照合が済むまで元は消さない）。
// 再生中・表示中の作品は延期する（ほかのプロセスは終了させない）。
public sealed partial class ShellViewModel
{
    /// <summary>計画を実行している間 true（ボタンを止め、取り消しを出す）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotExecuting))]
    public partial bool IsExecuting { get; private set; }

    public bool IsNotExecuting => !IsExecuting;

    /// <summary>設定: 受信箱の 1〜9 で、計画に積まずにすぐ移す（Shift＋番号はその逆）。既定は計画に積む。</summary>
    [ObservableProperty]
    public partial bool InboxMoveImmediately { get; set; }

    partial void OnInboxMoveImmediatelyChanged(bool value) => SaveSettings();

    /// <summary>設定: すぐ移すときに確認の画面を出す（既定は出す）。</summary>
    [ObservableProperty]
    public partial bool ConfirmImmediateMove { get; set; } = true;

    partial void OnConfirmImmediateMoveChanged(bool value) => SaveSettings();

    /// <summary>整理の画面: 途中で止まったファイル操作。</summary>
    public ObservableCollection<InterruptedRow> Interrupted { get; } = [];

    public bool HasInterrupted => Interrupted.Count > 0;

    /// <summary>受信箱の 1〜9（Shift の有無）から、計画に積むかすぐ移すかを決める。</summary>
    public void PresetKey(int number, bool shift)
    {
        if (InboxMoveImmediately != shift)
            MoveNowCommand.Execute(number);
        else
            PlanMoveCommand.Execute(number);
    }

    /// <summary>再生中・表示中の作品（移動を延期する）。</summary>
    private HashSet<string> BusyWorkIds() =>
        new[] { _playerWork?.Work.Id, _viewerWork?.Work.Id }.OfType<string>().ToHashSet();

    /// <summary>
    /// 整理の画面「計画を実行」: 移動できる行（検査が通ったもの）を順に移す。確認の画面に件数・容量・別ドライブの件数を出す。
    /// 問題のある行は実行せずに計画に残す。取り消すと、移している途中の作品は元のまま残し、残りは計画に残す。
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task ExecutePlanAsync(CancellationToken cancellationToken)
    {
        await RefreshPlanAsync();
        var ready = PlanRows.Where(r => r.IsValid).ToList();
        if (ready.Count == 0)
        {
            StatusText = PlanRows.Count == 0 ? "計画は空です" : "移動できる作品がありません（問題のある行を直してください）";
            return;
        }
        var cross = ready.Count(r => r.IsCrossVolume);
        var message = $"{ready.Count:N0} 件（{WorkRow.FormatSize(ready.Sum(r => r.Work.SizeBytes))}）を移動先へ移します。"
            + (cross > 0 ? $"別ドライブへの {cross:N0} 件は、コピーして照合してから元を消します（時間がかかります）。" : "")
            + (PlanRows.Count > ready.Count ? $"問題のある {PlanRows.Count - ready.Count:N0} 件は移さずに計画に残します。" : "")
            + "同じ名前のファイルは上書きしません。元に戻す操作はありません。";
        if (!_dialogs.Confirm("計画を実行", message, ready.Select(r => $"{r.FromText}  →  {r.ToText}").ToList(), "移動する"))
            return;
        await RunMovesAsync(ready.Select(r => r.Work).ToList(), cancellationToken);
    }

    /// <summary>
    /// 「すぐ移動」（受信箱の Shift＋1〜9、右クリック「すぐ移動」）: 選んだ作品を計画に積み、その場で移す。
    /// 衝突の検査・ジャーナル・照合は計画の実行と同じ。移せなかった作品は計画に残る（整理の画面で理由を見られる）。
    /// </summary>
    [RelayCommand]
    private async Task MoveNowAsync(object? parameter)
    {
        var preset = parameter switch
        {
            MovePresetRow row => row.Preset,
            int key => _presets.FirstOrDefault(p => p.Key == key),
            string text when int.TryParse(text, out var key) => _presets.FirstOrDefault(p => p.Key == key),
            _ => null,
        };
        if (preset is null)
        {
            StatusText = parameter is int number ? $"移動先プリセット {number} はありません" : "移動先プリセットがありません";
            return;
        }
        if (IsExecuting)
            return;
        var targets = TargetsOf(null);
        if (targets.Count == 0)
            return;
        var blocked = await Task.Run(() => targets.Select(t => _library.MoveBlockReason(t.Work)).ToList());
        var allowed = targets.Where((_, i) => blocked[i] is null).Select(t => t.Work).ToList();
        if (allowed.Count == 0)
        {
            StatusText = blocked.First(b => b is not null)!;
            return;
        }
        var planned = allowed.Select(w => w with { PlannedPresetId = preset.Id }).ToList();
        var (_, presets, roots) = PlanInputs();
        var previews = await Task.Run(() => _library.PreviewPlan(planned, presets, roots));
        var problems = previews.Count(p => !p.IsValid);
        if (ConfirmImmediateMove || problems > 0)
        {
            var lines = planned.Select((w, i) => previews[i].IsValid
                ? $"{w.Title}  →  {DisplayTarget(w, previews[i]) ?? previews[i].To}"
                : $"（移さない）{w.Title}: {previews[i].Error}").ToList();
            var text = $"{planned.Count - problems:N0} 件を「{preset.Key} {preset.Name}」へ今すぐ移します。"
                + (previews.Any(p => p.IsValid && p.CrossVolume) ? "別ドライブへはコピーして照合してから元を消します。" : "")
                + (problems > 0 ? $"問題のある {problems:N0} 件は移さずに計画に積みます。" : "")
                + "同じ名前のファイルは上書きしません。";
            if (problems == planned.Count)
            {
                await Task.Run(() => _library.SetPlannedMove(allowed, preset));
                StatusText = $"移せません（「{planned[0].Title}」: {previews[0].Error}）。計画に積みました（整理の画面で直せます）";
                await AfterMovesAsync(allowed.Select(w => w.Id).ToHashSet(), FirstIndexOf(allowed.Select(w => w.Id).ToHashSet()));
                return;
            }
            if (!_dialogs.Confirm("すぐ移動", text, lines, "移動する"))
                return;
        }
        await Task.Run(() => _library.SetPlannedMove(allowed, preset));
        await RunMovesAsync(planned.Where((_, i) => previews[i].IsValid).ToList(), CancellationToken.None,
            FirstIndexOf(allowed.Select(w => w.Id).ToHashSet()), allowed.Select(w => w.Id).ToHashSet());
    }

    /// <summary>作品を順に移し、結果を状態欄に出してから一覧・計画を読み直す。</summary>
    private async Task RunMovesAsync(IReadOnlyList<WorkSummary> works, CancellationToken cancellationToken, int nextIndex = -1,
        IReadOnlySet<string>? refreshIds = null)
    {
        IsExecuting = true;
        var (_, presets, roots) = PlanInputs();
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
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    var label = $"移動中 {i + 1:N0} / {works.Count:N0}: {work.Title}";
                    ((IProgress<string>)status).Report(label);
                    var bytes = new Progress<long>(done => ((IProgress<string>)status).Report($"{label}（{MoveExecutor.FormatBytes(done)}）"));
                    results.Add((work, _library.ExecuteMove(work, presets, roots, busy.Contains(work.Id), bytes, cancellationToken)));
                }
            }, CancellationToken.None);
        }
        finally
        {
            IsExecuting = false;
            Volatile.Write(ref finished, true);
        }
        var moved = results.Count(r => r.Result.Succeeded);
        var failed = results.Where(r => !r.Result.Succeeded).ToList();
        var notes = results.Select(r => r.Result.Leftover).OfType<string>().ToList();
        var skipped = works.Count - results.Count;
        StatusText = $"{moved:N0} 件を移動しました"
            + (failed.Count > 0 ? $"。{failed.Count:N0} 件は移せず計画に残しました（「{failed[0].Work.Title}」: {failed[0].Result.Error}）" : "")
            + (skipped > 0 ? $"。取り消したので {skipped:N0} 件は計画に残しました" : "")
            + (notes.Count > 0 ? $"。注意: {notes[0]}" : "");
        await AfterMovesAsync(refreshIds ?? works.Select(w => w.Id).ToHashSet(), nextIndex);
    }

    private async Task AfterMovesAsync(IReadOnlySet<string> ids, int nextIndex)
    {
        await ReloadAsync();
        SelectNextInInbox(nextIndex);
        BuildPresetRows();
        if (IsPlanPage)
            await RefreshPlanAsync();
        await LoadInterruptedAsync();
        await ProcessBackupsAsync();
    }

    private async Task LoadInterruptedAsync() => FillInterrupted(await Task.Run(_library.FindInterrupted));

    /// <summary>同期で読む（画面書き出し・テスト用）。</summary>
    public void LoadInterrupted() => FillInterrupted(_library.FindInterrupted());

    private void FillInterrupted(IReadOnlyList<InterruptedOperation> list)
    {
        Interrupted.Clear();
        foreach (var operation in list)
            Interrupted.Add(new InterruptedRow(operation));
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
