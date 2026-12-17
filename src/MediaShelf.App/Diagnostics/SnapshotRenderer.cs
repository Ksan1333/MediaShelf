using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 画面に表示せずに要素をレイアウトしてビットマップ化する（§7.3）。
/// デスクトップや他のウィンドウは一切読まない。STA スレッドから呼ぶこと。
/// </summary>
public static class SnapshotRenderer
{
    /// <summary>一度描いてから、その場で見た目を替えて書き出す（--switch-look）。</summary>
    internal static Action<FrameworkElement>? SwitchLook { get; set; }

    public static BitmapSource Render(FrameworkElement element, int width, int height, double scale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(element);

        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
        element.UpdateLayout(); // 配置のあとで位置を合わせる要素（並べて表示の動画）があるので、もう一度

        var bitmap = new RenderTargetBitmap(
            (int)Math.Round(width * scale), (int)Math.Round(height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(element);
        bitmap.Freeze();
        return bitmap;
    }

    public static void RenderToPng(FrameworkElement element, int width, int height, double scale, string outputPath)
    {
        if (SwitchLook is { } change)
        {
            SwitchLook = null;
            Render(element, width, height, scale);
            change(element);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Render(element, width, height, scale)));

        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        // 既存ファイルは黙って上書きしない
        using var stream = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write);
        encoder.Save(stream);
    }
}
