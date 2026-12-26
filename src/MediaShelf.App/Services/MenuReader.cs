using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Collecting;
using MediaShelf.Reading;

namespace MediaShelf.App.Services;

/// <summary>お品書きから読んだ品物と、読んだ所の絵。</summary>
public sealed record MenuItemRead(ComikeMenuItem Item, ImageSource Picture);

/// <summary>即売会のお品書きの絵から、名前と値段を読む（組にするのは <see cref="ComikeMenuText"/>）。この PC の中だけで動く。</summary>
public static class MenuReader
{
    /// <summary>読む大きさ（長いほう）。X の絵は小さいので、2 倍まで大きくしてから読む。</summary>
    const int Size = 3000;

    /// <summary>画面の外で呼ぶ（1 枚に 1 秒ほど）。</summary>
    /// <exception cref="ReadingException">絵が壊れている・消えている。</exception>
    public static IReadOnlyList<MenuItemRead> Read(WindowsTextReader reader, string path)
    {
        var picture = DocumentReader.Load(path, Math.Min(Size, WindowsTextReader.Longest), 2);
        return [.. ComikeMenuText.Read(reader.ReadWords(picture)).Select(i => new MenuItemRead(i, Crop(picture, i.Box)))];
    }

    /// <summary>読んだ所だけの絵（元の大きな絵を持ち続けないよう、写す）。</summary>
    static BitmapSource Crop(PageBitmap picture, WordBox box)
    {
        var edge = box.Height * 0.25;
        var (left, top) = ((int)Math.Clamp(box.X - edge, 0, picture.Width - 1), (int)Math.Clamp(box.Y - edge, 0, picture.Height - 1));
        var (width, height) = ((int)Math.Clamp(box.Width + edge * 2, 1, picture.Width - left), (int)Math.Clamp(box.Height + edge * 2, 1, picture.Height - top));
        var bytes = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            Array.Copy(picture.Bgra, ((top + y) * picture.Width + left) * 4, bytes, y * width * 4, width * 4);
        var crop = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bytes, width * 4);
        crop.Freeze();
        return crop;
    }
}
