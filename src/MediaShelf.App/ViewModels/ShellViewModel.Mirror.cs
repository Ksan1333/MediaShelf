using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の「完全バックアップ」の 1 行。</summary>
public sealed class MirrorRow(MirrorPair pair, string sourceText, string targetText, string stateText, BackupRun? lastRun = null,
    MirrorVerification? verification = null, int problems = 0)
{
    public MirrorPair Pair { get; } = pair;

    public BackupRun? LastRun { get; } = lastRun;

    public MirrorVerification? Verification { get; } = verification;

    public int Problems { get; } = problems;

    public string LastRunText { get; } = ShellViewModel.DescribeRun(lastRun, DateTime.UtcNow);

    public string VerifyText { get; } = ShellViewModel.DescribeVerify(verification, problems, DateTime.UtcNow);

    /// <summary>照合が途中（最初からやり直す項目を出す）。</summary>
    public bool CanRestartVerify => Verification?.IsPaused == true;

    public string VerifyMenuText => CanRestartVerify ? "中身の照合を続ける…" : "中身を照合…";

    public string SourceText { get; } = sourceText;

    public string TargetText { get; } = targetText;

    public string StateText { get; } = stateText;

    public bool IsConnected => StateText == "接続中";

    /// <summary>1 行目: フォルダーの名前だけ（「架空のセーブ → セーブの写し」）。</summary>
    public string Title => $"{NameOf(SourceText)}  →  {NameOf(TargetText)}";

    private static string NameOf(string path) => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;
}

// 完全バックアップ（v1.2.0。2026-11-06 ユーザー希望「指定したフォルダを指定したフォルダへ完全バックアップ（要らないファイルがあったら削除する）」。
// 決定: どのフォルダーでも・押したときだけ（毎回確認の画面）・要らないものはすぐごみ箱へ・中身が違うものはバックアップ元で置き換える）。
public sealed partial class ShellViewModel
{
    /// <summary>バックアップの画面: 完全バックアップの組。</summary>
    public ObservableCollection<MirrorRow> Mirrors { get; } = [];

    public bool HasNoMirrors => Mirrors.Count == 0;

    private (IReadOnlyList<MirrorRow> Rows, IReadOnlyList<MirrorVerifyProblem> Problems) ReadMirrors()
    {
        var runs = _library.GetMirrorRuns();
        var verifications = _library.GetMirrorVerifications();
        var problems = _library.GetMirrorVerifyProblems();
        var counts = problems.GroupBy(p => p.PairId).ToDictionary(g => g.Key, g => g.Count());
        var rows = _library.GetMirrorPairs().Select(p =>
        {
            var (source, sourceReason) = _library.MirrorFolderOf(p.SourceVolumeId, p.SourcePath, "バックアップ元");
            var (target, targetReason) = _library.MirrorFolderOf(p.TargetVolumeId, p.TargetPath, "バックアップ先");
            string Last(string? mount, string path) => mount is null ? path : path.Length == 0 ? mount : System.IO.Path.Combine(mount, path);
            return new MirrorRow(p, source ?? Last(p.SourceLastMount, p.SourcePath), target ?? Last(p.TargetLastMount, p.TargetPath),
                sourceReason ?? targetReason ?? "接続中", runs.GetValueOrDefault(p.Id), verifications.GetValueOrDefault(p.Id), counts.GetValueOrDefault(p.Id));
        }).ToList();
        return (rows, problems);
    }

    private void FillMirrors((IReadOnlyList<MirrorRow> Rows, IReadOnlyList<MirrorVerifyProblem> Problems) data)
    {
        Mirrors.Clear();
        foreach (var row in data.Rows)
            Mirrors.Add(row);
        MirrorProblems.Clear();
        var pairs = data.Rows.ToDictionary(r => r.Pair.Id);
        foreach (var problem in data.Problems.Take(ProblemListLimit))
        {
            if (pairs.TryGetValue(problem.PairId, out var row))
                MirrorProblems.Add(new MirrorProblemRow(problem, row.Title, System.IO.Path.Combine(row.SourceText, problem.Path), System.IO.Path.Combine(row.TargetText, problem.Path)));
        }
        MirrorProblemCount = data.Problems.Count;
        OnPropertyChanged(nameof(MirrorProblemCount));
        OnPropertyChanged(nameof(HasNoMirrors));
        RaiseBackupState();
    }

