using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Playback;

namespace MediaShelf.App.Views;

public partial class PlayerView : UserControl
{
    private readonly DispatcherTimer _overlayHide;
    private PlayerViewModel? _player;
    private bool _menuOpen;

    public PlayerView()
    {
        InitializeComponent();
        _overlayHide = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background, (_, _) => HideOverlay(), Dispatcher) { IsEnabled = false };
        DataContextChanged += (_, e) =>
        {
            if (_player is not null)
                _player.Input -= OnInput;
            _player = e.NewValue as PlayerViewModel;
            if (_player is not null)
                _player.Input += OnInput;
        };
        Loaded += (_, _) =>
        {
            EnsureVideoWindow();
            (_window = PresentationSource.FromVisual(this) as System.Windows.Interop.HwndSource)?.AddHook(OnWindowMessage);
        };
        Unloaded += (_, _) =>
        {
            _window?.RemoveHook(OnWindowMessage);
            _window = null;
        };
    }

    /// <summary>
    /// 映像のウィンドウを、動画を開く前に作っておく（2026-12-15 ユーザー指摘「最初に開いた動画が正常に再生できない」）。
    /// 隠れている UserControl は中身（VideoHost）が画面の木に入らず、ウィンドウもできない。前は 1 本目の動画だけ描く先が 0 のまま再生を始め、
    /// 音だけで映像が出なかった（2 本目からは、1 本目で出したときにできたウィンドウがある）。
    /// </summary>
    private void EnsureVideoWindow()
    {
        if (Video.Handle != 0)
            return;
        ApplyTemplate();
        if (VisualTreeHelper.GetChildrenCount(this) > 0 && Presenter(VisualTreeHelper.GetChild(this, 0)) is { } presenter)
            presenter.ApplyTemplate(); // ここで中身が画面の木に入り、VideoHost がウィンドウを作る

        static ContentPresenter? Presenter(DependencyObject element) => element as ContentPresenter
            ?? (VisualTreeHelper.GetChildrenCount(element) > 0 ? Presenter(VisualTreeHelper.GetChild(element, 0)) : null);
    }

    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WheelDelta = 120;
    private System.Windows.Interop.HwndSource? _window;
    private int _wheelRemainder;

    /// <summary>
    /// ホイールの知らせは、Windows の設定によってマウスの下の映像のウィンドウ（mpv が OnInput へ知らせる）か、キーボードの入っているアプリのウィンドウのどちらかに届く。
    /// 後者のときはここで受ける。映像は別のウィンドウなので WPF の MouseWheel では受けられない。
    /// </summary>
    private nint OnWindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WM_MOUSEWHEEL || _player is not { IsVideo: true } player || !Video.IsVisible)
            return 0;
        var at = Video.PointFromScreen(new Point((short)(lParam.ToInt64() & 0xFFFF), (short)((lParam.ToInt64() >> 16) & 0xFFFF)));
        if (at.X < 0 || at.Y < 0 || at.X >= Video.ActualWidth || at.Y >= Video.ActualHeight)
            return 0;
        _wheelRemainder += (short)((wParam.ToInt64() >> 16) & 0xFFFF);
        var notches = _wheelRemainder / WheelDelta; // タッチパッドは細かく届くので、1 目盛り分たまってから動かす
        _wheelRemainder %= WheelDelta;
        player.SeekByWheel(-notches); // 下へ回すと進む（ビューアのページ送りと同じ向き）
        if (IsImmersive)
            ShowOverlay();
        handled = true;
        return 0;
    }

    /// <summary>
    /// 全画面（v0.28.0）: 作品名・操作バーを隠して映像だけにする。マウスを動かすと操作バーを映像の上に重ねて出し、3 秒動かさなければ隠す。
    /// </summary>
    public bool IsImmersive
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            var visibility = value ? Visibility.Collapsed : Visibility.Visible;
            Header.Visibility = Bar.Visibility = ActionBar.Visibility = InfoHost.Visibility = visibility;
            if (!value)
                HideOverlay(force: true);
        }
    }

    /// <summary>映像の上でダブルクリック → 全画面の切り替え。マウスの移動 → 全画面なら操作バーを出す。</summary>
    private void OnInput(PlayerInput input)
    {
        if (input == PlayerInput.DoubleClick)
            FullScreenRequested?.Invoke();
        else if (input == PlayerInput.RightClick)
            WorkMenuRequested?.Invoke(); // v0.72.0: 作品の操作のメニュー（ShellView が開く）
        else if (input == PlayerInput.Back)
            BackRequested?.Invoke();
        else
        {
            // 下へ回すと進む（ビューアのページ送りと同じ向き）
            if (input is PlayerInput.WheelUp or PlayerInput.WheelDown)
                _player?.SeekByWheel(input == PlayerInput.WheelDown ? 1 : -1);
            if (IsImmersive)
                ShowOverlay();
        }
    }

    private void ShowOverlay()
    {
        if (Video.ActualWidth <= 0 || Video.ActualHeight <= 0)
            return;
        OverlayBar.Width = Video.ActualWidth;
        OverlayBar.Measure(new Size(Video.ActualWidth, double.PositiveInfinity));
        Overlay.HorizontalOffset = 0;
        Overlay.VerticalOffset = Math.Max(0, Video.ActualHeight - OverlayBar.DesiredSize.Height);
        Overlay.IsOpen = true;
        _overlayHide.Stop();
        _overlayHide.Start();
    }

    private void HideOverlay(bool force = false)
    {
        _overlayHide.Stop();
        // 操作バーの上にマウスがある・メニューを開いている間は隠さない
        if (!force && (OverlayBar.IsMouseOver || _menuOpen))
        {
            _overlayHide.Start();
            return;
        }
        Overlay.IsOpen = false;
    }

    private void OnOverlayMouse(object sender, MouseEventArgs e)
    {
        _overlayHide.Stop();
        _overlayHide.Start();
    }

    /// <summary>映像を描くウィンドウ（ShellView が mpv に渡す）。</summary>
    public VideoHost VideoSurface => Video;

    /// <summary>映像の上で右クリック（v0.72.0。メニューを開くのは ShellView）。</summary>
    public event Action? WorkMenuRequested;

    /// <summary>映像の上でマウスの戻るボタンを押した（映像は別のウィンドウなので、ShellView には直に届かない）。</summary>
    public event Action? BackRequested;

    /// <summary>全画面ボタン（全画面にするのは ShellView）。</summary>
    public event Action? FullScreenRequested;

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => FullScreenRequested?.Invoke();

    private void OnAudioTracksClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, player.AudioTracks.Select(t => Item(t.Label, t.IsSelected, player.SelectTrackCommand, t)));
    }

    private void OnSubtitlesClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel player)
            return;
        var none = Item("字幕なし", player.SubtitleTracks.All(t => !t.IsSelected), player.HideSubtitlesCommand, null);
        ShowMenu(sender, player.SubtitleTracks.Select(t => Item(t.Label, t.IsSelected, player.SelectTrackCommand, t)).Prepend(none));
    }

    private void OnChaptersClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, player.Chapters.Select(c => Item($"{PlayerViewModel.Clock(c.Time)}  {c.Title ?? $"チャプター {c.Index + 1}"}",
                c.Index == player.Chapter, player.SeekToCommand, c.Time)));
    }

    /// <summary>フォルダーの作品の中の動画・音声（ブラウザで開く形式の作品の data の中など）を選んで再生する。</summary>
    private void OnItemsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, TrackMenu.Build(player));
    }

    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, PlayerViewModel.SpeedSteps.Select(s => Item(s.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x",
                Math.Abs(s - player.Speed) < 0.01, player.SetSpeedCommand, s)));
    }

    /// <summary>シークバーを指している位置の時刻を、その上に出す（ドラッグの間も）。</summary>
    private void OnSeekHover(object sender, MouseEventArgs e)
    {
        if (sender is not Slider slider || slider.Template?.FindName("PART_Track", slider) is not Track track || DataContext is not PlayerViewModel { Duration: > 0 })
            return;
        var point = e.GetPosition(slider);
        SeekTipText.Text = PlayerViewModel.Clock(track.ValueFromPoint(e.GetPosition(track)));
        SeekTipBody.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        SeekTip.PlacementTarget = slider;
        SeekTip.HorizontalOffset = point.X - (SeekTipBody.DesiredSize.Width / 2);
        SeekTip.VerticalOffset = -SeekTipBody.DesiredSize.Height - 2;
        SeekTip.IsOpen = true;
    }

    private void OnSeekLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Slider { IsMouseCaptured: true })
            SeekTip.IsOpen = false;
    }

    private static MenuItem Item(string header, bool isChecked, ICommand command, object? parameter) =>
        new() { Header = header, IsCheckable = false, IsChecked = isChecked, Command = command, CommandParameter = parameter };

    /// <summary>ボタンの上にメニューを開く（操作バーは画面の下にあるため）。</summary>
    private void ShowMenu(object sender, IEnumerable<object> items)
    {
        if (sender is not Button button)
            return;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = button,
            Placement = PlacementMode.Top,
        };
        foreach (var item in items)
            menu.Items.Add(item);
        menu.Closed += (_, _) => _menuOpen = false;
        _menuOpen = true;
        menu.IsOpen = true;
    }
}
