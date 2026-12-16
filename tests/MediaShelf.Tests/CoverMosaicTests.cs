using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// v1.4.2（2026-11-07 ユーザー「画面の要素の表示が遅い」）: グループのカードの 2×2 の表紙をテンプレートから軽い部品に替えた。
/// 前と同じに描けているかを、描いた画素で確かめる（ウィンドウは出さない）。
/// </summary>
public sealed class CoverMosaicTests
{
    private static WorkRow Row(string name, MediaKind kind = MediaKind.Video) => new(new WorkSummary("w" + name, "r1", @"10_動画\" + name, WorkUnit.File, kind,
        name, AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow), "ルート", RootState.Online);

    private static BitmapSource Solid(Color color)
    {
        var pixels = Enumerable.Range(0, 16 * 16).SelectMany(_ => new[] { color.B, color.G, color.R, (byte)255 }).ToArray();
        var bitmap = BitmapSource.Create(16, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 16 * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Color PixelAt(BitmapSource bitmap, int x, int y)
    {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    private static RenderTargetBitmap Render(FrameworkElement element)
    {
        element.Measure(new Size(200, 200));
        element.Arrange(new Rect(0, 0, 200, 200));
        element.UpdateLayout();
        var bitmap = new RenderTargetBitmap(200, 200, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        bitmap.Freeze(); // テストのスレッドで画素を読む
        return bitmap;
    }

    [Fact]
    public void FourCovers_AreDrawnTwoByTwo_InOrder_AndLateThumbnailsAppear()
    {
        var (before, after, tiles) = StaRunner.Run(() =>
        {
            var rows = new[] { Row("a"), Row("b"), Row("c"), Row("d") };
            rows[0].SetThumbnail(Solid(Colors.Red));
            rows[1].SetThumbnail(Solid(Colors.Lime));
            rows[2].SetThumbnail(Solid(Colors.Blue));
            var mosaic = new CoverMosaic { Covers = rows };
            var first = Render(mosaic);
            // 4 枚目のサムネイルはあとから届く（画面に出ている間は描き直す）
            mosaic.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            rows[3].SetThumbnail(Solid(Colors.Yellow));
            var second = Render(mosaic);
            return (first, second, mosaic.TileParts.Count);
        });
        Assert.Equal(4, tiles);
        Assert.Equal(Colors.Red, PixelAt(before, 50, 50));    // 左上
        Assert.Equal(Colors.Lime, PixelAt(before, 150, 50));  // 右上
        Assert.Equal(Colors.Blue, PixelAt(before, 50, 150));  // 左下
        Assert.NotEqual(Colors.Yellow, PixelAt(before, 150, 150)); // まだ種類の印
        Assert.Equal(Colors.Yellow, PixelAt(after, 150, 150));
    }

    [Fact]
    public void BlurredCovers_AreBlurred_AndRevealOnHoverOnlyWhenTheMouseIsOver()
    {
        var (blurred, plain, revealedWithoutMouse) = StaRunner.Run(() =>
        {
            var rows = new[] { Row("a"), Row("b") };
            rows[0].SetThumbnail(Solid(Colors.Red));
            rows[1].SetThumbnail(Solid(Colors.Blue));
            (rows[0].IsBlurred, rows[0].BlurRadius) = (true, 24);
            var mosaic = new CoverMosaic { Covers = rows, RevealOnHover = true };
            Render(mosaic);
            return (mosaic.TileParts[0].Effect is BlurEffect { Radius: 24 }, mosaic.TileParts[1].Effect is null, mosaic.TileParts[0].Effect is null);
        });
        Assert.True(blurred);
        Assert.True(plain);
        Assert.False(revealedWithoutMouse); // マウスを乗せていなければ、ぼかしたまま
    }
}