    /// <summary>「＋ 完全バックアップを足す…」: バックアップ元 → バックアップ先を選び、何をするかを確かめてから登録する（まだ写さない）。</summary>
    [RelayCommand]
    private async Task AddMirrorAsync()
    {
        if (_dialogs.PickFolder("完全バックアップ: バックアップ元のフォルダーを選ぶ") is not { } source)
            return;
        if (_dialogs.PickFolder("完全バックアップ: バックアップ先のフォルダーを選ぶ（中身はバックアップ元と同じにされます）") is not { } target)
            return;
        if (!_dialogs.Confirm("完全バックアップを足す",
                "バックアップ先をバックアップ元とまったく同じにします。行うたびに、バックアップ元にないものはバックアップ先のごみ箱へ移し、中身が違うものはバックアップ元のもので置き換えます。"
                + "行うのはボタンを押したときだけで、毎回 先に一覧を見せます。",
                [$"バックアップ元: {source}", $"バックアップ先: {target}"], "足す"))
            return;
        var error = await Task.Run(() => _library.AddMirrorPair(source, target));
        StatusText = error is null ? "完全バックアップを足しました。「実行…」か「すべてバックアップ」で写します" : $"完全バックアップを足せませんでした: {error}";
        // v1.2.1: 状態欄だけでは気づかないので、足せなかった理由は画面に出す
        if (error is not null)
            _dialogs.Confirm("完全バックアップを足せません", error, [$"バックアップ元: {source}", $"バックアップ先: {target}"], "閉じる");
        await LoadBackupsAsync();
    }

    /// <summary>行の「外す」: 組を外す（どちらのフォルダーにも触れない）。</summary>
    [RelayCommand]
    private async Task RemoveMirrorAsync(MirrorRow? row)
    {
        if (row is null)
            return;
        if (!_dialogs.Confirm("完全バックアップを外す", "この組を外します。バックアップ元・バックアップ先のファイルはそのまま残ります。",
                [$"{row.SourceText}  →  {row.TargetText}"], "外す"))
            return;
        await Task.Run(() => _library.RemoveMirrorPair(row.Pair.Id));
        StatusText = "完全バックアップを外しました";
        await LoadBackupsAsync();
    }

    /// <summary>行の「行う…」。</summary>
    [RelayCommand]
    private Task RunMirrorAsync(MirrorRow? row) => row is null ? Task.CompletedTask : RunMirrorsAsync([row.Pair]);

    /// <summary>ホームとバックアップの画面の「すべてバックアップ」: 完全バックアップをすべて行う（一覧を確かめてから）。</summary>
    [RelayCommand]
    private Task BackupEverythingAsync() => RunMirrorsAsync(_library.GetMirrorPairs());

