using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>並べて見る 1 本。Start は、2 本の同じ場面がそろう始まりの位置（秒）。</summary>
public sealed record VideoSide(string Name, string Info, string Path, double Seconds, double Start);

/// <summary>似ている動画の 2 本を、同じ場面から並べて再生する。音は片方だけ出す。</summary>
public sealed partial class VideoCompareViewModel : ObservableObject, IDisposable
{
    /// <summary>これより（秒）ずれたら、右を左に合わせ直す。</summary>
    private const double Drift = 0.25;

    private readonly IMediaPlayerFactory _players;
    private readonly IReadOnlyList<DuplicateFileRow> _files;
    private IMediaPlayer? _left, _right;
    private nint _leftWindow, _rightWindow;
    private int _rightIndex = 1;
    private bool _moving;

    /// <param name="files">組の動画（左に出すものが先頭）。2 本より多ければ、右を順に替えられる。</param>
    public VideoCompareViewModel(IMediaPlayerFactory players, string title, IReadOnlyList<DuplicateFileRow> files)
    {
        (_players, Title, _files) = (players, title, files);
        Pair();
    }

    public string Title { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Length))]
    public partial VideoSide Left { get; private set; } = null!;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Length))]
    public partial VideoSide Right { get; private set; } = null!;

    public bool HasMore => _files.Count > 2;

    /// <summary>並べて見られる長さ（秒。短いほうに合わせる）。</summary>
    public double Length => Math.Max(0, Math.Min(Left.Seconds - Left.Start, Right.Seconds - Right.Start));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayGlyph), nameof(PlayText))]
    public partial bool IsPlaying { get; private set; }

    public string PlayGlyph => IsPlaying ? "\uE769" : "\uE768";

    public string PlayText => IsPlaying ? "一時停止" : "再生";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SoundText))]
    public partial bool SoundOnRight { get; private set; }

    public string SoundText => SoundOnRight ? "音：右" : "音：左";

    [ObservableProperty]
    public partial string? Error { get; private set; }

    /// <summary>今の位置（そろえた始まりからの秒）。動かすと両方が移る。</summary>
    public double Position
    {
        get;
        set
        {
            var next = Math.Clamp(value, 0, Length);
            if (!SetProperty(ref field, next))
                return;
            OnPropertyChanged(nameof(TimeText));
            if (!_moving)
                SeekBoth();
        }
    }

    public string TimeText => $"{Clock(Position)} / {Clock(Length)}";

    /// <summary>2 本の情報と、同じ場面がそろう始まりの位置を決める。</summary>
    private void Pair()
    {
        var (left, right) = (_files[0], _files[_rightIndex]);
        var (a, b) = (left.File.PartAt ?? 0, right.File.PartAt ?? 0);
        var start = Math.Max(a, b);
        Left = new(left.Name, left.VideoText, left.File.FullPath, left.File.Video?.Seconds ?? 0, start - a);
        Right = new(right.Name, right.VideoText, right.File.FullPath, right.File.Video?.Seconds ?? 0, start - b);
    }

    /// <summary>映像の窓が 2 つともできた: 止めた状態で開く。</summary>
    public void Open(nint left, nint right)
    {
        (_leftWindow, _rightWindow) = (left, right);
        try
        {
            _left ??= _players.Create(new PlayerOptions(left));
            _right ??= _players.Create(new PlayerOptions(right));
        }
        catch (PlaybackException ex)
        {
            Error = ex.Message;
            return;
        }
        ApplySound();
        _left.Load(Left.Path, Left.Start + Position, paused: !IsPlaying);
        _right.Load(Right.Path, Right.Start + Position, paused: !IsPlaying);
    }

    [RelayCommand]
    private void TogglePlay()
    {
        if (_left is null || _right is null)
            return;
        if (!IsPlaying && Position >= Length - 0.1)
            Position = 0;
        IsPlaying = !IsPlaying;
        if (IsPlaying)
            SeekBoth();
        _left.SetPaused(!IsPlaying);
        _right.SetPaused(!IsPlaying);
    }

    [RelayCommand]
    private void ToggleSound()
    {
        SoundOnRight = !SoundOnRight;
        ApplySound();
    }

    private void ApplySound()
    {
        _left?.SetMuted(SoundOnRight);
        _right?.SetMuted(!SoundOnRight);
    }

    /// <summary>右を、組の次の動画に替える。</summary>
    [RelayCommand]
    private void NextVideo()
    {
        _rightIndex = _rightIndex + 1 < _files.Count ? _rightIndex + 1 : 1;
        Pair();
        _moving = true;
        Position = Math.Min(Position, Length);
        _moving = false;
        OnPropertyChanged(nameof(TimeText));
        if (_left is not null && _right is not null)
            Open(_leftWindow, _rightWindow);
    }

    /// <summary>ときどき呼ぶ: 位置を進め、ずれていたら右を左に合わせる。</summary>
    public void Tick()
    {
        if (!IsPlaying || _left is null || _right is null)
            return;
        var now = _left.Position - Left.Start;
        _moving = true;
        Position = now;
        _moving = false;
        if (now >= Length - 0.05)
        {
            IsPlaying = false;
            _left.SetPaused(true);
            _right.SetPaused(true);
        }
        else if (Math.Abs(_right.Position - Right.Start - now) > Drift)
            _right.Seek(Right.Start + now);
    }

    private void SeekBoth()
    {
        _left?.Seek(Left.Start + Position);
        _right?.Seek(Right.Start + Position);
    }

    public static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Floor(seconds + 0.001));
        return time.ToString(time.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        _left?.Dispose();
        _right?.Dispose();
        (_left, _right) = (null, null);
    }
}
