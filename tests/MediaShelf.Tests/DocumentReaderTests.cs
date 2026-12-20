using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Reading;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>読み取った紙（文字の入っていない PDF）と画像の中の文字。文はすべて架空。</summary>
public sealed class DocumentReaderTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static SKBitmap Paper(params string[] lines)
    {
        var bitmap = new SKBitmap(1240, 1754);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var font = new SKFont(SKTypeface.FromFamilyName("Yu Gothic"), 36);
        using var ink = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        for (var i = 0; i < lines.Length; i++)
            canvas.DrawText(lines[i], 120, 200 + (i * 70), SKTextAlign.Left, font, ink);
        return bitmap;
    }

    /// <summary>絵だけを貼った PDF。</summary>
    private string ScannedPdf(params SKBitmap[] pages)
    {
        var path = _temp.Combine("架空の読み取り.pdf");
        using var document = SKDocument.CreatePdf(path);
        foreach (var page in pages)
        {
            document.BeginPage(595, 842).DrawBitmap(page, new SKRect(0, 0, 595, 842), new SKSamplingOptions(SKFilterMode.Linear));
            document.EndPage();
        }
        document.Close();
        return path;
    }

    [Fact]
    public void ScannedPaper_AndPictures_AreReadByWindows()
    {
        if (WindowsTextReader.Create() is not { } windows)
            return; // 日本語の読み取りが入っていない PC
        using var first = Paper("架空の旅行の領収書", "京都の宿に二泊しました");
        using var second = Paper("海に沈む夕日を見た日");
        var reader = new DocumentReader(windows);
        var pages = reader.Read(ScannedPdf(first, second));
        Assert.Equal([1, 2], pages.Select(p => p.Place));
        Assert.Contains("領収書", ContentSearch.Clean(pages[0].Text));
        Assert.Contains("京都の宿", ContentSearch.Clean(pages[0].Text));
        Assert.Contains("沈む夕日", ContentSearch.Clean(pages[1].Text));

        var picture = _temp.Combine("架空の紙.png");
        using (var data = first.Encode(SKEncodedImageFormat.Png, 100))
            File.WriteAllBytes(picture, data!.ToArray()!);
        Assert.Contains("領収書", ContentSearch.Clean(Assert.Single(reader.Read(picture)).Text));
    }

    [Fact]
    public void OnlyPagesWithoutText_AreReadAsPictures()
    {
        using var blank = Paper();
        var fake = new Fake();
        Assert.Equal([new DocumentPage(1, "絵の文字"), new DocumentPage(2, "絵の文字")], new DocumentReader(fake).Read(ScannedPdf(blank, blank)));
        var text = _temp.Combine("架空のメモ.txt");
        File.WriteAllText(text, "文字のファイル");
        Assert.Equal([new DocumentPage(0, "文字のファイル")], new DocumentReader(fake).Read(text));
        Assert.Equal(2, fake.Count);
        Assert.Empty(new DocumentReader(null).Read(ScannedPdf(blank))); // 読み取りが使えない PC
    }

    private sealed class Fake : IPictureTextReader
    {
        public int Count { get; private set; }

        public string Read(PageBitmap picture)
        {
            Count++;
            return "絵の文字";
        }
    }
}
