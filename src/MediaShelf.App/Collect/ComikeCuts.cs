using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// サークルカットの保存と読み込み（2026-12-15 ユーザー希望「サークルカットは必須」）。公式の Web カタログの画面に出したカット・選んだ画像ファイル・
/// 貼り付けた画像を、どの形式でも PNG にして、回ごとのフォルダー（collect\comike\C109\cuts\番号.png）に置く。
/// </summary>
public static class ComikeCuts
{
    /// <summary>受け付ける画像の大きさ（間違えて巨大なファイルを選んだとき）。</summary>
    public const long MaxBytes = 40 << 20;

    /// <summary>しまうときの長辺（カットは小さいので、ふつうはそのまま）。</summary>
    const int LongestSide = 1600;

    /// <summary>これより小さいものは、アイコンなどの間違い。</summary>
    const int ShortestSide = 40;

    /// <summary>画像のファイルの中身を読む。画像でない・小さすぎるものは null。</summary>
    public static BitmapSource? Decode(byte[] image)
    {
        if (image.Length == 0 || image.LongLength > MaxBytes)
            return null;
        try
        {
            using var stream = new MemoryStream(image);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
            return frame.PixelWidth < ShortestSide || frame.PixelHeight < ShortestSide ? null : frame;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException
                                   or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>カットを PNG で保存する（前のカットは置き換える）。</summary>
    public static void Save(ComikeFiles files, long circleId, BitmapSource image) => Write(files.CutPath(circleId), image, LongestSide, new PngBitmapEncoder());

    /// <summary>お品書きを足す（値段などの細かい字が読めるように、カットより大きく残す）。</summary>
    public static void SaveMenu(ComikeFiles files, long circleId, BitmapSource image)
    {
        Directory.CreateDirectory(files.MenuFolder);
        // JPEG は透けた所が黒くなるので、白い地に重ねる
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var all = new Rect(0, 0, image.PixelWidth, image.PixelHeight);
            dc.DrawRectangle(Brushes.White, null, all);
            dc.DrawImage(image, all);
        }
        var flat = new RenderTargetBitmap(image.PixelWidth, image.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        flat.Render(visual);
        Write(files.NextMenuPath(circleId), flat, 3000, new JpegBitmapEncoder { QualityLevel = 92 });
    }

    static void Write(string path, BitmapSource image, int limit, BitmapEncoder encoder)
    {
        var longest = Math.Max(image.PixelWidth, image.PixelHeight);
        if (longest > limit)
        {
            var scale = (double)limit / longest;
            image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".new";
        using (var stream = File.Create(temp))
        {
            encoder.Frames.Add(BitmapFrame.Create(image));
            encoder.Save(stream);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>画像を、出す幅に縮めて読む（ファイルはつかんだままにしない）。読めなければ null。</summary>
    public static ImageSource? Load(string path, int width)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // 保存し直したカットを出す
            image.DecodePixelWidth = width;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>クリップボードの画像（画像そのものか、画像のファイル 1 つ）。なければ null。</summary>
    public static BitmapSource? FromClipboard()
    {
        try
        {
            if (Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList() is { Count: > 0 } files && files[0] is { } file)
                return FromFile(file);
            return Clipboard.ContainsImage() && Clipboard.GetImage() is { } image && image.PixelWidth >= ShortestSide && image.PixelHeight >= ShortestSide
                ? new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0) : null; // クリップボードの画像は、透けの値が正しくないことがある
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return null; // ほかのアプリがクリップボードを使っている
        }
    }

    public static BitmapSource? FromFile(string path)
    {
        try
        {
            return new FileInfo(path) is { Exists: true, Length: <= MaxBytes } ? Decode(File.ReadAllBytes(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
