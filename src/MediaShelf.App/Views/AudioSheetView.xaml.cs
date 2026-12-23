using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 画面の下から出すシート。広げる・しまうは ShellViewModel.IsSheetExpanded に従い、下からすべらせて出し入れする。
/// </summary>
public partial class AudioSheetView : UserControl
{
    private static readonly Duration SlideDuration = TimeSpan.FromMilliseconds(220);

    private ShellViewModel? _shell;
    private bool _animating;

    public AudioSheetView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Body.IsVisibleChanged += (_, _) => OutChanged?.Invoke();
    }

    /// <summary>シートが出ているか（出している途中・しまっている途中も）。</summary>
    internal bool IsOut => Body.IsVisible;

    /// <summary>音声の画面のキー（<see cref="WorkContentsView.OnKey"/>）。</summary>
    internal bool OnKey(Key key, ModifierKeys modifiers, bool isRepeat) => Body.OnKey(key, modifiers, isRepeat);

    /// <summary><see cref="IsOut"/> が変わった。</summary>
    internal event Action? OutChanged;

    private double BodyHeight => SheetHeight.For(Host.ActualHeight);

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_shell is not null)
            _shell.PropertyChanged -= OnShellChanged;
        _shell = e.NewValue as ShellViewModel;
        if (_shell is not null)
            _shell.PropertyChanged += OnShellChanged;
        Apply(animate: false);
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.IsSheetExpanded))
            Apply(animate: true);
        else if (e.PropertyName == nameof(ShellViewModel.IsSheetVisible))
            UpdateVisibility();
    }

    /// <summary>広げる・しまうを画面に反映する。画面書き出し（ウィンドウなし）では animate なしで、すぐにその形にする。</summary>
    private void Apply(bool animate)
    {
        var expanded = _shell?.IsSheetExpanded == true;
        Backdrop.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded)
        {
            var from = Body.Visibility == Visibility.Visible ? Slide.Y : BodyHeight;
            Body.Visibility = Visibility.Visible;
            if (animate)
                SlideTo(from, 0, null);
            else
                SetSlide(0);
        }
        else if (animate && Body.Visibility == Visibility.Visible)
        {
            SlideTo(Slide.Y, BodyHeight, HideBody);
        }
        else
        {
            HideBody();
        }
        UpdateVisibility();
    }

    private void HideBody()
    {
        Body.Visibility = Visibility.Collapsed;
        SetSlide(0);
    }

    private void UpdateVisibility() =>
        Visibility = _shell?.IsSheetVisible == true || _animating ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>止めて、その位置に置く。</summary>
    private void SetSlide(double y)
    {
        Slide.BeginAnimation(TranslateTransform.YProperty, null);
        Slide.Y = y;
    }

    private void SlideTo(double from, double to, Action? done)
    {
        var animation = new DoubleAnimation(from, to, SlideDuration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        _animating = true;
        animation.Completed += (_, _) =>
        {
            _animating = false;
            done?.Invoke();
            UpdateVisibility();
        };
        Slide.Y = to;
        Slide.BeginAnimation(TranslateTransform.YProperty, animation);
    }

    private void OnBackdropClick(object sender, MouseButtonEventArgs e)
    {
        _shell?.CloseContentsCommand.Execute(null);
        e.Handled = true;
    }
}

/// <summary>シートの中身の高さ: 表示できる高さのおよそ 6 割（最小 380px。上は少し空ける）。</summary>
public sealed class SheetHeight : IValueConverter
{
    public static readonly SheetHeight Instance = new();

    /// <remarks>
    /// 2026-11-12「音声はDlsiteみたいなUIで再生したい」でほぼ全面にしたが、2026-11-13「全画面にしなくてもいいように思います。
    /// 前の表示高さくらいで十分」で前の高さ（62%）に戻した。
    /// </remarks>
    public static double For(double available) =>
        available <= 0 ? 0 : Math.Max(0, Math.Min(Math.Max(available * 0.62, 380), available - 56));

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double height ? For(height) : 0d;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
