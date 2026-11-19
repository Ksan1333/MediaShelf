using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace MediaShelf.App.Views;

/// <summary>
/// 読み込み中の印（回る弧と、あれば文）。2026-11-12 ユーザー希望「読み込み中はローディングインジケーターを入れるような処理をすべての画面を対象に入れて」。
/// IsActive が true になってから <see cref="ShowDelay"/> 経っても続いているときだけ出す（すぐ終わる読み込みでちらつかない）。
/// 押せない（下の画面の操作の邪魔をしない）。色はアクセントの青、文はまわりの文字の色を引き継ぐ。
/// </summary>
public sealed class LoadingIndicator : Control
{
    /// <summary>出すまで待つ時間。</summary>
    public static readonly TimeSpan ShowDelay = TimeSpan.FromMilliseconds(300);

    static readonly Brush Accent = Frozen(Color.FromRgb(0x0A, 0x84, 0xFF));
    static readonly Brush Track = Frozen(Color.FromArgb(0x40, 0x8E, 0x8E, 0x93));
    static readonly Brush PillBackground = Frozen(Color.FromArgb(0xE6, 0x2C, 0x2C, 0x2E));
    static readonly Brush PillBorder = Frozen(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(LoadingIndicator),
        new PropertyMetadata(false, (d, _) => ((LoadingIndicator)d).Update()));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(LoadingIndicator),
        new PropertyMetadata(null, (d, e) => ((LoadingIndicator)d).OnTextChanged(e.NewValue as string)));

    public static readonly DependencyProperty DiameterProperty = DependencyProperty.Register(nameof(Diameter), typeof(double), typeof(LoadingIndicator),
        new PropertyMetadata(20.0, (d, e) => ((LoadingIndicator)d).OnDiameterChanged((double)e.NewValue)));

    public static readonly DependencyProperty IsPillProperty = DependencyProperty.Register(nameof(IsPill), typeof(bool), typeof(LoadingIndicator),
        new PropertyMetadata(false, (d, e) => ((LoadingIndicator)d).OnPillChanged((bool)e.NewValue)));

    /// <summary>読み込み中か。</summary>
    public bool IsActive { get => (bool)GetValue(IsActiveProperty); set => SetValue(IsActiveProperty, value); }

    /// <summary>印の横に出す文（なければ印だけ）。</summary>
    public string? Text { get => (string?)GetValue(TextProperty); set => SetValue(TextProperty, value); }

    /// <summary>回る弧の直径。</summary>
    public double Diameter { get => (double)GetValue(DiameterProperty); set => SetValue(DiameterProperty, value); }

    /// <summary>暗い角丸の札に入れて出す（画面の上に重ねるとき）。</summary>
    public bool IsPill { get => (bool)GetValue(IsPillProperty); set => SetValue(IsPillProperty, value); }

    /// <summary>今、印が見えているか（テスト用）。</summary>
    public bool IsShown => Visibility == Visibility.Visible;

    readonly Grid ring = new();
    readonly Ellipse track = new() { StrokeThickness = 2.5, Stroke = Track };
    readonly Path arc = new() { StrokeThickness = 2.5, Stroke = Accent, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
    readonly RotateTransform spin = new();
    readonly TextBlock label = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Border pill = new() { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1) };
    readonly DispatcherTimer delay;

    public LoadingIndicator()
    {
        Focusable = false;
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        ring.Children.Add(track);
        ring.Children.Add(arc);
        arc.RenderTransform = spin;
        arc.RenderTransformOrigin = new Point(0.5, 0.5);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(ring);
        row.Children.Add(label);
        pill.Child = row;
        AddVisualChild(pill);
        label.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = this });
        OnDiameterChanged(Diameter);
        OnTextChanged(null);
        OnPillChanged(false);
        delay = new DispatcherTimer(DispatcherPriority.Normal) { Interval = ShowDelay };
        delay.Tick += (_, _) =>
        {
            delay.Stop();
            if (IsActive)
                Show();
        };
        Unloaded += (_, _) => { delay.Stop(); spin.BeginAnimation(RotateTransform.AngleProperty, null); };
        Loaded += (_, _) => Update();
        // 2026-11-19: 親が隠れた（ほかのタブ・閉じた欄）ら回すのを止め、また見えたら回す（隠れても回し続けて CPU を使っていた）
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && IsActive && Visibility == Visibility.Visible)
                StartSpin();
            else if (e.NewValue is false)
                spin.BeginAnimation(RotateTransform.AngleProperty, null);
        };
    }

    protected override int VisualChildrenCount => 1;

    protected override Visual GetVisualChild(int index) => pill;

    protected override Size MeasureOverride(Size constraint)
    {
        pill.Measure(constraint);
        return pill.DesiredSize;
    }

    protected override Size ArrangeOverride(Size arrangeBounds)
    {
        pill.Arrange(new Rect(arrangeBounds));
        return arrangeBounds;
    }

    void Update()
    {
        if (!IsActive)
        {
            delay.Stop();
            Visibility = Visibility.Collapsed;
            spin.BeginAnimation(RotateTransform.AngleProperty, null);
            return;
        }
        if (Visibility != Visibility.Visible && !delay.IsEnabled)
            delay.Start();
    }

    /// <summary>待たずに出す（画面書き出し・テスト用）。</summary>
    public void ShowNow()
    {
        delay.Stop();
        if (IsActive)
            Show();
    }

    void Show()
    {
        Visibility = Visibility.Visible;
        StartSpin();
    }

    void StartSpin() =>
        spin.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.9))) { RepeatBehavior = RepeatBehavior.Forever });

    void OnTextChanged(string? text)
    {
        label.Text = text ?? "";
        label.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    void OnDiameterChanged(double size)
    {
        ring.Width = ring.Height = size;
        var r = (size - arc.StrokeThickness) / 2;
        var c = size / 2;
        // 3/4 周の弧（上から時計回り）
        var figure = new PathFigure { StartPoint = new Point(c, c - r) };
        figure.Segments.Add(new ArcSegment(new Point(c - r, c), new Size(r, r), 0, isLargeArc: true, SweepDirection.Clockwise, isStroked: true));
        arc.Data = new PathGeometry([figure]);
        arc.Width = arc.Height = size;
    }

    void OnPillChanged(bool isPill)
    {
        pill.Background = isPill ? PillBackground : Brushes.Transparent;
        pill.BorderBrush = isPill ? PillBorder : Brushes.Transparent;
        pill.Padding = isPill ? new Thickness(12, 7, 14, 7) : new Thickness(0);
    }

    static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
