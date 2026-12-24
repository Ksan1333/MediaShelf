using System.Diagnostics;
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Jobs;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// バックアップの進み具合の欄（v1.3.0。2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」。仮 UI）。
/// バックアップの画面の上と、画面下の状態欄（作業の欄）に出す。
/// </summary>
public sealed partial class BackupProgressView(string title) : ObservableObject
{
    /// <summary>何をしているか（「完全バックアップ」「中身の照合」）。</summary>
    [ObservableProperty]
    public partial string Title { get; set; } = title;

    /// <summary>0〜100。比べている間など、まだ分からないときは IsIndeterminate。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PercentText))]
    public partial double Percent { get; set; }

    /// <summary>棒の右の割合と同じに、切り捨てる。</summary>
    public string PercentText => $"{Math.Floor(Percent):0}%";

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; } = true;

    /// <summary>いま扱っているファイルの進み具合。</summary>
    [ObservableProperty]
    public partial double? FilePercent { get; set; }

    /// <summary>2 つ以上のファイルを扱っている。</summary>
    [ObservableProperty]
    public partial bool IsMany { get; set; }

    /// <summary>「1.2 GB / 5.0 GB ・ 120 / 500 件」。</summary>
    [ObservableProperty]
    public partial string Detail { get; set; } = "";

    /// <summary>いま扱っているもの。</summary>
    [ObservableProperty]
    public partial string Current { get; set; } = "";

    /// <summary>「45 MB/秒 ・ 残り 約 2 分」。</summary>
    [ObservableProperty]
    public partial string Speed { get; set; } = "";

    /// <summary>中止を押したあと。</summary>
    [ObservableProperty]
    public partial bool IsCancelling { get; set; }
}

public sealed partial class ShellViewModel
{
    /// <summary>進んでいるバックアップ（なければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackupInProgress))]
    public partial BackupProgressView? BackupProgress { get; private set; }

    public bool IsBackupInProgress => BackupProgress is not null;

    private CancellationTokenSource? _backupCancel;

    private StatusActivity? _backupActivity;

    private readonly Stopwatch _backupWatch = new();

    private BackgroundJob? _backupJob;

    private JobTurns? _backupTurns;

    /// <summary>
    /// 完全バックアップ・中身の照合の 1 段（比べる・写す・読み比べる）を、裏の作業の列に乗せる。間に確認の画面が入るので、段ごとに別の作業にする。
    /// 閉じたあとに自分で続けることはしない（次に行うとき、残りだけを確かめてから行う）。
    /// 結果が出る前に止めたら OperationCanceledException。BeginBackupProgress のあとで呼ぶ。
    /// </summary>
    private async Task<T> RunBackupJobAsync<T>(string name, Func<JobReads, T> work) where T : class
    {
        var cancel = _backupCancel!;
        T? result = null;
        ExceptionDispatchInfo? thrown = null;
        var job = _backupJob = Jobs.Queue.AddOnce(name, JobPriority.Started, turns =>
        {
            _backupTurns = turns;
            using var stop = turns.Cancel.Register(cancel.Cancel); // 列の「止める」も、画面の「中止」と同じに止める
            try
            {
                JobDisks.Forget(); // 外付けのディスクは、つなぎ直すと番号が変わる
                result = work(new JobReads(turns));
            }
            catch (Exception ex)
            {
                if (ex is not OperationCanceledException)
                    thrown = ExceptionDispatchInfo.Capture(ex);
                throw new JobFailedException(ex.Message);
            }
            return Task.CompletedTask;
        });
        var activity = _backupActivity;
        activity?.Job = job;
        try
        {
            await job.Completion;
        }
        finally
        {
            (_backupJob, _backupTurns) = (null, null);
            activity?.Waiting = null;
            activity?.Job = null;
        }
        thrown?.Throw();
        return result ?? throw new OperationCanceledException();
    }

    /// <summary>進み具合の欄を出す（比べている間は「…」だけ）。返す中止の合図は EndBackupProgress まで使える。</summary>
    private CancellationToken BeginBackupProgress(string title, string phase)
    {
        _backupCancel?.Dispose();
        _backupCancel = new CancellationTokenSource();
        ShowBackupPanel(title, phase);
        return _backupCancel.Token;
    }

    private BackupProgressView ShowBackupPanel(string title, string phase)
    {
        if (BackupProgress is not { } view)
            BackupProgress = view = new BackupProgressView(title);
        view.Title = title;
        view.Current = phase;
        view.IsIndeterminate = true;
        view.FilePercent = null;
        _backupActivity ??= BeginActivity($"{title}: {phase}", CancelBackupCommand);
        _backupActivity.Text = $"{title}: {phase}";
        _backupActivity.Show(null, null, false);
        _backupActivity.Detail = "";
        return view;
    }

    /// <summary>何件目のバックアップ先かを足して、全体の進み具合に直す（バックアップ先が 2 つ以上のとき。前の組の分は照合も済んでいる）。</summary>
    private static IProgress<BackupCopyProgress> Offset(IProgress<BackupCopyProgress> target, int files, long bytes, int totalFiles, long totalBytes) =>
        new Relay(p => target.Report(p with
        {
            DoneFiles = files + p.DoneFiles,
            TotalFiles = totalFiles,
            DoneBytes = bytes + p.DoneBytes,
            TotalBytes = totalBytes,
            CheckedBytes = p.ChecksCopies ? bytes + p.CheckedBytes : p.CheckedBytes,
        }));

