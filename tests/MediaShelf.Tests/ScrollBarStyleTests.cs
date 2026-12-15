using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>2026-11-23 ユーザー指摘「ギャラリーのスクロールバーが小さくてつまみにくい」。</summary>
[Collection(ViewCollection.Name)]
public class ScrollBarStyleTests
{
    [Theory]
    [InlineData(10, 100_000, 600, 40, 40.0)] // 作品が多い: つまみがちょうど 40 になる量に増やす
    [InlineData(300, 600, 600, 40, 200.0)] // もともと 40 より長い（600 × 300 ÷ 900）: そのまま
    [InlineData(10, 0, 600, 40, 10.0)] // 動かせない
    public void Inflate_MakesTheThumbAtLeastTheMinimum(double viewport, double range, double track, double minimum, double expectedLength)
    {
        var inflated = ScrollThumbMinimum.Inflate(viewport, range, track, minimum);
        var length = range <= 0 ? viewport : track * inflated / (range + inflated);
        Assert.Equal(expectedLength, length, 3);
    }

    /// <summary>テーマのスクロールバー: 幅 16、15 万件でもつまみは 40 以上、いちばん下でもはみ出さない。</summary>
    [Fact]
    public void ThemeScrollBar_IsWide_AndItsThumbStaysLongAndInside() => StaRunner.Run(() =>
    {
        _ = new ContextMenu(); // WPF の部品を先に作る（pack:// の読み込みを使えるようにする）
        var theme = new ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        var bar = new ScrollBar
        {
            Style = (Style)theme[typeof(ScrollBar)],
            Orientation = Orientation.Vertical,
            Minimum = 0,
            Maximum = 150_000 * 300,
            ViewportSize = 800,
            Height = 600,
        };
        bar.Resources.MergedDictionaries.Add(theme);
        void Layout()
        {
            bar.Measure(new Size(100, 600));
            bar.Arrange(new Rect(0, 0, bar.DesiredSize.Width, 600));
            bar.UpdateLayout();
        }
        Layout();
        Assert.Equal(16, bar.ActualWidth);
        var track = (Track)bar.Template.FindName("PART_Track", bar);
        Assert.InRange(track.Thumb.ActualHeight, 39.5, 41);

        bar.Value = bar.Maximum;
        Layout();
        var bottom = track.Thumb.TranslatePoint(new Point(0, track.Thumb.ActualHeight), bar).Y;
        Assert.InRange(bottom, 590, 600.5); // いちばん下でつまみの下の端がバーの下の端
        return 0;
    });
}
