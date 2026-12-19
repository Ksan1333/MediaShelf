using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>バックアップの画面の「中身が合わないファイル」の 1 行。</summary>
public sealed class MirrorProblemRow(MirrorVerifyProblem problem, string pairTitle, string sourcePath, string targetPath)
{
    public MirrorVerifyProblem Problem { get; } = problem;

    public string SourcePath { get; } = sourcePath;

    public string TargetPath { get; } = targetPath;

    public string KindText { get; } = problem.Kind switch
    {
        MirrorVerifyProblem.SourceUnreadable => "バックアップ元を読めない",
        MirrorVerifyProblem.TargetUnreadable => "バックアップ先を読めない",
        MirrorVerifyProblem.SourceBroken => "バックアップ元が壊れている",
        MirrorVerifyProblem.TargetBroken => "バックアップ先が壊れている",
        _ => "中身が違う",
    };

    public string PathText => Problem.Path;

    public string DetailText { get; } = pairTitle + (problem.Detail is { Length: > 0 } detail ? $"  ·  {detail}" : "");
}

// 中身の照合（2026-11-10 ユーザー希望「壊れたファイルに気づかないは直してください」）。完全バックアップの「実行…」は大きさと更新日時で比べるので、
// 中身だけ壊れたファイルに気づけない。両方を読み比べて知らせる。何 TB もあると何時間もかかるので実行とは別にし、止めても続きから行う。
// どちらが壊れたかは、ファイルの見張りで取った指紋があるときだけ分かる。アプリは直さない。
public sealed partial class ShellViewModel
{
    /// <summary>一覧に出す行の上限（ドライブ全体がおかしいと数が多くなる）。</summary>
    private const int ProblemListLimit = 200;

    public ObservableCollection<MirrorProblemRow> MirrorProblems { get; } = [];

    /// <summary>問題の数（一覧の上限で切る前）。</summary>
    public int MirrorProblemCount { get; private set; }

    public bool HasMirrorProblems => MirrorProblemCount > 0;

    public string MirrorProblemsHeading => $"中身が合わないファイル（{MirrorProblemCount:N0} 件）";

    public string MirrorProblemsNote =>
        // 2026-11-13「画面の上の説明文もすっきりさせてください」: 2 文にした
        "中身が違うか、読めないファイルです。「元を開く」「先を開く」で両方の場所を確かめてください。"
        + "先が壊れているなら、先のファイルを消して「実行…」でコピーし直せます。元が壊れているなら、「ファイルの見張り」で調べると、先から戻せます。"
        + (MirrorProblemCount > ProblemListLimit ? $"（最初の {ProblemListLimit:N0} 件を出しています）" : "");

    /// <summary>行の右クリック「中身を照合…」。前回が途中なら続きから。</summary>
    [RelayCommand]
    private Task VerifyMirrorAsync(MirrorRow? row) => row is null ? Task.CompletedTask : RunVerifyAsync(row.Pair, restart: false);

    /// <summary>行の右クリック「中身を最初から照合…」（途中のときだけ出す）。</summary>
    [RelayCommand]
    private Task RestartVerifyMirrorAsync(MirrorRow? row) => row is null ? Task.CompletedTask : RunVerifyAsync(row.Pair, restart: true);

    private async Task RunVerifyAsync(MirrorPair pair, bool restart)
    {
        if (_backupRunning)
        {
            StatusText = "バックアップの実行中です。終わってからもう一度押してください";
            return;
        }
        _backupRunning = true;
        try
        {
            var cancel = BeginBackupProgress("中身の照合", "照合するファイルの一覧を作っています…");
            StatusText = "";
            MirrorVerifyPreview preview;
            try
            {
                preview = await RunBackupJobAsync("中身の照合の前に比べる", reads =>
                {
                    MirrorVerifyPreview? found = null;
                    reads.Read(_library.MirrorFolders([pair]), () => found = _library.PlanMirrorVerify(pair, restart, cancel));
                    return found!;
                });
            }
            catch (OperationCanceledException)
            {
                StatusText = "中身の照合をやめました";
                return;
            }
            if (preview.Error is { } error)
            {
                StatusText = $"中身を照合できません: {error}";
                return;
            }
            var details = new List<string>
            {
                $"■ {preview.SourceFolder} → {preview.TargetFolder}",
                $"　照合する {preview.Files.Count:N0} 件（{MoveExecutor.FormatBytes(preview.TotalBytes)}）" + (preview.Resuming ? "　… 前回の続きから" : ""),
            };
            if (preview.NotCompared > 0)
                details.Add($"　揃っていない {preview.NotCompared:N0} 件は照合しません（先に「実行…」で揃えてください）");
            AddLines(details, preview.Unreadable.Select(u => $"　？ {u}　… 読めないので照合しません"));
            if (BackupProgress is { } waitingView)
                waitingView.Current = "確認の画面で確かめてください";
            if (!_dialogs.Confirm("中身を照合",
                    "バックアップ元とバックアップ先の両方を最後まで読み比べます。ファイルは変えません。大きいと何時間もかかりますが、中止しても次は続きから行えます。",
                    details, "照合する"))
            {
                StatusText = "中身の照合をやめました";
                return;
            }
            var progress = BackupProgressReporter("中身の照合");
            try
            {
                var result = await RunBackupJobAsync("中身の照合", reads =>
                    BackgroundIo.Run(() => _library.RunMirrorVerify(preview, progress, cancel, reads))); // 2026-11-23: ビューア・動画の読み込みを先に通す
                StatusText = VerifyResultText(result, preview);
            }
            catch (OperationCanceledException)
            {
                StatusText = "中身の照合をやめました"; // 始まる前に止めた
                return;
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

    private static string VerifyResultText(MirrorVerifyResult result, MirrorVerifyPreview preview)
    {
        var found = result.TotalProblems > 0 ? $"合わないファイルが {result.TotalProblems:N0} 件あります（バックアップの画面で確かめてください）" : "";
        if (result.Stopped is { } stopped)
            return $"中身の照合を止めました（{stopped}）。つなぎ直すと続きから行えます。{found}";
        if (result.Cancelled)
            return $"中身の照合を中止しました（{result.Checked:N0} 件まで。次は続きから行います）。{found}";
        var skipped = preview.NotCompared > 0 || preview.Unreadable.Count > 0 || result.Changed > 0
            ? "。照合していないものがあります（バックアップの画面の行で内訳を見られます）"
            : "";
        return found.Length > 0
            ? $"中身の照合が終わりました: {found}{skipped}"
            : $"中身の照合が終わりました: {result.Checked:N0} 件を読み比べ、合わないものはありません{skipped}";
    }

    /// <summary>「確認した」: 一覧から外す（ファイルには触れない）。</summary>
    [RelayCommand]
    private async Task DismissMirrorProblemAsync(MirrorProblemRow? row)
    {
        if (row is null)
            return;
        await Task.Run(() => _library.DismissMirrorVerifyProblem(row.Problem));
        await LoadBackupsAsync();
    }

    [RelayCommand]
    private void RevealMirrorProblemSource(MirrorProblemRow? row) => RevealProblem(row?.SourcePath);

    [RelayCommand]
    private void RevealMirrorProblemTarget(MirrorProblemRow? row) => RevealProblem(row?.TargetPath);

    private void RevealProblem(string? path)
    {
        if (path is not null)
            ShowPlaceOf(path);
    }
}
