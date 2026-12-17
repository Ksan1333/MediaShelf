using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>
/// 入りきらないときに頭を「…」にする 1 行の文字（2026-11-14 ユーザー指摘: 重複画面の場所の列が途中で切れ、どのファイルを残すか見分けにくい）。
/// パスは末尾のフォルダー名が大事なので、TextBlock の TextTrimming（末尾を切る）ではなく頭を切る。
/// </summary>
public sealed class HeadTrimmedText : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(HeadTrimmedText),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(HeadTrimmedText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty FontSizeProperty = TextElement.FontSizeProperty.AddOwner(typeof(HeadTrimmedText),
        new FrameworkPropertyMetadata(13.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public static readonly DependencyProperty FontFamilyProperty = TextElement.FontFamilyProperty.AddOwner(typeof(HeadTrimmedText),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.Inherits));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public Brush? Foreground
    {
        get => (Brush?)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    private FormattedText Format(string text) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
            FontSize, Foreground ?? Themes.Palette.Brush("Text"), VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override Size MeasureOverride(Size availableSize)
    {
        var full = Format(Text ?? "");
        var width = double.IsInfinity(availableSize.Width) ? full.WidthIncludingTrailingWhitespace : Math.Min(full.WidthIncludingTrailingWhitespace, availableSize.Width);
        return new Size(width, full.Height);
    }

    /// <summary>幅に入る文字（入らなければ頭から削って「…」を付ける）。</summary>
    private string Fit(double width)
    {
        var text = Text ?? "";
        if (Format(text).WidthIncludingTrailingWhitespace <= width)
            return text;
        // 残す文字数を二分探索で決める
        int low = 0, high = text.Length;
        while (low < high)
        {
            var keep = (low + high + 1) / 2;
            if (Format("…" + text[^keep..]).WidthIncludingTrailingWhitespace <= width)
                low = keep;
            else
                high = keep - 1;
        }
        return "…" + text[^low..];
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var shown = Format(Fit(ActualWidth));
        drawingContext.DrawText(shown, new Point(0, Math.Max(0, (ActualHeight - shown.Height) / 2)));
    }
}
