using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>スリープタイマーの選択肢。Minutes が 0 ならオフ、負なら「この曲・話の終わりまで」。</summary>
public sealed record SleepOption(string Label, int Minutes);

// スリープタイマー（v0.28.0）: 決めた時間が経つか、今の曲・話が終わったら再生を止める（閉じずに一時停止する。続きからはそこから）。
// タイマーはアプリに 1 つで、次の作品へ進んでも続く。作品の最後まで再生して止めたときは、次の作品へ自動で進まない。
// 次の作品へ自動で進む（AutoNextWork）: 作品の最後まで再生したら、一覧で次の同じ種類の作品を再生する（§5.4 の自動連続再生。既定はしない）。
public sealed partial class ShellViewModel
{
    public static IReadOnlyList<SleepOption> SleepOptions { get; } =
    [
        new("オフ", 0),
        new("15 分", 15),
        new("30 分", 30),
        new("45 分", 45),
        new("60 分", 60),
        new("90 分", 90),
        new("この曲・話の終わりまで", -1),
    ];

    /// <summary>今の時刻（テストで差し替える）。</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    private DateTime? _sleepAt;
    private bool _sleepAtItemEnd;
    private DispatcherTimer? _sleepTicker;

    /// <summary>「スリープ 残り 12 分」など。オフなら空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSleepTimerOn))]
    public partial string SleepTimerText { get; private set; } = "";

    public bool IsSleepTimerOn => SleepTimerText.Length > 0;

    /// <summary>設定: 作品の最後まで再生したら次の作品へ進む（既定は進まない）。</summary>
    [ObservableProperty]
    public partial bool AutoNextWork { get; set; }

    partial void OnAutoNextWorkChanged(bool value) => SaveSettings();

    /// <summary>今の選択肢（メニューの印用）。</summary>
    public SleepOption CurrentSleepOption => _sleepAtItemEnd ? SleepOptions[^1]
        : _sleepAt is null ? SleepOptions[0]
        : SleepOptions.FirstOrDefault(o => o.Minutes == _sleepMinutes) ?? SleepOptions[0];

    private int _sleepMinutes;

    [RelayCommand]
    private void SetSleepTimer(SleepOption? option)
    {
        if (option is null)
            return;
        _sleepMinutes = option.Minutes;
        _sleepAt = option.Minutes > 0 ? Now().AddMinutes(option.Minutes) : null;
        _sleepAtItemEnd = option.Minutes < 0;
        if (Player is { } player)
            player.StopAtItemEnd = _sleepAtItemEnd;
        if (_sleepAt is not null && _sleepTicker is null && Dispatcher.FromThread(Thread.CurrentThread) is { } dispatcher)
        {
            // 画面のあるときだけ時計を回す（テストは TickSleepTimer を呼ぶ）
            _sleepTicker = new DispatcherTimer(TimeSpan.FromSeconds(10), DispatcherPriority.Background, (_, _) => TickSleepTimer(), dispatcher);
        }
        if (_sleepTicker is not null)
            _sleepTicker.IsEnabled = _sleepAt is not null;
        UpdateSleepText();
        StatusText = option.Minutes switch
        {
            0 => "スリープタイマーを止めました",
            < 0 => "今の曲・話が終わったら再生を止めます",
            _ => $"{option.Minutes} 分後に再生を止めます",
        };
    }

    /// <summary>時間が来たら止める（10 秒ごと）。</summary>
    public void TickSleepTimer()
    {
        if (_sleepAt is { } at && Now() >= at)
        {
            _sleepAt = null;
            if (_sleepTicker is not null)
                _sleepTicker.IsEnabled = false;
            if (Player is { } player)
            {
                player.Pause();
                StatusText = "スリープタイマーで再生を止めました";
            }
        }
        UpdateSleepText();
    }

    private void OnSleptAtItemEnd()
    {
        _sleepAtItemEnd = false;
        UpdateSleepText();
        StatusText = "スリープタイマーで再生を止めました（次は続きから）";
    }

    private void UpdateSleepText()
    {
        SleepTimerText = _sleepAtItemEnd ? "スリープ: この曲・話の終わり"
            : _sleepAt is { } at ? $"スリープ: 残り {Math.Max(1, (int)Math.Ceiling((at - Now()).TotalMinutes))} 分"
            : "";
        OnPropertyChanged(nameof(CurrentSleepOption));
    }
}
