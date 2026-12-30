using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>編集の画面。ビューアの上に、サイドバーも覆って出す。DataContext は EditViewModel、上のボタンは ShellViewModel。</summary>
public partial class EditView : UserControl
{
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private bool _isFollowing;

    public EditView()
    {
        InitializeComponent();
        Frame.Dragged += (_, _) => (DataContext as EditViewModel)?.EndStep();
        Strip.Dragged += (_, _) => (DataContext as EditViewModel)?.EndStep();
        Strip.Sought += (_, frame) => (DataContext as EditViewModel)?.Seek(frame);
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is EditViewModel old)
                old.PropertyChanged -= OnEditorChanged;
            if (e.NewValue is EditViewModel editor)
                editor.PropertyChanged += OnEditorChanged;
            FollowPlaying();
        };
        Loaded += (_, _) => FollowPlaying();
        Unloaded += (_, _) => FollowPlaying();
        IsVisibleChanged += (_, e) =>
        {
            FollowPlaying();
            if (e.NewValue is true)
                Dispatcher.BeginInvoke(() => Focus()); // 後ろの一覧に矢印のキーを取られないように
        };
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditViewModel.IsPlaying))
            FollowPlaying();
    }

    /// <summary>GIF を動かしている間だけ、画面を描くたびにコマを進める（動画は、再生部品がコマを渡してくる）。</summary>
    private void FollowPlaying()
    {
        // きれいに縮める計算は重いので、動画を流している間は簡単なほうで縮める
        RenderOptions.SetBitmapScalingMode(Frame, DataContext is EditViewModel { IsPlaying: true, IsVideo: true } ? BitmapScalingMode.Linear : BitmapScalingMode.HighQuality);
        var playing = IsLoaded && IsVisible && DataContext is EditViewModel { IsPlaying: true, IsVideo: false };
        if (playing == _isFollowing)
            return;
        _isFollowing = playing;
        if (playing)
            CompositionTarget.Rendering += OnRendering;
        else
            CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e) => (DataContext as EditViewModel)?.Tick(_clock.Elapsed);

    private void OnGifClick(object sender, RoutedEventArgs e)
    {
        var menu = GifButton.ContextMenu!;
        (menu.PlacementTarget, menu.Placement) = (GifButton, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        menu.IsOpen = true;
    }

    private void OnGifSizeClick(object sender, RoutedEventArgs e)
    {
        for (DependencyObject? parent = this; parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ShellView { DataContext: ShellViewModel shell })
            {
                shell.MakeEditorGifCommand.Execute((string)((MenuItem)sender).CommandParameter);
                return;
            }
    }

    /// <summary>スライダーを離した: 次に同じ所を動かしたら、別の「1 つ戻す」にする。</summary>
    private void OnSliderReleased(object sender, MouseButtonEventArgs e) => Dispatcher.BeginInvoke(() => (DataContext as EditViewModel)?.EndStep());
}

/// <summary>文字があるときだけ出す。</summary>
public sealed class HasTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>false のときだけ出す。</summary>
public sealed class UnlessConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>値が ConverterParameter と同じ文字か（選んでいるボタンの印）。</summary>
public sealed class SameTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(System.Convert.ToString(value, CultureInfo.InvariantCulture), parameter as string, StringComparison.Ordinal);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
