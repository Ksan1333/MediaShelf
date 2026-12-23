using System.Data.Common;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.App.Collect;
using MediaShelf.Core.Features;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「イベント › 撮影会」（2026-12-23 ユーザー希望「あとヌード撮影会の情報も得たい」。コスプレイベントの日程も同じ画面）。中身は Collect/ShootPage、
/// 日程を読むのは <see cref="ShootWatcher"/>。
/// </summary>
public sealed partial class ShellViewModel
{
    /// <summary>左の一覧の名前と、ホームの「登録した人が出る撮影会」のカード。</summary>
    public const string ShootLabel = "撮影会", ShootNewsLabel = "登録した人が出る撮影会";

    private ShootWatcher? _shootWatcher;
    private Task? _shootLoop;
    private CancellationTokenSource? _shootStop;
    private bool _checkShoots = true, _canWatchShoots;

    public bool IsShootPage => SelectedNav?.IsShoot == true;

    /// <summary>左下に出す数。</summary>
    [ObservableProperty]
    public partial string ShootCountText { get; set; } = "";

    internal ShootState ShootState { get; private set; } = ShootState.Empty;

    /// <summary>撮影会・コスプレイベントの日程を自動で読む（設定）。</summary>
    public bool CheckShoots
    {
        get => _checkShoots;
        set
        {
            if (!SetProperty(ref _checkShoots, value))
                return;
            SaveSettings();
            RestartShoots();
        }
    }

    internal ShootWatcher? Shoots => _shootWatcher ??= string.IsNullOrEmpty(_dataDirectory) ? null : new ShootWatcher(_dataDirectory);

    internal void StartShootWatch(TimeSpan? firstDelay = null, ShootWatcher? watcher = null)
    {
        if (IsDetachedWindow || string.IsNullOrEmpty(_dataDirectory))
            return;
        _canWatchShoots = true;
        _shootStop?.Cancel();
        if (!IsFeatureOn(Feature.Comike))
            return; // 機能を入れたら始める
        _shootWatcher = watcher ?? Shoots;
        _shootStop = new CancellationTokenSource();
        _shootLoop = WatchShootsAsync(firstDelay ?? TimeSpan.FromSeconds(150), _shootStop.Token);
    }

    /// <summary>設定を変えた・作者を登録した・機能を入れた（切った）: 結び付け直す（切ったときは止める）。</summary>
    internal void RestartShoots()
    {
        if (_canWatchShoots)
            StartShootWatch(TimeSpan.FromSeconds(30));
    }

    private async Task WatchShootsAsync(TimeSpan firstDelay, CancellationToken ct)
    {
        try
        {
            await LoadShootsAsync();
            await Task.Delay(firstDelay, ct);
            while (!ct.IsCancellationRequested)
            {
                if (CheckShoots)
                    await ReadShootsAsync(force: false, ct);
                await Task.Delay(TimeSpan.FromHours(1), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // 結び付け直す・アプリを閉じる
        }
    }

    /// <summary>日程を読む（画面の「今すぐ読む」も使う）。</summary>
    internal async Task ReadShootsAsync(bool force, CancellationToken ct = default)
    {
        if (Shoots is not { } watcher)
            return;
        try
        {
            if (await Task.Run(() => watcher.CheckAsync(force, ct), ct))
                await LoadShootsAsync();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested) // 1 回の失敗で、次に起動するまで止めない
        {
            CrashLog.Write($"撮影会の日程を読めなかった: {ex.Message}");
        }
    }

    /// <summary>覚えている日程を読み直して、画面とホームに出す。</summary>
    internal async Task LoadShootsAsync()
    {
        if (Shoots is not { } watcher)
            return;
        try
        {
            PutShoots(await Task.Run(watcher.Load));
        }
        catch (Exception ex) when (ex is DbException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            CrashLog.Write($"撮影会の日程を出せなかった: {ex.Message}");
        }
    }

    internal void PutShoots(ShootState state)
    {
        ShootState = state;
        OnPropertyChanged(nameof(ShootState));
        if (IsHomePage)
            Home.Show();
    }

    /// <summary>画面を見た。出ている「新着」の札は、画面を離れるまで残す。</summary>
    internal void MarkShootsSeen()
    {
        if (Shoots is { } watcher)
            _ = Task.Run(() =>
            {
                try { watcher.MarkSeen(); }
                catch (Exception ex) when (ex is DbException or IOException) { CrashLog.Write($"撮影会の「見た」を書けなかった: {ex.Message}"); }
            });
    }
}
