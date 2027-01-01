using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class WorkContentsView : UserControl
{
    /// <summary>一覧から引いているもの（ContentNode の並び）。この画面の中だけで使う。</summary>
    internal const string DragFormat = "MediaShelf.ContentNodes";

    private WorkContentsViewModel? _contents;

    public WorkContentsView()
    {
        InitializeComponent();
        Actions.MoreButton.ContextMenu = null; // 「…」は、一覧の右クリックと同じメニュー
        Actions.MoreRequested = OpenWorkMenu;
        KeyTip.SetText(Actions.DeleteButton, "この作品をまるごとごみ箱へ移す（曲やフォルダーだけを消すときは、左の一覧の下の「削除」）。元に戻せます（[file.undo]）");
        AutomationProperties.SetName(Actions.DeleteButton, "作品をまるごと削除");
        Actions.Resources.MergedDictionaries[0] = Resources.MergedDictionaries[0]; // ほかのビューアと違い、この画面はアプリの見た目（ライトも）に合わせる
        _marqueeScroll.Tick += (_, _) => ScrollMarquee();
        DataContextChanged += (_, e) => Use(e.NewValue as WorkContentsViewModel);
    }

    private WorkContentsViewModel? Contents => _contents;

    public static readonly DependencyProperty HidesListProperty = DependencyProperty.Register(nameof(HidesList), typeof(bool), typeof(WorkContentsView),
        new PropertyMetadata(false, (d, _) => ((WorkContentsView)d).ApplyList()));

    /// <summary>左の一覧をしまう。</summary>
    public bool HidesList
    {
        get => (bool)GetValue(HidesListProperty);
        set => SetValue(HidesListProperty, value);
    }

    private GridLength _listWidth;

    /// <summary>窓を狭くしても、操作の段が画面の外へ出ないだけの幅を右に残す。</summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ListColumn.MaxWidth = Math.Clamp(sizeInfo.NewSize.Width - 468, 220, 640);
    }

    private void ApplyList()
    {
        if (HidesList)
            _listWidth = ListColumn.Width;
        (ListColumn.MinWidth, ListColumn.Width, ListGap.Width) = HidesList ? (0, new GridLength(0), new GridLength(0)) : (220, _listWidth, new GridLength(8));
        ListArea.Visibility = ListSplitter.Visibility = HidesList ? Visibility.Collapsed : Visibility.Visible;
    }

    private ShellViewModel? Shell => ShellPage.FindAncestor<ShellView>(this)?.DataContext as ShellViewModel;

    private void Use(WorkContentsViewModel? contents)
    {
        _contents?.PropertyChanged -= OnContentsChanged;
        _contents = contents;
        _contents?.PropertyChanged += OnContentsChanged;
        EndMarquee();
        ApplySplit();
        RevealCurrent();
    }

    /// <summary>曲の多い作品では、再生中の曲が見えるところから出す。</summary>
    private void RevealCurrent() => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (Contents is { Tab: ContentTab.Tracks, CurrentTrack: { } track })
            Reveal(track);
    });

    private void OnContentsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WorkContentsViewModel.IsSplit))
            ApplySplit();
        else if (e.PropertyName is nameof(WorkContentsViewModel.Tab) or nameof(WorkContentsViewModel.Version) or nameof(WorkContentsViewModel.CurrentTrack))
        {
            if (e.PropertyName != nameof(WorkContentsViewModel.CurrentTrack))
                SmoothScroll.ViewerOf(List)?.ScrollToTop(); // 並べるものが変わった
            RevealCurrent();
        }
        else if (e.PropertyName == nameof(WorkContentsViewModel.Focused) && Contents?.Focused is { } node)
            Reveal(node);
    }

    /// <summary>見る場所を 1 つか 2 つにする（2 つのときは半分ずつから。境目は動かせる）。</summary>
    private void ApplySplit()
    {
        var split = Contents?.IsSplit == true;
        FirstColumn.Width = new GridLength(1, GridUnitType.Star);
        DividerColumn.Width = new GridLength(split ? 12 : 0);
        SecondColumn.Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        (FirstColumn.MinWidth, SecondColumn.MinWidth) = split ? (150, 150) : (0, 0);
    }

    // ---- 一覧 ----

    /// <summary>サムネイルの並びが画面に出た（フォルダーを開いた）ら、小さな絵を読む。</summary>
    private void OnGalleryLoaded(object sender, RoutedEventArgs e) => LoadThumbnails((sender as FrameworkElement)?.DataContext);

    private void OnGalleryChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement { IsLoaded: true })
            LoadThumbnails(e.NewValue); // 行の部品は使い回す
    }

    private void LoadThumbnails(object? row)
    {
        if (row is ContentNode { IsGallery: true } gallery)
            Contents?.LoadThumbnailsCommand.Execute(gallery);
    }

    private void OnRowPlayClick(object sender, RoutedEventArgs e)
    {
        if (Contents is not { } contents || sender is not FrameworkElement { DataContext: ContentNode node })
            return;
        if (node.IsFolder)
            contents.PlayFolderCommand.Execute(node);
        else
            contents.Play(node);
    }

    /// <summary>行が見えるところまで送る（キーで動かしたとき）。</summary>
    private void Reveal(ContentNode node)
    {
        if (Contents is not { } contents || SmoothScroll.ViewerOf(List) is not { } viewer)
            return;
        var row = contents.Rows.FirstOrDefault(r => ReferenceEquals(r, node) || r.IsGallery && r.Images.Contains(node));
        if (row is null)
            return;
        if (List.ItemContainerGenerator.ContainerFromItem(row) is FrameworkElement { ActualHeight: > 0 } made)
        {
            var part = ReferenceEquals(row, node) ? made : Parts(made).FirstOrDefault(b => b.Name == "Thumb" && ReferenceEquals(b.DataContext, node)) ?? made;
            var top = part.TranslatePoint(default, viewer).Y;
            if (top < 6)
                SmoothScroll.By(viewer, top - 6);
            else if (top + part.ActualHeight > viewer.ViewportHeight - 6)
                SmoothScroll.By(viewer, top + part.ActualHeight - viewer.ViewportHeight + 6);
        }
        else
        {
            ShellPage.FindAncestor<VirtualizingPanel>(Parts(List).FirstOrDefault())?.BringIndexIntoViewPublic(contents.Rows.IndexOf(row));
        }
    }

    /// <summary>部品のできている行とサムネイル。</summary>
    private static IEnumerable<Border> Parts(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Border { Name: "Row" or "Thumb", DataContext: ContentNode } part)
            {
                yield return part;
                continue;
            }
            foreach (var below in Parts(child))
                yield return below;
        }
    }

    private void OnListMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (Contents is not { } contents)
            return;
        EndMarquee();
        if (e.CursorLeft >= 0 && NodeAt(e.OriginalSource as DependencyObject).Node is { } node)
            contents.PickForMenu(node);
        else if (e.CursorLeft >= 0)
            contents.ClearSelection(); // 何もない所の右クリック
        if (contents.Selected.Count == 0)
        {
            e.Handled = true;
            return;
        }
        List.ContextMenu!.DataContext = contents;
    }

    // ---- 操作の段 ----

    /// <summary>速度の一覧を、ボタンの上に開く。</summary>
    private void OnSpeedClick(object sender, RoutedEventArgs e)
    {
        if (Contents?.NowPlaying is not { } player || sender is not Button button)
            return;
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu"), PlacementTarget = button, Placement = PlacementMode.Top };
        foreach (var step in PlayerViewModel.SpeedSteps)
            menu.Items.Add(new MenuItem { Header = step.ToString("0.##", CultureInfo.InvariantCulture) + "x", IsChecked = Math.Abs(step - player.Speed) < 0.01, Command = player.SetSpeedCommand, CommandParameter = step });
        menu.IsOpen = true;
    }

    private void OpenWorkMenu()
    {
        if (Contents is { } contents && Shell is { } shell && TryFindResource("WorkMenu") is ContextMenu menu)
            OpenWorkMenu(shell, contents.Work, menu);
    }

    /// <summary>一覧の右クリックと同じメニューを、この作品を相手に開く。</summary>
    internal void OpenWorkMenu(ShellViewModel shell, WorkRow work, ContextMenu menu)
    {
        Actions.MoreButton.Tag = shell; // メニューの項目は、開いた所の Tag から画面の操作を読む
        (menu.DataContext, menu.PlacementTarget, menu.Placement) = (work, Actions.MoreButton, PlacementMode.Top);
        menu.Opened += (_, _) => shell.PrepareWorkMenu(work); // 開いたときに、一覧で選んでいる作品を相手にし直すので、そのあとで
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () => shell.EndCardMenu(work));
        menu.IsOpen = true;
    }

    // ---- キー ----

    /// <summary>この画面で使うキー。使ったら true。</summary>
    internal bool OnKey(Key key, ModifierKeys modifiers, bool isRepeat)
    {
        if (Contents is not { } contents)
            return false;
        var typing = Keyboard.FocusedElement is TextBoxBase { IsReadOnly: false };
        var reading = Keyboard.FocusedElement is TextBoxBase { IsReadOnly: true };
        var pane = ReferenceEquals(contents.ActivePane, contents.Second) ? SecondView : FirstView;
        switch (modifiers, key)
        {
            case (ModifierKeys.None, Key.Escape) when _marquee is not null:
                EndMarquee();
                return true;
            case (ModifierKeys.None, Key.Escape) when !typing && contents.ActivePane.IsFinding:
                contents.ActivePane.ToggleFindCommand.Execute(null);
                return true;
            case (ModifierKeys.None, Key.Escape) when !typing:
                contents.CloseCommand.Execute(null);
                return true;
            case (ModifierKeys.Control, Key.F):
                return pane.Find() || (ReferenceEquals(pane, FirstView) ? SecondView : FirstView).Find();
            case (ModifierKeys.None, Key.F3) or (ModifierKeys.Shift, Key.F3) when contents.ActivePane.Matches.Count > 0:
                (modifiers == ModifierKeys.Shift ? contents.ActivePane.PreviousMatchCommand : contents.ActivePane.NextMatchCommand).Execute(null);
                return true;
        }
        if (typing)
            return false;
        switch (modifiers, key)
        {
            case (ModifierKeys.None, Key.Space) when !isRepeat && Keyboard.FocusedElement is not ButtonBase:
                if (contents.NowPlaying is { } player)
                    player.TogglePauseCommand.Execute(null);
                else
                    contents.ResumeCommand.Execute(null);
                return true;
            case (ModifierKeys.Control, Key.Left or Key.Right) when contents.NowPlaying is { } playing:
                if (!isRepeat)
                    (key == Key.Left ? playing.PreviousWorkCommand : playing.NextWorkCommand).Execute(null);
                return true;
            case (ModifierKeys.None, Key.Left) when contents.NowPlaying is { } back:
                back.SeekBackwardCommand.Execute(null);
                return true;
            case (ModifierKeys.None, Key.Right) when contents.NowPlaying is { } ahead:
                ahead.SeekForwardCommand.Execute(null);
                return true;
        }
        // ほかのビューアと同じキー: I 情報・T タグ・M 消音・1〜5 ★
        if (!isRepeat && Shell is { } viewed)
        {
            switch (modifiers, key)
            {
                case (ModifierKeys.None, Key.I):
                    viewed.ToggleWorkInfoCommand.Execute(null);
                    return true;
                case (ModifierKeys.None, Key.T):
                    viewed.WorkActionCommand.Execute("tags");
                    return true;
                case (ModifierKeys.None, Key.M) when contents.NowPlaying is { } sounding:
                    sounding.ToggleMuteCommand.Execute(null);
                    return true;
                case (ModifierKeys.None, _) when ShellView.RatingOf(key) is { } rating:
                    _ = viewed.RateViewedAsync(rating);
                    return true;
            }
        }
        if (reading)
            return false; // 文の中の Ctrl+A・Ctrl+C・↑↓ は、文に効かせる
        switch (modifiers, key)
        {
            case (ModifierKeys.None or ModifierKeys.Shift, Key.Up or Key.Down):
                contents.Move(key == Key.Up ? -1 : +1, modifiers == ModifierKeys.Shift);
                if (modifiers == ModifierKeys.None)
                    _ = contents.SelectAsync(contents.Focused);
                return true;
            case (ModifierKeys.None, Key.Enter) when !isRepeat && Keyboard.FocusedElement is not ButtonBase && contents.Selected is [var one]:
                contents.ActivateCommand.Execute(one);
                return true;
            case (ModifierKeys.Control, Key.A):
                contents.PickAll();
                return true;
            case (ModifierKeys.Control, Key.C) when !isRepeat && contents.CanCopySelected:
                contents.FileActionCommand.Execute("copy");
                return true;
            case (ModifierKeys.Control | ModifierKeys.Shift, Key.C) when !isRepeat:
                contents.FileActionCommand.Execute("copy-path");
                return true;
            case (ModifierKeys.None, Key.F2) when !isRepeat && contents.CanRenameSelected:
                contents.FileActionCommand.Execute("rename");
                return true;
            case (ModifierKeys.None, Key.Delete) when !isRepeat && contents.CanChangeSelected:
                contents.FileActionCommand.Execute("delete");
                return true;
            case (ModifierKeys.Control, Key.Z) when !isRepeat && Shell is { } shell && shell.UndoCommand.CanExecute(null):
                shell.UndoCommand.Execute(null);
                return true;
        }
        return false;
    }

    // ---- 一覧から引いて、見る場所へ落とす ----

    private static List<ContentNode> Dragged(IDataObject data) => data.GetData(DragFormat) is IReadOnlyList<ContentNode> nodes ? [.. nodes.Where(WorkContentsViewModel.CanShow)] : [];

    /// <summary>右半分に落とすと、右の方（1 つだけなら 2 つに分ける）。</summary>
    private bool IsRight(DragEventArgs e) => e.GetPosition(Stage).X > Stage.ActualWidth / 2;

    private void OnStageDrag(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var nodes = Dragged(e.Data);
        e.Effects = nodes.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        if (nodes.Count > 0)
            ShowDropHints(nodes.Count > 1 ? null : IsRight(e));
    }

    /// <summary>落とすとどちらに出るかを描く（right が null なら、2 つを両方に）。</summary>
    internal void ShowDropHints(bool? right)
    {
        DropHints.Visibility = Visibility.Visible;
        (DropLeft.Opacity, DropRight.Opacity) = (right != true ? 1 : 0.35, right != false ? 1 : 0.35);
        (DropLeftText.Text, DropRightText.Text) = right is null ? ("2 つを並べて表示", "2 つを並べて表示") : ("ここに表示", Contents?.IsSplit == true ? "右に表示" : "横に並べる");
    }

    private void OnStageDragLeave(object sender, DragEventArgs e) => DropHints.Visibility = Visibility.Collapsed;

    private void OnStageDrop(object sender, DragEventArgs e)
    {
        DropHints.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (Contents is not { } contents)
            return;
        var nodes = Dragged(e.Data);
        if (nodes.Count == 1)
            _ = contents.DropAsync(nodes[0], IsRight(e));
        else if (nodes.Count > 1)
            _ = contents.ShowPairAsync(nodes[0], nodes[1]);
    }
}

/// <summary>絵を小さく縮める（引き伸ばすと、ぼんやりした背景になる）。</summary>
public sealed class SoftBackdrop : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not BitmapSource { PixelWidth: > 0 } image)
            return null;
        var small = new CachedBitmap(new TransformedBitmap(image, new ScaleTransform(20.0 / image.PixelWidth, 20.0 / image.PixelWidth)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        small.Freeze();
        return small;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
