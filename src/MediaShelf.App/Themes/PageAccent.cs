using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Views;

namespace MediaShelf.App.Themes;

/// <summary>
/// 画面ごとのさし色（2026-12-30 ユーザー希望「全てのページにさし色を入れるのはどうかな？即売会ならアイコンの色の緑色とか」）。
/// 強調の色（Accent・Accent2・AccentSoft など）を、サイドバーのアイコンの色みに替える。明るさは表の色のままなので、文字の読みやすさは変わらない。
/// 画面を置く所に <c>themes:PageAccent.Of="即売会"</c> と書けば、中の画面にも届く。設定で色の組を選んでいるときは、その色のまま。
/// </summary>
public static class PageAccent
{
    public static readonly DependencyProperty OfProperty = DependencyProperty.RegisterAttached("Of", typeof(string), typeof(PageAccent),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, OnChanged));

    public static string? GetOf(DependencyObject element) => (string?)element.GetValue(OfProperty);

    public static void SetOf(DependencyObject element, string? value) => element.SetValue(OfProperty, value);

    /// <summary>コードで描く部品の色（描くたびに引く）。</summary>
    public static Brush Brush(FrameworkElement element, string name) => element.TryFindResource(name + "Brush") as Brush ?? Palette.Brush(name);

    /// <summary>コードで描く部品の線。</summary>
    public static Pen Pen(FrameworkElement element, string name, double thickness, bool round = false)
    {
        var brush = Brush(element, name);
        if (ReferenceEquals(brush, Palette.Brush(name)))
            return Palette.Pen(name, thickness, round);
        var cap = round ? PenLineCap.Round : PenLineCap.Flat;
        var pen = new Pen(brush, thickness) { StartLineCap = cap, EndLineCap = cap };
        pen.Freeze();
        return pen;
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // 自分で Theme.xaml を取り込む画面（UserControl）には、外に置いた色が届かないので、その画面にも置く
        if (d is not FrameworkElement element || d is not UserControl && DependencyPropertyHelper.GetValueSource(d, OfProperty).BaseValueSource == BaseValueSource.Inherited)
            return;
        // Source で読んだ辞書に足すと、WPF は画面に知らせない（もう置いてある部品の色が替わらない）ので、包んでから足す
        if (e.NewValue is not null && element.Resources.Source is not null)
            element.Resources = new ResourceDictionary { MergedDictionaries = { element.Resources } };
        var parts = element.Resources.MergedDictionaries;
        if (parts.OfType<PageColors>().FirstOrDefault() is { } old)
            parts.Remove(old);
        if (e.NewValue is string screen)
            parts.Add(new PageColors(screen)); // 後ろのものが先に使われる
    }

    private sealed class PageColors : LiveColors
    {
        private readonly string _screen;

        public PageColors(string screen)
        {
            _screen = screen;
            Start(live: true);
        }

        protected override ResourceDictionary Make() => Palette.PageColors(NavTiles.ColorOfScreen(_screen));
    }
}
