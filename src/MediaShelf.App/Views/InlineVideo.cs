using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MediaShelf.App.Views;

/// <summary>
/// ビューアの動画のページ（ファンサイトの投稿。2026-11-13 ユーザー希望「画像と動画を同じ欄で並べてほしい」、決定「投稿のビューアのページ」）。
/// ページを開いたらその場で再生し、ページを移ると止める。下に再生・停止、位置、時間、消音。絵を押しても再生・停止。
/// 再生できない形式（Windows の部品で読めないもの）は理由と「既定のアプリで開く」を出す。
/// </summary>
public sealed class InlineVideo : UserControl
{
    public static readonly DependencyProperty VideoPathProperty = DependencyProperty.Register(
        nameof(VideoPath), typeof(string), typeof(InlineVideo), new PropertyMetadata(null, (d, _) => ((InlineVideo)d).Load()));

    public string? VideoPath
    {
        get => (string?)GetValue(VideoPathProperty);
        set => SetValue(VideoPathProperty, value);
    }

    /// <summary>消音（ページを移っても、アプリを閉じるまで覚える）。</summary>
    private static bool _muted;

    private readonly MediaElement _media = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Stretch = Stretch.Uniform };
    private readonly Button _playButton = new();
    private readonly Button _muteButton = new();
    private readonly Slider _position = new() { Minimum = 0, Maximum = 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0) };
    private readonly TextBlock _time = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 13, Foreground = Brushes.White };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 16, Foreground = Brushes.White };
    private readonly StackPanel _errorPanel = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed, Margin = new Thickness(40) };
    private readonly DispatcherTimer _timer;
    private bool _playing;
    private bool _seeking;

    public InlineVideo()
    {
        Focusable = false;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher);
        _timer.Stop();

        var root = new Grid { Background = Brushes.Black, MinHeight = 240 };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _media.MediaOpened += (_, _) =>
        {
            _position.Maximum = _media.NaturalDuration.HasTimeSpan ? _media.NaturalDuration.TimeSpan.TotalSeconds : 0;
            Tick();
        };
        _media.MediaEnded += (_, _) =>
        {
            _media.Pause();
            _media.Position = TimeSpan.Zero;
            SetPlaying(false);
        };
        _media.MediaFailed += (_, e) => ShowError($"この動画はここで再生できません（{e.ErrorException?.Message}）");
        var surface = new Border { Background = Brushes.Transparent, Child = _media, Cursor = Cursors.Hand, ToolTip = "押すと再生・一時停止" };
        surface.MouseLeftButtonUp += (_, e) =>
        {
            TogglePlay();
            e.Handled = true; // ビューアのページの押した処理（拡大の解除など）に渡さない
        };
        root.Children.Add(surface);

        var openButton = new Button { Content = "既定のアプリで開く", Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        openButton.SetResourceReference(StyleProperty, "FilterButton");
        openButton.Click += (_, _) => OpenExternally();
        _errorPanel.Children.Add(new TextBlock { Text = "", FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Brushes.Orange, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") });
        _errorPanel.Children.Add(_error);
        _errorPanel.Children.Add(openButton);
        root.Children.Add(_errorPanel);

        // 下の操作（ビューアの下の送りとは別に、動画だけの操作）
        var bar = new DockPanel { Margin = new Thickness(8, 6, 8, 6) };
        Grid.SetRow(bar, 1);
        _playButton.Click += (_, _) => TogglePlay();
        _playButton.SetResourceReference(StyleProperty, "TransportIconButton");
        _muteButton.Click += (_, _) =>
        {
            _muted = !_muted;
            _media.IsMuted = _muted;
            UpdateMute();
        };
        _muteButton.SetResourceReference(StyleProperty, "TransportIconButton");
        DockPanel.SetDock(_playButton, Dock.Left);
        DockPanel.SetDock(_muteButton, Dock.Right);
        DockPanel.SetDock(_time, Dock.Right);
        bar.Children.Add(_playButton);
        bar.Children.Add(_muteButton);
        bar.Children.Add(_time);
        bar.Children.Add(_position);
        _position.SetResourceReference(StyleProperty, "PlayerSlider");
        _position.ToolTip = "再生の位置";
        _position.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _seeking = true));
        _position.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _seeking = false;
            _media.Position = TimeSpan.FromSeconds(_position.Value);
        }));
        _position.ValueChanged += (_, _) =>
        {
            if (!_seeking && Math.Abs(_media.Position.TotalSeconds - _position.Value) > 1)
                _media.Position = TimeSpan.FromSeconds(_position.Value); // 押した位置へ移る
        };
        root.Children.Add(bar);
        Content = root;

        _media.IsMuted = _muted;
        UpdateMute();
        SetPlaying(false);
        Loaded += (_, _) => Load();
        Unloaded += (_, _) => Stop();
    }

    private async void Load()
    {
        Stop();
        _errorPanel.Visibility = Visibility.Collapsed;
        _media.Visibility = Visibility.Visible;
        if (!IsLoaded || VideoPath is not { } path)
            return;
        var exists = await Task.Run(() => File.Exists(path)); // 眠っている HDD は回り出すまで返らない
        if (!IsLoaded || VideoPath != path || _media.Source is not null)
            return; // 待つ間に別のページへ移った
        if (!exists)
        {
            ShowError("動画のファイルが見つかりません。再走査してください");
            return;
        }
        _media.Source = new Uri(path);
        _media.IsMuted = _muted;
        _media.Play(); // ページを開いたらその場で再生する
        SetPlaying(true);
    }

    private void Stop()
    {
        _timer.Stop();
        _media.Stop();
        _media.Source = null;
        _position.Value = 0;
        SetPlaying(false);
    }

    private void TogglePlay()
    {
        if (_media.Source is null)
            return;
        if (_playing)
            _media.Pause();
        else
            _media.Play();
        SetPlaying(!_playing);
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        _playButton.Content = playing ? "" : "";
        _playButton.ToolTip = playing ? "一時停止" : "再生";
        if (playing)
            _timer.Start();
        else
            _timer.Stop();
        Tick();
    }

    private void UpdateMute()
    {
        _muteButton.Content = _muted ? "" : "";
        _muteButton.ToolTip = _muted ? "音を出す" : "消音";
    }

    private void Tick()
    {
        var position = _media.Source is null ? TimeSpan.Zero : _media.Position;
        if (!_seeking)
            _position.Value = Math.Min(position.TotalSeconds, _position.Maximum);
        _time.Text = $"{Clock(position)} / {Clock(TimeSpan.FromSeconds(_position.Maximum))}";
    }

    private static string Clock(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    private void ShowError(string message)
    {
        Stop();
        _media.Visibility = Visibility.Collapsed;
        _error.Text = message;
        _errorPanel.Visibility = Visibility.Visible;
    }

    private void OpenExternally()
    {
        if (VideoPath is not { } path)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _error.Text = $"開けませんでした: {ex.Message}";
        }
    }
}
