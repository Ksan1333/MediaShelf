using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Collect;

/// <summary>サイトの絵のファイルを、並べる大きさで読む（裏で呼ぶ）。</summary>
internal static class SitePicture
{
    /// <summary>読めなければ null（AVIF など、Windows が開けない形式・途中までのファイル）。</summary>
    public static ImageSource? Load(string path, int width)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var real = BitmapFrame.Create(file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).PixelWidth;
            file.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            if (real > width)
                image.DecodePixelWidth = width; // 小さい絵は、引き伸ばして読まない
            image.StreamSource = file;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException
            or UnauthorizedAccessException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
