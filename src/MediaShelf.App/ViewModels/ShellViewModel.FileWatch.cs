using System.IO;
using System.Runtime.ExceptionServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>前にファイルの見張りで調べたときのこと（設定に覚える）。Left は、まだ読んでいない数。</summary>
public sealed record WatchMemo(DateTime AtUtc, int Left);

/// <summary>見張りの画面の「確かめてほしいファイル」の 1 行。</summary>
public sealed class WatchRow(WatchedFile file)
{
    public WatchedFile File { get; } = file;

    public string Name { get; } = Path.GetFileName(file.Path);

    public string Folder { get; } = Path.GetDirectoryName(file.Path) ?? "";

    public bool IsBroken => File.State == WatchState.Broken;

    public string StateText => IsBroken ? "壊れた疑い" : File.Detail is { Length: > 0 } detail ? $"読めない（{detail}）" : "読めない";

    public bool CanRestore => File.CopyPath is not null;

    public string NoteText => (File.OkAtUtc is { } at ? $"最後に正常だった日 {at.ToLocalTime():yyyy-MM-dd}" : IsBroken ? "前に読んだときと中身が違います" : "初めて調べたときから開けません")
        + (CanRestore ? "・バックアップに正しいコピーがあります" : "・戻せるコピーはありません");
}

// 壊れたファイルの見張り（docs/design/features/integrity.md）。お手入れの中の 1 枚で、見つけるだけ。戻すのは、押したものだけ。
public sealed partial class ShellViewModel
{
    public const string WatchLabel = "ファイルの見張り";

    /// <summary>画面に並べる行の上限（ディスクごと読めないときに、何万行も作らない）。</summary>
    private const int WatchRowLimit = 500;

    private const string WatchJobKind = "watch";

    /// <summary>使っていないときの見張りで、読むものがなくなったら、次に見に行くまで空ける時間。</summary>
    private static readonly TimeSpan IdleWatchEvery = TimeSpan.FromHours(24);

    /// <summary>使っていないときの見張りを始められなかった・失敗したときに、やり直すまで空ける時間。</summary>
    private static readonly TimeSpan IdleWatchRetry = TimeSpan.FromMinutes(30);

    private WatchMemo? _lastWatch;
    private (int Checked, int Broken, int Unreadable)? _watchCounts;
    private BackgroundJob? _watchJob;
    private bool _watchIsIdle;
    private int _watchLocked;
    private DateTime _idleWatchFrom = DateTime.MinValue;
    private (DateTime At, long Bytes)? _watchStart;
    private int? _watchLeftNow;

    public bool IsWatchPage => SelectedNav?.IsWatch == true;

    /// <summary>画面を開いたときの読み込み（テストで待つ）。</summary>
    internal Task WatchLoading { get; private set; } = Task.CompletedTask;

