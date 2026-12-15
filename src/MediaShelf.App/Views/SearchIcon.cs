using System.Windows;

namespace MediaShelf.App.Views;

/// <summary>検索欄（Theme.xaml の SearchBox）の左の印。ふだんは虫めがね。サイトの URL の欄では鍵にする（2026-12-16）。</summary>
public static class SearchIcon
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached("Glyph", typeof(string), typeof(SearchIcon), new PropertyMetadata(""));

    public static string GetGlyph(DependencyObject element) => (string)element.GetValue(GlyphProperty);

    public static void SetGlyph(DependencyObject element, string value) => element.SetValue(GlyphProperty, value);
}
