using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

// お手入れ › 掃除（2026-12-15 の「データの掃除」。2026-12-16 に設定の「データ」から移した）。
// フォルダーを大きく入れ替えると、前の場所の作品の記録とサムネイルが残る（持ち主の PC では、記録 30 万件・使っていないサムネイル 2GB・DB の中の空き 0.7GB）。
// 「調べる」で量を出し、選んだものだけを、確かめてから消す。作品のファイルには触らない。自動では調べも消しもしない。
public sealed partial class ShellViewModel
{
    /// <summary>調べた結果（まだ調べていない・消したあとは null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCleanup), nameof(HasNoCleanup))]
    public partial CleanupReport? Cleanup { get; private set; }

    public bool HasCleanup => Cleanup is not null;

    public bool HasNoCleanup => Cleanup is null;

    /// <summary>前の掃除の結果・始められない理由（なければ空）。</summary>
    [ObservableProperty]
    public partial string CleanupNote { get; private set; } = "";

    [ObservableProperty]
    public partial bool CleanThumbnails { get; set; } = true;

    /// <summary>見つからない作品の記録も消す（ふだんは選ばない。ファイルを元の場所に戻したときに、前のタグなどを引き継げなくなるため）。</summary>
    [ObservableProperty]
    public partial bool CleanRecords { get; set; }

    /// <summary>お気に入り・自分で付けたタグ・見た位置などのある記録も消す。</summary>
    [ObservableProperty]
    public partial bool CleanMarkedRecords { get; set; }

    private bool _cleanDatabase = true;

    /// <summary>DB を詰める（記録を消すときは、いつも詰める。消しただけでは DB の中の空きになり、ディスクは空かない）。</summary>
    public bool CleanDatabase
    {
        get => _cleanDatabase || CleanRecords;
        set
        {
            if (SetProperty(ref _cleanDatabase, value))
                RaiseCleanup();
        }
    }

    public bool CanChooseCleanDatabase => !CleanRecords && Cleanup is { Database.Free: > 0 };

    public bool HasUnusedThumbnails => Cleanup is { Thumbnails: > 0 };

    public bool HasMissingRecords => Cleanup is { Missing.Total: > 0 };

    public bool CanChooseMarkedRecords => CleanRecords && Cleanup is { Missing.Marked: > 0 };

    public string CleanupThumbnailText => Cleanup switch
    {
        null => "",
        { Thumbnails: 0 } => "ありません",
        var r => $"{r.Thumbnails:N0} 枚・{WorkRow.FormatSize(r.ThumbnailBytes)}",
    };

    public string CleanupRecordText => Cleanup switch
    {
        null => "",
        { Missing.Total: 0 } => "ありません",
        var r => $"{r.Records(CleanMarkedRecords):N0} 件・約 {WorkRow.FormatSize(r.EstimateRecordBytes(CleanMarkedRecords))}",
    };

    public string CleanupMarkedText => $"お気に入り・自分で付けたタグ・見た位置などのある {Cleanup?.Missing.Marked ?? 0:N0} 件も消す";

    public string CleanupDatabaseText => Cleanup switch
    {
        null => "",
        { Database.Free: 0 } => "ありません",
        var r => WorkRow.FormatSize(r.Database.Free),
    };

    /// <summary>選んだ分で空く大きさ。</summary>
    public string CleanupTotalText
    {
        get
        {
            if (ChosenCleanup is not { } choice)
                return "消すものを選んでください";
            var bytes = (choice.Thumbnails ? Cleanup!.ThumbnailBytes : 0)
                + (choice.MissingRecords ? Cleanup!.EstimateRecordBytes(choice.MarkedRecords) : 0)
                + (choice.Compact ? Cleanup!.Database.Free : 0);
            return $"約 {WorkRow.FormatSize(bytes)} 空きます";
        }
    }

    /// <summary>選んだもの（何も選んでいなければ null）。</summary>
    private CleanupChoice? ChosenCleanup
    {
        get
        {
            if (Cleanup is not { } report)
                return null;
            var records = CleanRecords && report.Records(CleanMarkedRecords) > 0;
            var choice = new CleanupChoice(CleanThumbnails && report.Thumbnails > 0, records, records && CleanMarkedRecords,
                records || (CleanDatabase && report.Database.Free > 0));
            return choice is { Thumbnails: false, MissingRecords: false, Compact: false } ? null : choice;
        }
    }

    partial void OnCleanupChanged(CleanupReport? value) => RaiseCleanup();
    partial void OnCleanThumbnailsChanged(bool value) => RaiseCleanup();
    partial void OnCleanRecordsChanged(bool value) => RaiseCleanup();
    partial void OnCleanMarkedRecordsChanged(bool value) => RaiseCleanup();

