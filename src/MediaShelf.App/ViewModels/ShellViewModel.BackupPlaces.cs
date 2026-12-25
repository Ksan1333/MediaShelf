using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>別の場所のコピーを、何日で古いと知らせるか。</summary>
public sealed record AwayLimitOption(int Days)
{
    public string Label => $"{Days} 日";
}

// バックアップの置き場所と古さ（docs/design/features/backup-321.md）。
public partial class ShellViewModel
{
    /// <summary>バックアップ元ごとの「3-2-1」の札。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<BackupPlaceCard> BackupPlaceCards { get; private set; } = [];

    public static IReadOnlyList<AwayLimitOption> AwayLimitOptions { get; } = [new(14), new(30), new(60), new(90)];

    private int _awayLimitDays = BackupPlaces.DefaultLimit;

    internal int AwayLimitDays => _awayLimitDays;

    public AwayLimitOption AwayLimit
    {
        get => AwayLimitOptions.FirstOrDefault(o => o.Days == _awayLimitDays) ?? AwayLimitOptions[1];
        set
        {
            if (value is null || value.Days == _awayLimitDays)
                return;
            _awayLimitDays = value.Days;
            OnPropertyChanged();
            SaveSettings();
            RefreshBackupPlaces();
            RaiseBackupState();
            Home.Refresh();
        }
    }

    private void RefreshBackupPlaces() => BackupPlaceCards = BackupPlaces.Count(Mirrors.Select(m => m.Copy), DateTime.UtcNow, _awayLimitDays);

    /// <summary>行の「置き場所」。家は空、ほかは名前（家の外にある）。</summary>
    [RelayCommand]
    private Task SetMirrorHomeAsync(MirrorRow? row) => SetMirrorPlaceAsync(row, "");

    [RelayCommand]
    private Task SetMirrorAwayAsync(MirrorRow? row) => SetMirrorPlaceAsync(row, MirrorPair.Away);

    [RelayCommand]
    private Task NameMirrorPlaceAsync(MirrorRow? row) =>
        row is not null && _dialogs.PromptText("置き場所の名前", "家の外の、どこに置いているか（実家・職場など）。", row.Pair.IsAway ? row.Pair.Place : "", "決める",
            ["実家", "職場"], text => text.Trim().Length is 0 or > 20 ? "1〜20 文字で書いてください" : null) is { } name
            ? SetMirrorPlaceAsync(row, name.Trim()) : Task.CompletedTask;

    private async Task SetMirrorPlaceAsync(MirrorRow? row, string place)
    {
        if (row is null)
            return;
        await Task.Run(() => _library.SetMirrorPlace(row.Pair.Id, place));
        StatusText = place.Length == 0 ? "置き場所を「家」にしました" : $"置き場所を「{place}」にしました。つながっていない間も、知らせません";
        await LoadBackupsAsync();
    }

    // ---- 別の場所のディスクをつないだとき ----

    private readonly HashSet<string> _awayConnected = new(StringComparer.Ordinal);
    private StatusActivity? _awayNotice;

    /// <summary>調べ終えるまで（テスト用）。</summary>
    internal Task AwayChecking { get; private set; } = Task.CompletedTask;

    /// <summary>ドライブが変わった・アプリを開いた。別の場所のコピーがつながったら、そろえるかを「裏の作業」で聞く。</summary>
    /// <param name="starting">アプリを開いたとき（つないだままのことがあるので、古くなっているときだけ聞く）。</param>
    private void CheckAwayDisks(bool starting)
    {
        if (!IsViewerOnly && (Group?.Shells[0] ?? this) == this)
            AwayChecking = CheckAwayDisksAsync(starting);
    }

    private async Task CheckAwayDisksAsync(bool starting)
    {
        IReadOnlyList<(MirrorPair Pair, DateTime? CopiedAt)> connected;
        try
        {
            connected = await Task.Run(() =>
            {
                var away = _library.GetMirrorPairs().Where(p => p.IsAway).ToList();
                if (away.Count == 0)
                    return [];
                var runs = _library.GetMirrorRuns();
                return away.Where(p => _library.MirrorFolderOf(p.SourceVolumeId, p.SourcePath, "").Path is not null && _library.MirrorFolderOf(p.TargetVolumeId, p.TargetPath, "").Path is not null)
                    .Select(p => (p, BackupPlaces.CopiedAt(runs.GetValueOrDefault(p.Id)))).ToList();
            });
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"別の場所のコピーを調べられなかった: {ex.Message}");
            return;
        }
        var now = DateTime.UtcNow;
        var ask = connected.Where(c => !_awayConnected.Contains(c.Pair.Id) && (c.CopiedAt is null || (now - c.CopiedAt.Value).TotalDays >= (starting ? _awayLimitDays : 1))).ToList();
        _awayConnected.Clear();
        _awayConnected.UnionWith(connected.Select(c => c.Pair.Id));
        if (_awayNotice is not null && ask.Count == 0 && connected.Count > 0)
            return;
        CloseAwayNotice(); // 外したディスクの知らせは消す
        if (ask.Count == 0)
            return;
        var pairs = ask.Select(c => c.Pair).ToList();
        _awayNotice = Running.Begin($"このディスクは「{pairs[0].Place}」のコピーです", new RelayCommand(CloseAwayNotice), new RelayCommand(() =>
        {
            CloseAwayNotice();
            _ = RunMirrorsAsync(pairs);
        }), "比べて、一覧を確かめてからそろえる", "そろえる…");
        _awayNotice.Detail = ask.Min(c => c.CopiedAt) is { } at ? $"{BackupPlaceCard.DaysText(Math.Max(0, (int)(now - at).TotalDays))}です。そろえますか？" : "まだ写していません。そろえますか？";
        _awayNotice.IsNotice = true;
    }

    private void CloseAwayNotice()
    {
        if (_awayNotice is { } notice)
            EndActivity(notice);
        _awayNotice = null;
    }
}