    private sealed class Relay(Action<BackupCopyProgress> report) : IProgress<BackupCopyProgress>
    {
        public void Report(BackupCopyProgress value) => report(value);
    }

    /// <summary>写し始めるとき（速さを測り直す）。進み具合を受け取る IProgress を返す（UI スレッドで書き換える）。</summary>
    private IProgress<BackupCopyProgress> BackupProgressReporter(string title)
    {
        _backupWatch.Restart();
        if (BackupProgress is { } view)
            view.Title = title;
        return new ThrottledProgress<BackupCopyProgress>(p => ShowBackupProgress(title, p)); // 1 MB ごとの報告を間引く（v1.14.1）
    }

    private void ShowBackupProgress(string title, BackupCopyProgress p)
    {
        if (_backupCancel is null)
            return; // 終わったあとに届いた報告
        var view = BackupProgress ?? ShowBackupPanel(title, "");
        if (view.IsCancelling)
            return; // 「中止しています…」のまま
        // 2026-11-20 段階①: 完全バックアップは、写すのと照合の読み直しの両方で進める（前は写し終えると 100% のまま、照合の間 止まって見えた）
        var bytesKnown = p.TotalWork > 0;
        var ratio = bytesKnown ? (double)p.DoneWork / p.TotalWork : p.TotalFiles > 0 ? (double)p.DoneFiles / p.TotalFiles : 0;
        ratio = Math.Clamp(ratio, 0, 1);
        view.IsIndeterminate = false;
        view.Percent = ratio * 100;
        (view.FilePercent, view.IsMany) = (p.FilePercent, p.TotalFiles > 1);
        var bytesText = !bytesKnown ? ""
            : p.ChecksCopies
            ? $"コピー {MoveExecutor.FormatBytes(p.DoneBytes)} / {MoveExecutor.FormatBytes(p.TotalBytes)} ・ 照合 {MoveExecutor.FormatBytes(p.CheckedBytes)} ・ "
            : $"{MoveExecutor.FormatBytes(p.DoneBytes)} / {MoveExecutor.FormatBytes(p.TotalBytes)} ・ ";
        view.Detail = bytesText + $"{p.DoneFiles:N0} / {p.TotalFiles:N0} 件";
        if (p.Current is { } current)
            view.Current = p.Phase is { } phase ? $"{phase}: {current}" : current;
        view.Speed = SpeedText(p);
        if (_backupActivity is { } activity)
        {
            activity.Text = title;
            activity.Show(ratio * 100, view.FilePercent, view.IsMany);
            activity.Detail = view.Speed.Length > 0 ? $"{view.Detail} ・ {view.Speed}" : view.Detail;
            _backupTurns?.Report(activity.Percent, view.Detail, view.FilePercent, view.IsMany);
        }
    }

    /// <summary>大きさの分かる写しでは、2 秒たってから速さと残り時間を出す。</summary>
    private string SpeedText(BackupCopyProgress p)
    {
        var seconds = _backupWatch.Elapsed.TotalSeconds;
        if (p.TotalWork <= 0 || seconds < 2 || p.DoneWork <= 0)
            return "";
        var perSecond = p.DoneWork / seconds;
        var left = (p.TotalWork - p.DoneWork) / perSecond;
        return $"{MoveExecutor.FormatBytes((long)perSecond)}/秒 ・ 残り {RemainingText(left)}";
    }

    public static string RemainingText(double seconds) => seconds switch
    {
        < 1 => "まもなく",
        < 60 => $"約 {Math.Ceiling(seconds):0} 秒",
        < 3600 => $"約 {Math.Ceiling(seconds / 60):0} 分",
        _ => HoursText((long)Math.Ceiling(seconds / 60)),
    };

    private static string HoursText(long minutes) => $"約 {minutes / 60} 時間 {minutes % 60} 分";

    private void EndBackupProgress()
    {
        if (_backupActivity is { } activity)
            EndActivity(activity);
        _backupActivity = null;
        BackupProgress = null;
        _backupWatch.Reset();
        _backupCancel?.Dispose();
        _backupCancel = null;
    }

    /// <summary>画面の書き出し（§7.3）だけで使う: 架空の完全バックアップの途中の状態を出す（ファイルは写さない）。</summary>
    internal Task ShowBackupProgressSample()
    {
        BeginBackupProgress("完全バックアップ", "バックアップ元とバックアップ先を比べています…");
        ShowBackupProgress("完全バックアップ", new BackupCopyProgress(132, 480, 1_610_612_736, 4_831_838_208, @"架空のゲームのセーブ\slot12.sav")
        {
            ChecksCopies = true,
            CheckedBytes = 1_476_395_008,
            Phase = "照合しています",
            FilePercent = 72,
        });
        if (BackupProgress is { } view)
            view.Speed = $"{MoveExecutor.FormatBytes(48_234_496)}/秒 ・ 残り {RemainingText(67)}";
        return Task.CompletedTask;
    }

    /// <summary>「中止」: いま写しているものを片付けて止める（写し終えたものはそのまま）。</summary>
    [RelayCommand]
    private void CancelBackup()
    {
        if (_backupCancel is null || BackupProgress is not { } view)
            return;
        view.IsCancelling = true;
        view.Current = "中止しています…（いま扱っているものを片付けています）";
        _backupCancel.Cancel();
        if (_backupJob is { } job)
            Jobs.Queue.Stop(job); // 順番を待っている・休んでいる間でも止める
    }
}