    private void RaiseCleanup()
    {
        OnPropertyChanged(nameof(CleanDatabase));
        OnPropertyChanged(nameof(CanChooseCleanDatabase));
        OnPropertyChanged(nameof(HasUnusedThumbnails));
        OnPropertyChanged(nameof(HasMissingRecords));
        OnPropertyChanged(nameof(CanChooseMarkedRecords));
        OnPropertyChanged(nameof(CleanupThumbnailText));
        OnPropertyChanged(nameof(CleanupRecordText));
        OnPropertyChanged(nameof(CleanupMarkedText));
        OnPropertyChanged(nameof(CleanupDatabaseText));
        OnPropertyChanged(nameof(CleanupTotalText));
        RunCleanupCommand.NotifyCanExecuteChanged();
    }

    /// <summary>画面の書き出し用: 調べたあと（done なら消したあと）の見本。数は架空。</summary>
    internal void SeedCleanup(bool done, bool records)
    {
        if (done)
        {
            CleanupNote = DescribeCleanup(new CleanupResult(12_340, 56_700, 1_610_612_736));
            return;
        }
        Cleanup = new CleanupReport(12_340, 561_000_000, new Data.MissingRecords(56_789, 89, 120_000), new Data.DatabaseSize(1_500_000_000, 310_000_000));
        CleanRecords = records;
    }

    /// <summary>画面の書き出し用: 掃除の途中の窓（数は架空）。</summary>
    internal static System.Windows.Window CleanupWindowSample() =>
        Views.BlockingWorkWindow.Sample(CleanupHeading, CleanupAbout, DescribeCleanupProgress(new CleanupProgress(CleanupStage.Thumbnails, 4_567, 12_340)));

    private const string CleanupHeading = "データを掃除しています";

    private const string CleanupAbout = "作品のファイルは変えません。途中で中止しても、ライブラリは壊れません（消したサムネイルは、見たときに作り直します）。";

    /// <summary>どの窓でも、まだ「元に戻す」で戻せる作品（記録を「見つからない」にして残してある）。</summary>
    private IReadOnlyCollection<string> UndoableWorks() =>
        [.. (Group?.Shells ?? [this]).SelectMany(s => s._undoSteps).SelectMany(s => s.Works ?? []).Distinct()];

    /// <summary>
    /// 走査などの途中で、今は始められない理由（始められるなら null）。「裏の作業」の知らせ（「新しく使える機能があります」など）は作業ではないので数えない。
    /// IsShort は、待てばすぐ終わるもの（走査は、保存のたびに数秒ずつ走る）。
    /// </summary>
    internal (string Text, bool IsShort)? CleanupBlocker()
    {
        var shells = Group?.Shells ?? [this];
        if (shells.Any(s => s.IsScanning))
            return ("走査が終わるのを待っています。終わると始めます…", true);
        if (shells.Any(s => s.IsExecuting || s._undoing || !s.FileWork.IsCompleted))
            return ("ファイルの操作が終わるのを待っています。終わると始めます…", true);
        var running = shells.SelectMany(s => s.WorkActivities).Select(a => a.Text.Split('…', '（', ':')[0].Trim()).Where(t => t.Length > 0).Distinct().ToList();
        return running.Count == 0 ? null : ($"{string.Join("・", running.Select(t => $"「{t}」"))}が終わるか、左の一覧の下の「動いている」から中止してから、もう一度押してください。", false);
    }

    [RelayCommand]
    private async Task MeasureCleanupAsync()
    {
        CleanupNote = "";
        var keep = UndoableWorks();
        try
        {
            var report = await Task.Run(() => _library.MeasureCleanup(_thumbnails, keep));
            CleanRecords = CleanMarkedRecords = false; // 調べるたびに、消さないほうへ戻す
            Cleanup = report;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            CleanupNote = $"調べられませんでした: {ex.Message}";
        }
    }

    private bool CanRunCleanup => ChosenCleanup is not null;

    /// <summary>走査などが終わるのを待っている（「やめる」を出す）。</summary>
    [ObservableProperty]
    public partial bool IsCleanupWaiting { get; private set; }

