using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 片側だけの音の直し方。Find は曲を終わりまで読んで鳴っている側を返す（両方から出ていれば null）、Load と Save はこの作品の「両方から出す」。
/// どれも画面のスレッドでは呼ばない。
/// </summary>
public sealed record SideFix(Func<string, CancellationToken, SoundSide?> Find, Func<bool> Load, Action<bool> Save);

/// <summary>覚えておく音量。100 までは動画と音声で同じ、100 より上の分は別々（大きくした音声のあとの動画が、急に大きな音で始まらないように）。</summary>
public sealed record SavedVolume(double Level = 100, double AudioBoost = 0, double VideoBoost = 0)
{
    public double For(bool isVideo) => Level < 100 ? Level : 100 + (isVideo ? VideoBoost : AudioBoost);

    public SavedVolume With(bool isVideo, double volume)
    {
        var (level, boost) = (Math.Min(100, volume), Math.Max(0, volume - 100));
        return isVideo ? this with { Level = level, VideoBoost = boost } : this with { Level = level, AudioBoost = boost };
    }

    /// <summary>設定のファイルの値（手で書き換えた値も、出せる範囲に収める）。</summary>
    public static SavedVolume Of(double level, double audioBoost, double videoBoost) =>
        new(Math.Clamp(level, 0, 100), Boost(audioBoost), Boost(videoBoost));

    private static double Boost(double saved) => Math.Clamp(saved, 0, Sound.MaxVolume - 100);
}

// 音の大きさと、片側だけの音（2026-12-23）
public sealed partial class PlayerViewModel
{
    private readonly SideFix? _sides;
    private CancellationTokenSource? _sideSearch;
    private bool? _bothSidesLoaded;

    // ---- 音量 ----

    /// <summary>スライダーの上限。</summary>
    public double VolumeMaximum => Sound.MaxVolume;

    /// <summary>音量のスライダー。真ん中（100）の近くでは 100 に止める。</summary>
    public double VolumeSlider
    {
        get => Volume;
        set => Volume = Math.Abs(value - 100) < 4 ? 100 : Math.Round(value);
    }

    /// <summary>元の音より大きくしている。</summary>
    public bool IsBoosted => Volume > 100;

    public string VolumeText => $"{Volume:0}%";

    public string VolumeToolTip => IsBoosted ? $"音量 {Volume:0}%（元の音より大きくしています）" : $"音量 {Volume:0}%（100% より右は、元の音より大きくします）";

    // ---- 片側だけの音 ----

    /// <summary>今の曲が、ずっと片側からしか音を出していなければ、その側。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOnlySide), nameof(SideText))]
    public partial SoundSide? OnlySide { get; private set; }

    public bool HasOnlySide => OnlySide is not null;

    /// <summary>この作品の片側だけの音を、両方から出す。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SideText), nameof(SideButtonText))]
    public partial bool BothSides { get; private set; }

    public string SideText => (OnlySide, BothSides) switch
    {
        (null, _) => "",
        (SoundSide.Left, false) => "左からしか音が出ていません",
        (SoundSide.Right, false) => "右からしか音が出ていません",
        (SoundSide.Left, true) => "左だけの音を、両方から出しています",
        _ => "右だけの音を、両方から出しています",
    };

    public string SideButtonText => BothSides ? "片側に戻す" : "両方から出す";

    /// <summary>今の曲を調べる仕事（テストで待つ）。</summary>
    internal Task SideSearch { get; private set; } = Task.CompletedTask;

    [RelayCommand]
    private void ToggleBothSides()
    {
        _bothSidesLoaded = BothSides = !BothSides;
        ApplySides();
        if (_sides is { } sides && BothSides is var on)
            _ = Task.Run(() => sides.Save(on));
    }

    /// <summary>両方から出すのは、片側だけの曲のときだけ（左右のある曲を混ぜない）。</summary>
    private void ApplySides() => _player.SetBothSides(BothSides && OnlySide is not null);

    private void LookForSide(int index)
    {
        _sideSearch?.Cancel();
        _sideSearch = null;
        OnlySide = null;
        ApplySides();
        if (_sides is null || IsVideo)
            return;
        _sideSearch = new CancellationTokenSource();
        SideSearch = LookForSideAsync(_sides, Items[index].Path, index + 1 < Items.Count ? Items[index + 1].Path : null, _sideSearch.Token);
    }

    private async Task LookForSideAsync(SideFix sides, string path, string? next, CancellationToken cancel)
    {
        try
        {
            if (_bothSidesLoaded is null && await Task.Run(sides.Load, cancel) is var saved && _bothSidesLoaded is null)
                _bothSidesLoaded = BothSides = saved;
            if (!BothSides)
                await Task.Delay(SideSearchDelay, cancel); // 鳴り始めを邪魔しない
            var side = await Task.Run(() => sides.Find(path, cancel), cancel);
            if (cancel.IsCancellationRequested || _disposed)
                return;
            OnlySide = side;
            ApplySides();
            if (next is not null)
                await Task.Run(() => sides.Find(next, cancel), cancel); // 次の曲は、始まったらすぐ分かるように先に調べておく
        }
        catch (OperationCanceledException)
        {
            // 次の曲へ進んだ・閉じた
        }
    }

    internal static TimeSpan SideSearchDelay { get; set; } = TimeSpan.FromMilliseconds(800);
}
