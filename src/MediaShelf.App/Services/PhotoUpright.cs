using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Services;

/// <summary>写真の向き（EXIF。1〜8）を絵に反映する。WPF は向きの情報を読むだけで、絵を回さない。</summary>
internal static class PhotoUpright
{
    private static readonly string[] Queries = ["/app1/ifd/{ushort=274}", "/ifd/{ushort=274}"];

    /// <summary>写真の向き（なければ 1＝そのまま）。</summary>
    public static int Of(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta)
                foreach (var query in Queries)
                    if (meta.ContainsQuery(query) && meta.GetQuery(query) is { } value)
                        return Convert.ToInt32(value, CultureInfo.InvariantCulture) is >= 1 and <= 8 and var o ? o : 1;
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or FormatException
            or InvalidCastException or OverflowException or IOException or System.Runtime.InteropServices.COMException)
        {
        }
        return 1;
    }

    public static int Of(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return Of(BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None));
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException
            or OverflowException or IOException or System.Runtime.InteropServices.COMException)
        {
            return 1; // 読めない画像は、絵を読む側で知らせる
        }
    }

    /// <summary>縦と横が入れ替わる向きか。</summary>
    public static bool IsSideways(int orientation) => orientation is >= 5 and <= 8;

    public static IEnumerable<Transform> Turns(int orientation) => orientation switch
    {
        2 => [new ScaleTransform(-1, 1)],
        3 => [new RotateTransform(180)],
        4 => [new ScaleTransform(1, -1)],
        5 => [new RotateTransform(90), new ScaleTransform(-1, 1)],
        6 => [new RotateTransform(90)],
        7 => [new RotateTransform(270), new ScaleTransform(-1, 1)],
        8 => [new RotateTransform(270)],
        _ => [],
    };

    /// <summary>向きを反映した絵（ここで描き終える。画面のスレッドに回す仕事を残さない）。</summary>
    public static BitmapSource Apply(BitmapSource image, int orientation)
    {
        if (orientation is < 2 or > 8)
            return image;
        var turned = new CachedBitmap(new TransformedBitmap(image, new TransformGroup { Children = new(Turns(orientation)) }), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        turned.Freeze();
        return turned;
    }
}
