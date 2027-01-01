using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>WPF で描いたページを、線と字の形のまま PDF に書く部品。</summary>
public sealed class DrawingPdfTests
{
    static DrawingGroup Page(string text)
    {
        var page = new DrawingGroup();
        using var dc = page.Open();
        dc.PushTransform(new TranslateTransform(100, 50));
        dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, 20, 10));
        dc.Pop();
        var bent = new StreamGeometry();
        using (var g = bent.Open())
        {
            g.BeginFigure(new Point(10, 180), isFilled: false, isClosed: false);
            g.PolyLineTo([new Point(290, 180), new Point(290, 190)], isStroked: true, isSmoothJoin: false);
        }
        dc.DrawGeometry(null, new Pen(Brushes.Black, 2), bent);
        dc.DrawText(new FormattedText(text, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, new Typeface("MS Gothic"), 12, Brushes.Red, 1), new Point(10, 10));
        dc.DrawImage(Picture, new Rect(0, 100, 40, 30));
        return page;
    }

    static readonly System.Windows.Media.Imaging.BitmapSource Picture = DemoComike.Picture(7, 80, 60, null);

    [Fact]
    public void Pages_KeepTheShapes_AndUseEachLetterOnce()
    {
        using var file = new MemoryStream();
        var pdf = new DrawingPdf(file);
        pdf.AddPage(Page("地図 地図"), new Size(300, 200));
        pdf.AddPage(Page("図"), new Size(300, 200));
        pdf.Finish("架空の題");
        var text = Encoding.Latin1.GetString(file.ToArray());

        // 目録に書いた位置に、その番号のものがある
        var table = int.Parse(Regex.Match(text, @"startxref\n(\d+)").Groups[1].ValueSpan, CultureInfo.InvariantCulture);
        Assert.StartsWith("xref\n", text[table..], StringComparison.Ordinal);
        var places = Regex.Matches(text[table..], @"(\d{10}) 00000 n").Select((m, i) => (At: int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture), Number: i + 1)).ToList();
        Assert.All(places, p => Assert.StartsWith($"{p.Number} 0 obj\n", text[p.At..], StringComparison.Ordinal));
        Assert.Contains($"/Size {places.Count + 1}/", text[table..], StringComparison.Ordinal);

        Assert.Equal((2, 2, 1), (Regex.Count(text, "/Type/Page/"), Regex.Count(text, "/Subtype/Form"), Regex.Count(text, "/Subtype/Image"))); // 字は「地」と「図」、絵は 1 枚
        var read = PdfDrawing.Read(file.ToArray());
        Assert.Equal((300, 200), (read.Width, read.Height));
        var box = Assert.Single(read.Shapes, s => !s.Stroked);
        Assert.Equal((100, 50, 20, 10), (Math.Round(box.X, 2), Math.Round(box.Y, 2), Math.Round(box.Width, 2), Math.Round(box.Height, 2))); // 上下が逆にならない
        var line = Assert.Single(read.Shapes, s => s.Stroked);
        Assert.Equal((10, 180, 280, 10, 2), (Math.Round(line.X, 2), Math.Round(line.Y, 2), Math.Round(line.Width, 2), Math.Round(line.Height, 2), line.Line)); // 塗らない線もなくならない
    }

    [Fact]
    public void WithoutPages_ItIsNotAPdf() => Assert.Throws<InvalidOperationException>(() => new DrawingPdf(new MemoryStream()).Finish("架空"));
}
