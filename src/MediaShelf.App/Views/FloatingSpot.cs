using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 中身を、空いている場所の中の割合（X・Y とも 0〜1。1・1 が右下）に置く（2026-12-23「裏の作業」をつかんで動かす）。
/// 割合で覚えるので、窓や中身の大きさが変わっても、はみ出さず、寄せた端から離れない。
/// </summary>
public sealed class FloatingSpot : Decorator
{
    public static readonly DependencyProperty XProperty = DependencyProperty.Register(nameof(X), typeof(double), typeof(FloatingSpot),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty YProperty = DependencyProperty.Register(nameof(Y), typeof(double), typeof(FloatingSpot),
        new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty InsetProperty = DependencyProperty.Register(nameof(Inset), typeof(Thickness), typeof(FloatingSpot),
        new FrameworkPropertyMetadata(default(Thickness), FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double X { get => (double)GetValue(XProperty); set => SetValue(XProperty, value); }

    public double Y { get => (double)GetValue(YProperty); set => SetValue(YProperty, value); }

    /// <summary>端から空けておく幅。</summary>
    public Thickness Inset { get => (Thickness)GetValue(InsetProperty); set => SetValue(InsetProperty, value); }

    /// <summary>中身の左上（この部品の中の座標）。</summary>
    internal Point Corner { get; private set; }

    private Size Room(Size all) => new(Math.Max(0, all.Width - Inset.Left - Inset.Right), Math.Max(0, all.Height - Inset.Top - Inset.Bottom));

    /// <summary>中身の左上を、その点に寄せる（はみ出す分は端で止める）。動ける余りのない向きは変えない。</summary>
    internal void MoveTo(Point corner)
    {
        if (Child is null)
            return;
        var room = Room(RenderSize);
        var (x, y) = (room.Width - Child.DesiredSize.Width, room.Height - Child.DesiredSize.Height);
        if (x > 0)
            X = Math.Clamp((corner.X - Inset.Left) / x, 0, 1);
        if (y > 0)
            Y = Math.Clamp((corner.Y - Inset.Top) / y, 0, 1);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null)
            return default;
        Child.Measure(Room(constraint));
        return default; // 上に重ねるだけなので、場所は取らない
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is null)
            return arrangeSize;
        var (room, size) = (Room(arrangeSize), Child.DesiredSize);
        Corner = new(Inset.Left + Math.Max(0, room.Width - size.Width) * X, Inset.Top + Math.Max(0, room.Height - size.Height) * Y);
        Child.Arrange(new Rect(Corner, size));
        return arrangeSize;
    }
}
