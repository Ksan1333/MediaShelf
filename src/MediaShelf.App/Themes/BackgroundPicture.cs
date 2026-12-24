using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Themes;

/// <summary>窓の背景に敷く画像。データのフォルダーに <c>background-〜.jpg</c> として 1 枚だけ置く。</summary>
public static class BackgroundPicture
{
    /// <summary>これより大きい画像は、この幅・高さに縮める（大きいままだと、窓を描くたびに重い）。</summary>
    private const int Longest = 2560;

    /// <summary>選んだ画像を縮めて写し、そのファイルの名前を返す。</summary>
    public static string Import(string path, string folder)
    {
        var bytes = File.ReadAllBytes(path);
        int width, height;
        using (var head = new MemoryStream(bytes))
        {
            var frame = BitmapFrame.Create(head, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            (width, height) = (frame.PixelWidth, frame.PixelHeight);
        }
        var image = Decode(bytes, width >= height ? Math.Min(width, Longest) : 0, height > width ? Math.Min(height, Longest) : 0);
        var name = $"background-{DateTime.UtcNow.Ticks}.jpg";
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(Services.PhotoUpright.Apply(image, Services.PhotoUpright.Of(bytes))));
        Directory.CreateDirectory(folder);
        var made = Path.Combine(folder, name);
        using (var stream = File.Create(made + ".tmp"))
            encoder.Save(stream);
        File.Move(made + ".tmp", made);
        return name;
    }

    /// <summary>写してある画像を読む。ない・読めないときは null（標準の地のまま動く）。</summary>
    public static ImageSource? Load(string folder, string? name)
    {
        if (name is null || PathOf(folder, name) is not { } path)
            return null;
        try { return Read(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException) { return null; }
    }

    internal static ImageSource Read(string path) => Decode(File.ReadAllBytes(path), 0, 0);

    public static void Remove(string folder, string? name)
    {
        if (name is null || PathOf(folder, name) is not { } path)
            return;
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 残っても困らない
    }

    /// <summary>このフォルダーに、この仕組みが作った名前だけを扱う（設定ファイルを手で書き換えても、ほかのファイルを消さない）。</summary>
    private static string? PathOf(string folder, string name) =>
        name == Path.GetFileName(name) && name.StartsWith("background-", StringComparison.Ordinal) && name.EndsWith(".jpg", StringComparison.Ordinal) ? Path.Combine(folder, name) : null;

    private static BitmapImage Decode(byte[] bytes, int width, int height)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (width > 0)
            image.DecodePixelWidth = width;
        if (height > 0)
            image.DecodePixelHeight = height;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
