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
            if (frame.PixelWidth < ShortestSide || frame.PixelHeight < ShortestSide)
                return null;
            var own = new CachedBitmap(frame, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad); // 読んだ道具から切り離す（裏で保存できるように）
            own.Freeze();
            return Services.PhotoUpright.Apply(own, Services.PhotoUpright.Of(image)); // スマホで撮った写真は、向きが別に書いてある
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException
                                   or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    /// <summary>カットを PNG で保存する（前のカットは置き換える）。</summary>
    public static void Save(ComikeFiles files, long circleId, BitmapSource image) => Write(files.CutPath(circleId), image, LongestSide, new PngBitmapEncoder());

    /// <summary>絵を足して、その場所を返す。お品書きと新刊は、値段などの細かい字が読めるように、カットより大きく残す。</summary>
    public static string SavePicture(ComikeFiles files, ComikePictureKind kind, long circleId, BitmapSource image)
    {
        var path = files.NextPicturePath(kind, circleId);
        if (kind == ComikePictureKind.Cut)
        {
            Save(files, circleId, image);
            return path;
        }
        Write(path, OnWhite(image), 3000, new JpegBitmapEncoder { QualityLevel = 92 });
        return path;
    }

    /// <summary>会場の地図の絵を足して、その場所を返す（お品書きと同じ大きさまで）。</summary>
    public static string SaveVenue(ComikeFiles files, BitmapSource image)
    {
        var path = files.NextVenuePath();
        Write(path, OnWhite(image), 3000, new JpegBitmapEncoder { QualityLevel = 92 });
        return path;
    }

    /// <summary>白い地に重ねる（JPEG は、透けた所が黒くなるため）。</summary>
    static BitmapSource OnWhite(BitmapSource image)
    {
        var (width, height, stride) = (image.PixelWidth, image.PixelHeight, image.PixelWidth * 4);
        var pixels = new byte[stride * height];
        new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0).CopyPixels(pixels, stride, 0);
        for (var i = 0; i < pixels.Length; i += 4)
            if (255 - pixels[i + 3] is var rest and > 0)
                for (var c = 0; c < 4; c++)
                    pixels[i + c] = (byte)Math.Min(255, pixels[i + c] + rest);
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, stride);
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

    /// <summary>画像を、出す幅に縮めて読む（0 なら元の大きさ。ファイルはつかんだままにしない）。読めなければ null。</summary>
    public static ImageSource? Load(string path, int width)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            // 読んでいる間も、移す・消すができるように開く（保存した直後に種類を変えると、まだ絵を読んでいて移せないことがある）
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = width; // 0 なら縮めない
            image.StreamSource = file;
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