    /// <summary>
    /// 走査とファイルの操作が終わるのを待つ（2027-01-02 ユーザー「掃除をしようとすると走査が終わってからやってくださいと言われる」: 前は待たずに断っていた）。
    /// 始められるなら true。長くかかる作業が動いていれば、理由を出して false。
    /// </summary>
    private async Task<bool> WaitToCleanAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (CleanupBlocker() is { } busy)
            {
                CleanupNote = busy.Text;
                if (!busy.IsShort)
                    return false;
                IsCleanupWaiting = true;
                await Task.Delay(200, cancellationToken);
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            CleanupNote = "掃除をやめました。何も消していません。";
            return false;
        }
        finally
        {
            IsCleanupWaiting = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRunCleanup), IncludeCancelCommand = true)]
    private async Task RunCleanupAsync(CancellationToken cancellationToken)
    {
        if (ChosenCleanup is not { } choice)
            return;
        if (CleanupBlocker() is { IsShort: false } busy)
        {
            CleanupNote = busy.Text;
            return;
        }
        if (!_dialogs.Confirm(choice is { Thumbnails: false, MissingRecords: false } ? "データベースを詰めますか？" : "選んだデータを消しますか？",
                "作品のファイルは消しません。終わるまで、MediaShelf のほかの操作はできません。", CleanupDetails(choice),
                choice is { Thumbnails: false, MissingRecords: false } ? "詰める" : "消す"))
            return;
        if (!await WaitToCleanAsync(cancellationToken))
            return;
        var keep = UndoableWorks();
        var result = new CleanupResult();
        await _dialogs.RunBlockingAsync(CleanupHeading, CleanupAbout,
            (progress, cancel) => result = _library.Clean(choice, _thumbnails, keep, new CleanupProgressText(progress), cancel));
        Cleanup = null;
        StatusText = CleanupNote = DescribeCleanup(result);
        MediaShelf.App.Collect.CrashLog.Write($"データの掃除 {CleanupNote}");
    }

    /// <summary>確かめる画面に出す、することの一覧。</summary>
    private List<string> CleanupDetails(CleanupChoice choice)
    {
        var lines = new List<string>();
        if (choice.Thumbnails)
            lines.Add($"使っていないサムネイル {Cleanup!.Thumbnails:N0} 枚（{WorkRow.FormatSize(Cleanup.ThumbnailBytes)}）を消します。");
        if (choice.MissingRecords)
        {
            lines.Add($"見つからない作品の記録 {Cleanup!.Records(choice.MarkedRecords):N0} 件を消します。元には戻せません。");
            if (choice.MarkedRecords && Cleanup.Missing.Marked > 0)
                lines.Add($"このうち {Cleanup.Missing.Marked:N0} 件には、お気に入り・自分で付けたタグ・見た位置などがあります。");
        }
        if (choice.Compact)
            lines.Add("データベースを詰めて、使っていない場所をディスクに戻します。");
        if (choice.MissingRecords)
            lines.Add("全部で数分かかります。");
        return lines;
    }

    /// <summary>終わったあとの知らせ。</summary>
    internal static string DescribeCleanup(CleanupResult result)
    {
        var removed = new List<string>();
        if (result.Thumbnails > 0)
            removed.Add($"使っていないサムネイル {result.Thumbnails:N0} 枚");
        if (result.Records > 0)
            removed.Add($"見つからない作品の記録 {result.Records:N0} 件");
        var text = result.Error is { } error ? $"終わりまでできませんでした（{error}）。" : result.Cancelled ? "途中で中止しました。" : "";
        if (result.FreedBytes > 0)
            text += $"{WorkRow.FormatSize(result.FreedBytes)} 空きました。";
        if (removed.Count > 0)
            text += string.Join("と", removed) + "を消しました。";
        return text.Length > 0 ? text : "減らせるものはありませんでした。";
    }

    /// <summary>掃除の進み具合を、進み具合の窓の文にする。</summary>
    internal static BlockingProgress DescribeCleanupProgress(CleanupProgress value)
    {
        double? percent = value.Total > 0 ? 100.0 * value.Done / value.Total : null;
        return new BlockingProgress(value.Stage switch
        {
            CleanupStage.Thumbnails when value.Total > 0 => $"使っていないサムネイルを消しています: {value.Done:N0} / {value.Total:N0} 枚",
            CleanupStage.Thumbnails => "使っていないサムネイルを探しています…",
            CleanupStage.Records => percent is { } p ? $"見つからない作品の記録を消しています: {p:0}%（1〜2 分かかることがあります）" : "見つからない作品の記録を探しています…",
            _ => "データベースを詰めています（数十秒かかります）…",
        }, percent);
    }

    private sealed class CleanupProgressText(IProgress<BlockingProgress> window) : IProgress<CleanupProgress>
    {
        public void Report(CleanupProgress value) => window.Report(DescribeCleanupProgress(value));
    }
}
