using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class ShellView : UserControl
{
    public ShellView()
    {
        InitializeComponent();
        var version = typeof(ShellView).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        // ビルドメタデータ（+コミットハッシュ）は表示しない
        VersionText.Text = "v" + version.Split('+')[0];
        // 映像のウィンドウができたら、mpv に渡せるようにする
        VideoPlayer.VideoSurface.HandleCreated += handle =>
        {
            _videoWindow = handle;
            if (DataContext is ShellViewModel shell)
                shell.VideoWindow = handle;
        };
        VideoPlayer.FullScreenRequested += ToggleVideoFullScreen;
        InitHoverPreview();
        // 並べて表示の動画: 欄の位置・大きさが変わったら、プレイヤーを合わせる
        SplitVideoSlot.LayoutUpdated += (_, _) =>
        {
            if (DataContext is ShellViewModel { HasSplitPlayer: true })
                UpdateVideoArea();
        };
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is ShellViewModel shell)
            {
                shell.PropertyChanged += OnShellChanged;
                shell.ClickPreviewRequested += OnClickPreview;
                shell.VideoWindow = _videoWindow;
            }
        };
    }

    private nint _videoWindow;

    /// <summary>ビューア・動画のプレイヤーを閉じたら全画面を戻す。並べて表示を閉じたら、区切りで変えた幅を戻す。</summary>
    private void OnShellChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender is not ShellViewModel shell)
            return;
        if (e.PropertyName is nameof(ShellViewModel.HasSplitPlayer) or nameof(ShellViewModel.IsVideoOpen))
            UpdateVideoArea();
        if (e.PropertyName == nameof(ShellViewModel.HoverPreview))
            OnHoverPreviewChanged(shell);
        if (e.PropertyName == nameof(ShellViewModel.ShowSplitPane) && !shell.ShowSplitPane)
        {
            ListColumn.ClearValue(ColumnDefinition.WidthProperty);
            PaneColumn.ClearValue(ColumnDefinition.WidthProperty);
        }
        if (!IsFullScreen)
            return;
        if (e.PropertyName == nameof(ShellViewModel.IsViewerOpen) && !shell.IsViewerOpen)
            ToggleFullScreen();
        else if (e.PropertyName == nameof(ShellViewModel.IsVideoOpen) && !shell.IsVideoOpen)
        {
            // 次の話へ移るときは閉じてすぐ開くので、少し待ってもまだ閉じていたら戻す（全画面のまま次の話へ進む。v0.28.0）
            Dispatcher.BeginInvoke(() =>
            {
                if (IsFullScreen && !shell.IsVideoOpen && !shell.IsViewerOpen)
                    ToggleFullScreen();
            }, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// エクスプローラーと同じキー操作（文字入力中は除く）。
    /// F2: 名前の変更 / Delete: ごみ箱へ（複数選択中はまとめて） / フォルダー画面では Alt+← 戻る・Alt+→ 進む・Alt+↑ と Backspace 上へ。
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (shell.Player is { } player && OnMediaKey(shell, player, key))
        {
            e.Handled = true;
            return;
        }
        if (shell.IsVideoFull && shell.Player is { } video)
        {
            OnPlayerKey(shell, video, key);
            e.Handled = true; // 動画だけのときは一覧を操作しない
            return;
        }
        // 並べて表示の動画（v0.27.0）: プレイヤーにフォーカスがあれば動画のキー。一覧にいても Space で再生 / 一時停止
        if (shell.HasSplitPlayer && shell.Player is { } splitVideo && Keyboard.FocusedElement is not TextBoxBase
            && (VideoPlayer.IsKeyboardFocusWithin ? key != Key.Escape : key == Key.Space))
        {
            OnPlayerKey(shell, splitVideo, key);
            e.Handled = true;
            return;
        }
        if (shell.Viewer is { } viewer && !shell.IsViewerSplit)
        {
            OnViewerKey(shell, viewer, key);
            e.Handled = true; // ビューアだけのときは一覧を操作しない
            return;
        }
        // 並べて表示: Esc で閉じる。ビューアにフォーカスがあればページを送り、それ以外のキー（F2・Delete など）は一覧に効かせる
        if (shell.IsSplitMode && key == Key.Escape && Keyboard.FocusedElement is not TextBoxBase)
        {
            shell.CloseSplitCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (shell.SplitViewer is { } split && SplitViewerView.IsKeyboardFocusWithin && ViewerCommand(split, key) is { } pageCommand)
        {
            pageCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (shell.IsContentsOpen)
        {
            // 中身の画面: Esc で閉じる。ほかのキー（↑↓・Enter）は木の操作に使い、一覧の F2 / Delete などは効かせない
            if (key == Key.Escape)
            {
                shell.CloseContentsCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }
        var typing = Keyboard.FocusedElement is TextBoxBase;
        var folder = shell.IsFolderMode;
        var inbox = shell.IsInboxPage && !typing && shell.SelectedWork is not null;
        // 受信箱の 1〜9（テンキーも）: 移動先プリセットで移動の計画に積む（P3-2）。Shift＋番号ですぐ移す（P4-1。設定で逆にできる）
        if (inbox && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift && PresetNumber(key) is { } number)
        {
            e.Handled = true;
            shell.PresetKey(number, Keyboard.Modifiers == ModifierKeys.Shift);
            return;
        }
        ICommand? command = (Keyboard.Modifiers, key) switch
        {
            // 受信箱（§5.10）: K 残す・→ 次へ・T タグ・R 年齢区分（Del ごみ箱へは下の共通の操作。Shift+Delete の完全削除は設定で許可したときだけ）
            (ModifierKeys.None, Key.K) when inbox => shell.KeepCommand,
            (ModifierKeys.None, Key.Right) when inbox => shell.SkipToNextCommand,
            (ModifierKeys.None, Key.T) when inbox => shell.EditTagsCommand,
            (ModifierKeys.None, Key.R) when inbox => shell.ChooseAgeRatingCommand,
            (ModifierKeys.Alt, Key.Left) when folder => shell.GoBackCommand,
            (ModifierKeys.Alt, Key.Right) when folder => shell.GoForwardCommand,
            (ModifierKeys.Alt, Key.Up) when folder => shell.GoUpCommand,
            (ModifierKeys.None, Key.Back) when folder && !typing => shell.GoUpCommand,
            (ModifierKeys.None, Key.F2) when !typing && shell.SelectedWork is not null => shell.RenameCommand,
            (ModifierKeys.None, Key.Delete) when !typing && shell.SelectedWork is not null => shell.DeleteCommand,
            (ModifierKeys.Shift, Key.Delete) when !typing && shell.SelectedWork is not null => shell.PermanentDeleteCommand,
            (ModifierKeys.Control, Key.A) when !typing && shell.IsGalleryPage => shell.SelectAllCommand,
            _ => null,
        };
        if (command is null || !command.CanExecute(null))
            return;
        e.Handled = true;
        command.Execute(null);
    }

    private static int? PresetNumber(Key key) => key switch
    {
        >= Key.D1 and <= Key.D9 => key - Key.D0,
        >= Key.NumPad1 and <= Key.NumPad9 => key - Key.NumPad0,
        _ => null,
    };

    /// <summary>
    /// ビューアのキー操作。←/→ は綴じ方向に合わせて送る（右綴じでは ← が次）、Ctrl+←/→ は前後の巻。
    /// Space・PageDown・↓ で次、PageUp・↑・Backspace で前、Home/End で最初/最後、Ctrl+ホイール・Ctrl+＋/－で拡大縮小、
    /// Ctrl+0 で画面に合わせる、R で回転、S でスライドショー、B でしおり（マンガ）、F11 で全画面、Esc で全画面を戻す／閉じる。
    /// </summary>
    private void OnViewerKey(ShellViewModel shell, ViewerViewModel viewer, Key key)
    {
        var command = key switch
        {
            Key.Escape when IsFullScreen => null,
            Key.Escape => shell.CloseViewerCommand,
            _ => ViewerCommand(viewer, key),
        };
        if (key == Key.F11 || (key == Key.Escape && IsFullScreen))
            ToggleFullScreen();
        else
            command?.Execute(null);
    }

    /// <summary>ページ送り・拡大縮小・回転のキー（ビューアだけ・並べて表示で共通）。</summary>
    private static ICommand? ViewerCommand(ViewerViewModel viewer, Key key)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        return key switch
        {
            Key.Left when ctrl => viewer.VolumeLeftCommand,
            Key.Right when ctrl => viewer.VolumeRightCommand,
            Key.Left => viewer.LeftCommand,
            Key.Right => viewer.RightCommand,
            Key.Space or Key.PageDown or Key.Down => viewer.NextCommand,
            Key.PageUp or Key.Up or Key.Back => viewer.PreviousCommand,
            Key.Home => viewer.FirstCommand,
            Key.End => viewer.LastCommand,
            Key.D0 or Key.NumPad0 when ctrl => viewer.ResetZoomCommand,
            Key.OemPlus or Key.Add when ctrl => viewer.ZoomInCommand,
            Key.OemMinus or Key.Subtract when ctrl => viewer.ZoomOutCommand,
            Key.R => viewer.RotateCommand,
            Key.S when !ctrl => viewer.ToggleSlideshowCommand,
            Key.B when !ctrl => viewer.ToggleBookmarkCommand,
            _ => null,
        };
    }

    /// <summary>キーボードのメディアキー（再生/一時停止・次・前・停止）。どの画面でも再生中のものを操作する。</summary>
    private static bool OnMediaKey(ShellViewModel shell, PlayerViewModel player, Key key)
    {
        ICommand? command = key switch
        {
            Key.MediaPlayPause => player.TogglePauseCommand,
            Key.MediaNextTrack => player.NextItemCommand,
            Key.MediaPreviousTrack => player.PreviousItemCommand,
            Key.MediaStop => shell.ClosePlayerCommand,
            _ => null,
        };
        command?.Execute(null);
        return command is not null;
    }

    /// <summary>
    /// 動画のプレイヤーのキー操作。Space・K で再生/一時停止、←/→ で 10 秒戻る/進む、↑/↓ で音量、M で消音、
    /// [ / ] で速度、PageUp/PageDown でチャプター、Ctrl+←/→ で前後の作品、F・F11 で全画面、Esc で全画面を戻す／閉じる。
    /// </summary>
    private void OnPlayerKey(ShellViewModel shell, PlayerViewModel player, Key key)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        ICommand? command = key switch
        {
            Key.Escape when IsFullScreen => null,
            Key.Escape => shell.ClosePlayerCommand,
            Key.Space or Key.K => player.TogglePauseCommand,
            Key.Left when ctrl => player.PreviousWorkCommand,
            Key.Right when ctrl => player.NextWorkCommand,
            Key.Left => player.SeekBackwardCommand,
            Key.Right => player.SeekForwardCommand,
            Key.Up => player.VolumeUpCommand,
            Key.Down => player.VolumeDownCommand,
            Key.M => player.ToggleMuteCommand,
            Key.OemOpenBrackets => player.SlowerCommand,
            Key.OemCloseBrackets => player.FasterCommand,
            Key.PageUp => player.PreviousChapterCommand,
            Key.PageDown => player.NextChapterCommand,
            _ => null,
        };
        if (key is Key.F11 or Key.F || (key == Key.Escape && IsFullScreen))
            ToggleVideoFullScreen();
        else
            command?.Execute(null);
    }

    /// <summary>動画の全画面: 並べて表示なら、先に動画だけにする。</summary>
    private void ToggleVideoFullScreen()
    {
        if (DataContext is ShellViewModel { HasSplitPlayer: true, Player: { } player } && !IsFullScreen)
            player.ToggleSplitCommand.Execute(null);
        ToggleFullScreen();
    }

    /// <summary>
    /// 動画のプレイヤーの位置（v0.27.0）。並べて表示なら欄（SplitVideoSlot）にぴったり重ね、動画だけならサイドバーを残して重ね、全画面ならすべてを覆う。
    /// 映像のウィンドウ（HwndHost）は親を変えると作り直されるので、プレイヤーは動かさずに位置と大きさだけを変える。
    /// </summary>
    private void UpdateVideoArea()
    {
        if (DataContext is not ShellViewModel shell)
            return;
        if (shell.HasSplitPlayer && SplitVideoSlot.ActualWidth > 0 && SplitVideoSlot.ActualHeight > 0 && VisualTreeHelper.GetParent(VideoPlayer) is UIElement root)
        {
            var at = SplitVideoSlot.TranslatePoint(new Point(0, 0), root);
            var margin = new Thickness(Math.Round(at.X), Math.Round(at.Y), 0, 0);
            var (width, height) = (SplitVideoSlot.ActualWidth, SplitVideoSlot.ActualHeight);
            if (Grid.GetColumn(VideoPlayer) == 0 && VideoPlayer.Margin == margin && VideoPlayer.Width == width && VideoPlayer.Height == height)
                return; // 変わっていなければ触らない（触ると配置が繰り返される）
            Grid.SetColumn(VideoPlayer, 0);
            Grid.SetColumnSpan(VideoPlayer, 2);
            VideoPlayer.HorizontalAlignment = HorizontalAlignment.Left;
            VideoPlayer.VerticalAlignment = VerticalAlignment.Top;
            VideoPlayer.Margin = margin;
            VideoPlayer.Width = width;
            VideoPlayer.Height = height;
            return;
        }
        var full = IsFullScreen;
        if (VideoPlayer.Margin == default && double.IsNaN(VideoPlayer.Width) && Grid.GetColumn(VideoPlayer) == (full ? 0 : 1))
            return;
        VideoPlayer.ClearValue(WidthProperty);
        VideoPlayer.ClearValue(HeightProperty);
        VideoPlayer.ClearValue(HorizontalAlignmentProperty);
        VideoPlayer.ClearValue(VerticalAlignmentProperty);
        VideoPlayer.Margin = default;
        Grid.SetColumn(VideoPlayer, full ? 0 : 1);
        Grid.SetColumnSpan(VideoPlayer, full ? 2 : 1);
    }

    private WindowState _restoreState;
    private WindowStyle _restoreStyle;

    private bool IsFullScreen => Window.GetWindow(this) is { WindowStyle: WindowStyle.None, WindowState: WindowState.Maximized };

    private void ToggleFullScreen()
    {
        if (Window.GetWindow(this) is not { } window)
            return;
        if (IsFullScreen)
        {
            window.WindowStyle = _restoreStyle;
            window.WindowState = _restoreState;
            SetViewerArea(fullScreen: false);
            return;
        }
        SetViewerArea(fullScreen: true);
        (_restoreState, _restoreStyle) = (window.WindowState, window.WindowStyle);
        window.WindowStyle = WindowStyle.None;
        // 最大化したままでは枠なしにしても作業領域のままなので、いったん戻してから最大化する
        window.WindowState = WindowState.Normal;
        window.WindowState = WindowState.Maximized;
    }

    /// <summary>マウスの戻る・進むボタン（フォルダー画面）。</summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel { IsFolderMode: true } shell)
            return;
        var command = e.ChangedButton switch
        {
            MouseButton.XButton1 => shell.GoBackCommand,
            MouseButton.XButton2 => shell.GoForwardCommand,
            _ => null,
        };
        if (command is null)
            return;
        e.Handled = true;
        command.Execute(null);
    }

    /// <summary>リスト表示で Ctrl / Shift による選択が変わったら、件数などを更新する。</summary>
    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        (DataContext as ShellViewModel)?.NotifyListSelectionChanged();

    /// <summary>リスト表示の単クリック（Ctrl / Shift なし）: カードと同じく並べて表示に入る。</summary>
    private void OnListClick(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.None && DataContext is ShellViewModel { SelectedItem: WorkRow row } shell
            && e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement((ItemsControl)sender, source) is not null)
            shell.ClickCommand.Execute(row);
    }

    /// <summary>サイドバーのメディアの一覧: 見ている作品が見えるようにする。</summary>
    private void OnViewerItemSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ViewerItemList.SelectedItem is { } item)
            ViewerItemList.ScrollIntoView(item);
    }

    /// <summary>並べて表示のビューアの上では、一覧の右クリックメニューを出さない。</summary>
    private void OnPaneContextMenu(object sender, ContextMenuEventArgs e) => e.Handled = true;

    /// <summary>全画面ではビューアがサイドバーも覆う（全画面でないときはサイドバーにメディアの一覧を出す）。</summary>
    private void SetViewerArea(bool fullScreen)
    {
        VideoPlayer.IsImmersive = fullScreen;
        Grid.SetColumn(Viewer, fullScreen ? 0 : 1);
        Grid.SetColumnSpan(Viewer, fullScreen ? 2 : 1);
        if (!(DataContext is ShellViewModel { HasSplitPlayer: true }))
        {
            Grid.SetColumn(VideoPlayer, fullScreen ? 0 : 1);
            Grid.SetColumnSpan(VideoPlayer, fullScreen ? 2 : 1);
        }
    }

    /// <summary>絞り込みバーのボタン: 左クリックでボタンの下にメニューを開く。</summary>
    private void OnDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>一覧の行の中のボタン: 行（ボタンの DataContext）を相手にするメニューを、ボタンの下に開く。</summary>
    private void OnRowDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = button.DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>カードを押したら検索欄からフォーカスを外し、キー操作を一覧で受けられるようにする。</summary>
    private void OnGalleryMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase)
            Gallery.Focus();
    }

    /// <summary>カード一覧の幅に合わせて列数とカード幅を決める（ScrollViewer の余白とスクロールバー分を除く）。</summary>
    private void OnCardListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            shell.SetCardLayout(e.NewSize.Width - 32 - 16 - 10);
    }
}