    /// <summary>完全バックアップを行う: 比べる（裏で）→ 確認の画面（写す・置き換える・ごみ箱へ）→ 行う。</summary>
    public async Task RunMirrorsAsync(IReadOnlyList<MirrorPair> pairs)
    {
        if (pairs.Count == 0)
        {
            StatusText = "完全バックアップがありません。左の一覧の「バックアップ」の「＋ 完全バックアップを足す…」で足せます";
            return;
        }
        if (_backupRunning)
        {
            StatusText = "バックアップの実行中です。終わってからもう一度押してください";
            return;
        }
        _backupRunning = true;
        try
        {
            var cancel = BeginBackupProgress("完全バックアップ", "バックアップ元とバックアップ先を比べています…");
            StatusText = "";
            var previews = await Task.Run(() => pairs.Select(p => _library.PlanMirror(p)).ToList());
            var ready = previews.Where(p => p.Plan is not null).ToList();
            var details = new List<string>();
            foreach (var preview in previews)
            {
                var place = $"{preview.SourceFolder ?? preview.Pair.SourcePath} → {preview.TargetFolder ?? preview.Pair.TargetPath}";
                if (preview.Plan is not { } plan)
                {
                    details.Add($"■ {place}: 行えません（{preview.Error}）");
                    continue;
                }
                details.Add($"■ {place}");
                var differentBytes = plan.Different.Sum(d => SizeOf(System.IO.Path.Combine(preview.SourceFolder!, d.TrimEnd('\\'))));
                details.Add($"　写す {plan.CopyFiles:N0} 件（{MoveExecutor.FormatBytes(plan.CopyBytes)}）・置き換える {plan.Different.Count:N0} 件・"
                    + $"ごみ箱へ {plan.ExtraFiles:N0} 件・同じ {plan.SameFiles:N0} 件"
                    + (plan.Renames.Count > 0 ? $"・名前を変える {plan.Renames.Count:N0} 件（中のファイル {plan.RenameFiles:N0} 件はコピーしない）" : ""));
                if (preview.FreeBytes is { } free && free < plan.CopyBytes + differentBytes)
                    details.Add($"　× バックアップ先の空きが足りないかもしれません（空き {MoveExecutor.FormatBytes(free)}）");
                AddLines(details, plan.Renames.Select(r => $"　→ {r.From}{(r.IsDirectory ? "\\" : "")} → {r.To}{(r.IsDirectory ? "\\" : "")}　… "
                    + (r.CaseOnly ? "大文字小文字が違う → バックアップ先の名前をそろえる"
                        : r.IsDirectory ? $"名前が変わった（中身 {r.Files:N0} 件が同じ）→ バックアップ先でも名前を変える"
                        : "名前が変わったらしい → 中身を読み比べて、同じならバックアップ先でも名前を変える")));
                AddLines(details, plan.Copies.Select(c => $"　＋ {c.Path}{(c.IsDirectory ? $"\\（フォルダーごと {c.Files:N0} 件）" : "")}"));
                AddLines(details, plan.Different.Select(d => $"　⇄ {d}　… 中身が違う → バックアップ先の古い方をごみ箱へ移してバックアップ元のもので置き換える"));
                AddLines(details, plan.Extras.Select(e => $"　－ {e.Path}{(e.IsDirectory ? $"\\（{e.Files:N0} 件）" : "")}　… バックアップ元にない → バックアップ先のごみ箱へ"));
                AddLines(details, plan.Unreadable.Select(u => $"　？ {u}　… 読めないので比べていません（消しません）"));
            }

            if (ready.All(p => p.Plan!.IsInSync && p.Plan.Different.Count == 0))
            {
                // 比べて変えるものがなかったときも実行として残す（このあと読み直さずに戻るので、ここで画面の日時を新しくする）
                await Task.Run(() => _library.RecordMirrorChecked(ready));
                if (IsBackupPage || IsSettingsPage)
                    await LoadBackupsAsync();
                // 読めないものがあれば、その中は比べていないので「同じ」とは言わない
                var unreadableCount = ready.Sum(p => p.Plan!.Unreadable.Count);
                StatusText = ready.Count == 0
                    ? "完全バックアップを行えませんでした（" + string.Join("・", previews.Select(p => p.Error).Distinct()) + "）"
                    : unreadableCount > 0
                    ? $"完全バックアップ: 読めないものが {unreadableCount:N0} 件あり、その中は比べていません（ほかは同じです）"
                    : ready.Count < previews.Count
                    ? "完全バックアップ: 行えた分は同じでした（" + string.Join("・", previews.Where(p => p.Plan is null).Select(p => p.Error).Distinct()) + "）"
                    : "完全バックアップ: バックアップ先はバックアップ元と同じです";
                if (ready.Count < previews.Count || unreadableCount > 0)
                    _dialogs.Confirm("完全バックアップ", "写すもの・消すものはありません。", details, "閉じる");
                return;
            }
            if (BackupProgress is { } waitingView) waitingView.Current = "確認の画面で一覧を確かめてください";
            if (!_dialogs.Confirm("完全バックアップ",
                    "バックアップ先をバックアップ元と同じにします。名前が変わっただけのものは、バックアップ先でも名前を変えます（コピーし直しません）。足りないものはコピーして照合してから置きます。"
                    + "中身が違うものはバックアップ先の古い方をごみ箱へ移してからバックアップ元のもので置き換え、バックアップ元にないものはバックアップ先のごみ箱へ移します（ごみ箱から戻せます）。",
                    details, "行う"))
            {
                StatusText = "完全バックアップをやめました";
                return;
            }

            int copied = 0, replaced = 0, recycled = 0, failed = 0, renamed = 0;
            var errors = new List<string>();
            var cancelled = false;
            // 置き換えるものの大きさはバックアップ元のファイルの大きさ（RunMirror と同じ数え方）
            long DifferentBytes(MirrorPreview p) => p.Plan!.Different.Sum(d => SizeOf(System.IO.Path.Combine(p.SourceFolder!, d.TrimEnd('\\'))));
            int Files(MirrorPreview p) => p.Plan!.Renames.Count + p.Plan.ExtraFiles + p.Plan.Different.Count + p.Plan.CopyFiles;
            long Bytes(MirrorPreview p) => p.Plan!.CopyBytes + DifferentBytes(p);
            var sizes = ready.ToDictionary(p => p, p => (Files: Files(p), Bytes: Bytes(p)));
            var totalFiles = sizes.Values.Sum(s => s.Files);
            var totalBytes = sizes.Values.Sum(s => s.Bytes);
            int doneFiles = 0;
            long doneBytes = 0;
            var reporter = BackupProgressReporter("完全バックアップ");
            foreach (var preview in ready)
            {
                if (cancel.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                var progress = Offset(reporter, doneFiles, doneBytes, totalFiles, totalBytes);
                var result = await Task.Run(() => _library.RunMirror(preview, progress, cancel));
                doneFiles += sizes[preview].Files;
                doneBytes += sizes[preview].Bytes;
                copied += result.Copied;
                replaced += result.Replaced;
                recycled += result.Recycled;
                renamed += result.Renamed;
                failed += result.Failed;
                errors.AddRange(result.Errors);
                cancelled |= result.Cancelled;
            }
            StatusText = $"完全バックアップ{(cancelled ? "を中止しました" : "")}: 写した {copied:N0} 件・置き換えた {replaced:N0} 件・ごみ箱へ {recycled:N0} 件"
                + (renamed > 0 ? $"・名前を変えた {renamed:N0} 件" : "")
                + (failed > 0 ? $"・できなかった {failed:N0} 件（{errors.FirstOrDefault()}）" : "")
                + (ready.Sum(p => p.Plan!.Unreadable.Count) is > 0 and var unreadable ? $"・読めないので比べていない {unreadable:N0} 件" : "");
        }
        finally
        {
            EndBackupProgress();
            _backupRunning = false;
        }
        if (IsBackupPage || IsSettingsPage)
            await LoadBackupsAsync();
    }

    private static long SizeOf(string path)
    {
        try
        {
            return System.IO.File.Exists(path) ? new System.IO.FileInfo(path).Length : 0;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
