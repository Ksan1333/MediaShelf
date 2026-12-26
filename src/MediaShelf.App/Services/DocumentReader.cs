using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using MediaShelf.App.AiTagging;
using MediaShelf.Collecting;
using MediaShelf.Core.Jobs;
using MediaShelf.Reading;
using SkiaSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace MediaShelf.App.Services;

/// <summary>絵の中の文字を読む（テストでは偽物に替える）。</summary>
public interface IPictureTextReader
{
    string Read(PageBitmap picture);
}

/// <summary>Windows に付いている文字の読み取り（Windows.Media.Ocr）。この PC の中だけで動く。</summary>
public sealed class WindowsTextReader : IPictureTextReader
{
    private readonly OcrEngine _engine;

    private WindowsTextReader(OcrEngine engine) => _engine = engine;

    /// <summary>日本語の読み取りが Windows に入っていなければ null（設定の「言語」で日本語を足すと入る）。</summary>
    public static WindowsTextReader? Create() =>
        OcrEngine.TryCreateFromLanguage(new Language("ja")) is { } engine ? new(engine) : null;

    /// <summary>読める絵の一辺の上限。</summary>
    public static int Longest => (int)OcrEngine.MaxImageDimension;

    public string Read(PageBitmap picture) => string.Join('\n', Recognize(picture).Lines.Select(l => l.Text));

    /// <summary>行ごとの、語とその場所（絵の点の数）。</summary>
    public IReadOnlyList<IReadOnlyList<TextWord>> ReadWords(PageBitmap picture) =>
        [.. Recognize(picture).Lines.Select(l => l.Words.Select(w => new TextWord(w.Text, new(w.BoundingRect.X, w.BoundingRect.Y, w.BoundingRect.Width, w.BoundingRect.Height))).ToList())];

    private OcrResult Recognize(PageBitmap picture)
    {
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(picture.Bgra.AsBuffer(), BitmapPixelFormat.Bgra8, picture.Width, picture.Height, BitmapAlphaMode.Ignore);
        return _engine.RecognizeAsync(bitmap).AsTask().GetAwaiter().GetResult();
    }
}

/// <summary>書類と画像の中の文字を読む。文字の入っていないページ（読み取った紙）は、絵にして読み取る。元のファイルは読むだけ。</summary>
public sealed class DocumentReader(IPictureTextReader? pictures)
{
    /// <summary>絵にする大きさ（長いほう）。A4 なら約 220 dpi で、本文の小さな字まで読める。</summary>
    private const int PageSize = 2600;

    private static readonly string[] Pictures = [".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp", ".heic"];

    public static bool IsSupported(string path) => DocumentText.IsSupported(path) || IsPicture(path);

    private static bool IsPicture(string path) => Pictures.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>読めなければ ReadingException。</summary>
    public IReadOnlyList<DocumentPage> Read(string path, CancellationToken cancel = default)
    {
        if (IsPicture(path))
            return pictures is not null && pictures.Read(Load(path, PageSize, 1)) is { Length: > 0 } text ? [new(0, text)] : [];
        var blank = new List<int>();
        var pages = DocumentText.Read(path, blank, cancel);
        if (pictures is null || blank.Count == 0)
            return pages;
        var all = new List<DocumentPage>(pages);
        using var pdf = PdfPageSource.Open(path);
        foreach (var place in blank)
        {
            cancel.ThrowIfCancellationRequested();
            JobPause.Checkpoint(); // 読み取りは 1 ページに何秒もかかる
            try
            {
                if (pictures.Read(pdf.RenderPage(place - 1, Math.Min(PageSize, WindowsTextReader.Longest))) is { Length: > 0 } found)
                    all.Add(new(place, found));
            }
            catch (ReadingException)
            {
                // 壊れた 1 ページのために、ほかのページまで捨てない
            }
        }
        return [.. all.OrderBy(p => p.Place)];
    }

    /// <summary>長いほうを size にした絵（大きくするのは most 倍まで）。</summary>
    internal static PageBitmap Load(string path, int size, double most)
    {
        try
        {
            using var bitmap = WdTagger.Decode(path);
            var scale = Math.Min(most, (double)size / Math.Max(bitmap.Width, bitmap.Height));
            var info = new SKImageInfo(Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Premul);
            using var target = new SKBitmap(info);
            using (var canvas = new SKCanvas(target))
            using (var image = SKImage.FromBitmap(bitmap))
            {
                canvas.Clear(SKColors.White); // 透明な所は白い紙とみなす
                canvas.DrawImage(image, new SKRect(0, 0, info.Width, info.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            }
            return new(info.Width, info.Height, target.Bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new ReadingException($"「{Path.GetFileName(path)}」を読めませんでした", ex);
        }
    }
}
