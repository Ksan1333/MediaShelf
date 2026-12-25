using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.ViewModels;

namespace MediaShelf.Tests;

/// <summary>音声の画面の PDF のページ。速く送っても、通り過ぎたページの絵を持ち続けない。</summary>
public sealed class PdfPageItemTests
{
    [Fact]
    public async Task PageScrolledAway_WhileDrawing_DoesNotKeepItsPicture()
    {
        using var hold = new ManualResetEventSlim();
        var drawn = 0;
        var page = new PdfPageItem(1, 1.4, _ =>
        {
            Interlocked.Increment(ref drawn);
            hold.Wait(TimeSpan.FromMinutes(1));
            var image = BitmapSource.Create(10, 20, 96, 96, PixelFormats.Bgra32, null, new byte[800], 40);
            image.Freeze();
            return image;
        });
        var first = page.ShowAsync();
        SpinWait.SpinUntil(() => Volatile.Read(ref drawn) == 1, TimeSpan.FromMinutes(1)); // PC が混んでいると、描き始めるまでに時間がかかる
        page.Drop();
        hold.Set();
        await first;
        Assert.Null(page.Image);

        await page.ShowAsync(); // 戻ってきたら、描き直す
        Assert.Equal((2, 2d), (drawn, page.Aspect));
        Assert.NotNull(page.Image);
        await page.ShowAsync();
        Assert.Equal(2, drawn);
    }
}