    /// <summary>使っていないときに始めた見張り（テストで待つ）。</summary>
    internal Task IdleWatching { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchHeading), nameof(WatchAction), nameof(WatchLeftText))]
    public partial bool IsWatching { get; set; }

    /// <summary>PC を使っていないときに、少しずつ調べる。</summary>
    [ObservableProperty]
    public partial bool WatchWhenIdle { get; set; }

    partial void OnWatchWhenIdleChanged(bool value)
    {
        if (!value && _watchIsIdle)
            StopWatch();
        SaveSettings();
    }

    /// <summary>進んでいる割合（null は数えている途中）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWatchCounting))]
    public partial double? WatchPercent { get; set; }

    public bool IsWatchCounting => WatchPercent is null;

    /// <summary>今読んでいるファイルの進み具合。</summary>
    [ObservableProperty]
    public partial double? WatchFilePercent { get; private set; }

    [ObservableProperty]
    public partial string WatchProgressText { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<WatchRow> WatchRows { get; set; } = [];

    public int WatchProblemCount => _watchCounts is { } c ? c.Broken + c.Unreadable : 0;

    public bool HasWatchProblems => WatchProblemCount > 0;

    public string WatchHeading => IsWatching ? "調べています…" : _lastWatch is { } last ? $"{Ago(DateTime.UtcNow - last.AtUtc)}に調べました" : "まだ調べていません";

    public string WatchAction => IsWatching ? "中止" : "調べる";

    public string WatchCheckedText => _watchCounts is { } c ? $"{c.Checked:N0}" : "…";

    /// <summary>まだのファイル（調べるまでは、何件あるか分からない）。</summary>
    public string WatchLeftText => IsWatching ? _watchLeftNow is { } now ? $"{now:N0}" : "…" : _lastWatch is { } last ? $"{last.Left:N0}" : "—";

    public string WatchBrokenText => _watchCounts is { } c ? $"{c.Broken:N0}" : "…";

    public string WatchUnreadableText => _watchCounts is { } c ? $"{c.Unreadable:N0}" : "…";

    public string WatchProblemsHeading => $"確かめてほしいファイル（{WatchProblemCount:N0} 件）"
        + (_watchLocked > 0 ? $"　うち {_watchLocked:N0} 件は鍵付きのコレクションの作品（鍵を開けると名前が出ます）" : "")
        + (WatchProblemCount > WatchRowLimit ? $"　最初の {WatchRowLimit:N0} 件を出しています" : "");

    /// <summary>数と、確かめてほしいファイルを読み直す。</summary>
    internal async Task LoadWatchAsync()
    {
        if (!IsFeatureOn(Feature.Watch) || _library is null)
            return;
        var (counts, problems, locked) = await Task.Run(() =>
        {
            var all = _library.GetWatchProblems();
            var shown = all.Count == 0 || _library.LockedFiles() is not { } files ? all : [.. all.Where(p => !files.Contains(p.Full ?? p.Path))];
            return (_library.CountWatched(), shown, all.Count - shown.Count);
        });
        _watchLocked = locked;
        ShowWatch(counts, problems);
    }

    private void ShowWatch((int Checked, int Broken, int Unreadable) counts, IReadOnlyList<WatchedFile> problems)
    {
        _watchCounts = counts;
        // 壊れた疑いを先に
        WatchRows = [.. problems.OrderBy(p => p.State == WatchState.Unreadable).Take(WatchRowLimit).Select(p => new WatchRow(p))];
        RaiseWatch();
    }

    private void RaiseWatch()
    {
        foreach (var name in new[] { nameof(WatchCheckedText), nameof(WatchLeftText), nameof(WatchBrokenText), nameof(WatchUnreadableText), nameof(WatchProblemCount),
            nameof(HasWatchProblems), nameof(WatchProblemsHeading), nameof(WatchHeading) })
            OnPropertyChanged(name);
    }

    private void RefreshWatchCare(DateTime nowUtc)
    {
        var (_, broken, unreadable) = _watchCounts ?? default;
        _watchCare.State = IsWatching ? "調べています…"
            : broken > 0 ? $"壊れた疑いが {broken:N0} 件"
            : unreadable > 0 ? $"読めないものが {unreadable:N0} 件"
            : _lastWatch is null ? "まだ調べていません" : _watchCounts is null ? "…" : "壊れたファイルはありません";
        _watchCare.Detail = IsWatching ? WatchProgressText
            : _lastWatch is not { } last ? "壊れたファイルと、開けないファイルを探します"
            : (broken > 0 && unreadable > 0 ? $"読めないもの {unreadable:N0} 件・" : "") + $"{Ago(nowUtc - last.AtUtc)}に調べた" + (last.Left > 0 ? $"・まだのファイル {last.Left:N0} 件" : "");
        _watchCare.NeedsAttention = !IsWatching && broken + unreadable > 0;
        _watchCare.Percent = !IsWatching ? null : WatchPercent ?? -1;
        _watchCare.Action = IsWatching ? "中止" : broken + unreadable > 0 ? "見る" : "調べる";
    }

    /// <summary>「調べる」・「中止」。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleWatchAsync()
    {
        if (IsWatching)
            StopWatch();
        else
            await RunWatchAsync(idle: false);
    }

    private void StopWatch()
    {
        if (_watchJob is { } job)
            Jobs.Queue.Stop(job);
    }

    private async Task RunWatchAsync(bool idle)
    {
        if (IsWatching || !IsFeatureOn(Feature.Watch))
            return;
        _watchIsIdle = idle;
        _watchLeftNow = null;
        _watchStart = null;
        (WatchPercent, WatchFilePercent) = (null, null);
        WatchProgressText = "ファイルを数えています";
        IsWatching = true;
        var activity = BeginActivity("ファイルを調べています…", ToggleWatchCommand);
        JobTurns? running = null;
        try
        {
            var progress = new ThrottledProgress<WatchProgress>(p =>
            {
                ShowWatchProgress(p, DateTime.UtcNow);
                activity.Show(WatchPercent, WatchFilePercent, p.TotalFiles > 1);
                activity.Detail = WatchProgressText;
                running?.Report(WatchPercent, WatchProgressText, WatchFilePercent, p.TotalFiles > 1);
            });
            WatchResult? result = null;
            ExceptionDispatchInfo? thrown = null;
            var job = _watchJob = Jobs.Queue.AddOnce("ファイルを調べる", idle ? JobPriority.Scheduled : JobPriority.Started, turns =>
            {
                running = turns;
                try
                {
                    JobDisks.Forget(); // 外付けのディスクは、つなぎ直すと番号が変わる
                    WatchResult Run() => _library.RunWatch(includeProblems: !idle, progress, turns.Cancel, new JobReads(turns));
                    result = idle ? BackgroundIo.Run(Run) : Run();
                }
                catch (Exception ex)
                {
                    thrown = ExceptionDispatchInfo.Capture(ex);
                    throw new JobFailedException(ex.Message);
                }
                return Task.CompletedTask;
            }, idle ? "" : WatchJobKind, idle ? null : "all");
            activity.Job = job;
            await job.Completion;
            thrown?.Throw();
            if (result is { Error: { } error })
            {
                if (!idle)
                    StatusText = error;
                return;
            }
            if (result is not { } done)
                return; // 始まる前に止めた
            // 数えている途中で止めたときは、残りの数が分からないので、前のまま
            if (!done.Cancelled || done.Checked + done.Left > 0)
                _lastWatch = new WatchMemo(DateTime.UtcNow, done.Left);
            if (idle && !done.Cancelled)
                _idleWatchFrom = DateTime.UtcNow + IdleWatchEvery;
            SaveSettings();
            await LoadWatchAsync();
            if (!idle)
                StatusText = done.Cancelled ? "調べるのを中止しました（次は続きから調べます）"
                    : WatchProblemCount > 0 ? $"確かめてほしいファイルが {WatchProblemCount:N0} 件あります" : "壊れたファイルはありませんでした";
        }
        finally
        {
            EndActivity(activity);
            _watchJob = null;
            _watchIsIdle = false;
            IsWatching = false;
            RaiseWatch();
        }
    }

    internal void ShowWatchProgress(WatchProgress p, DateTime now)
    {
        if (p.Counting)
        {
            WatchProgressText = $"ファイルを数えています（{p.DoneFiles:N0} 件）";
            return;
        }
        WatchPercent = p.TotalBytes > 0 ? 100.0 * p.DoneBytes / p.TotalBytes : 100;
        WatchFilePercent = p.File;
        _watchLeftNow = p.TotalFiles - p.DoneFiles;
        var start = _watchStart ??= (now, p.DoneBytes);
        var text = $"{p.DoneFiles:N0} / {p.TotalFiles:N0} 件・{MoveExecutor.FormatBytes(p.DoneBytes)} / {MoveExecutor.FormatBytes(p.TotalBytes)}";
        var (elapsed, read) = ((now - start.At).TotalSeconds, p.DoneBytes - start.Bytes);
        if (elapsed >= 3 && read > 0)
            text += "・残り " + FormatRemaining(TimeSpan.FromSeconds(elapsed * (p.TotalBytes - p.DoneBytes) / read));
        WatchProgressText = text;
        OnPropertyChanged(nameof(WatchLeftText));
    }

    /// <summary>前に閉じたときに途中だった「調べる」を続ける。</summary>
    private async Task ResumeWatchAsync()
    {
        if (Jobs.Queue.TakeUnfinished(WatchJobKind).Count > 0)
            await RunWatchAsync(idle: false);
    }

    /// <summary>PC を使っていない間だけ、少しずつ調べる（App が 2 秒ごとに呼ぶ）。使い始めたら止め、次に使わなくなったら続きから。</summary>
    internal void UpdateIdleWatch(bool away, DateTime nowUtc)
    {
        if (!away)
        {
            if (_watchIsIdle)
                StopWatch();
            if (_idleWatchFrom - nowUtc <= IdleWatchRetry)
                _idleWatchFrom = DateTime.MinValue; // 次に使わなくなったら、すぐ続ける（読むものがなくなったあとは、1 日空ける）
        }
        else if (WatchWhenIdle && !IsWatching && nowUtc >= _idleWatchFrom && !Jobs.HasWork && IsFeatureOn(Feature.Watch) && !IsViewerOnly)
        {
            _idleWatchFrom = nowUtc + IdleWatchRetry;
            IdleWatching = RunWatchAsync(idle: true);
        }
    }

    [RelayCommand]
    private void RevealWatched(WatchRow? row)
    {
        if (row is not null)
            ShowPlaceOf(row.File.Path, row.Name);
    }

    /// <summary>「バックアップから戻す…」: 確かめてから、壊れた方をごみ箱へ移して、正しいコピーに替える。</summary>
    [RelayCommand]
    private async Task RestoreWatchedAsync(WatchRow? row)
    {
        if (row is not { File.CopyPath: { } copy })
            return;
        if (!_dialogs.Confirm("バックアップから戻しますか？", $"「{row.Name}」を、バックアップの正しいコピーに替えます。今のファイルはごみ箱へ移します。",
                [$"戻す場所: {row.Folder}", $"使うコピー: {copy}"], "戻す"))
            return;
        var activity = BeginActivity($"「{row.Name}」を戻しています…");
        try
        {
            var error = await Task.Run(() => _library.RestoreFromBackup(row.File.Path));
            StatusText = error is null ? $"「{row.Name}」をバックアップから戻しました（壊れた方はごみ箱にあります）" : $"戻せませんでした: {error}";
        }
        finally
        {
            EndActivity(activity);
        }
        await LoadWatchAsync();
    }

    /// <summary>画面の書き出し用の見本（名前・数は架空）。</summary>
    internal void SeedWatch()
    {
        _lastWatch = new WatchMemo(DateTime.UtcNow.AddDays(-12), 12_880);
        static DateTime Day(int month, int day) => new(2026, month, day, 3, 0, 0, DateTimeKind.Utc);
        static WatchedFile Sample(string path, WatchState state, DateTime? ok, string? detail = null, string? copy = null) =>
            new(path, 1, "0", "", state, DateTime.UtcNow, ok, detail, copy);
        ShowWatch((184_203, 3, 1),
        [
            Sample(@"D:\見本\写真\2019\見本の写真 041.jpg", WatchState.Broken, Day(9, 2), copy: @"E:\控え\見本の写真 041.jpg"),
            Sample(@"D:\見本\本\シリーズ\見本の本 第3巻.zip", WatchState.Broken, Day(8, 17), copy: @"E:\控え\見本の本 第3巻.zip"),
            Sample(@"D:\見本\動画\2015\見本の発表会.mp4", WatchState.Broken, Day(6, 30)),
            Sample(@"D:\見本\書類\見本の書類 004.pdf", WatchState.Unreadable, null, "PDF が壊れているため読めません"),
        ]);
        RefreshCare();
    }
}
