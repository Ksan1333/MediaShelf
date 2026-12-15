using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// v0.55.1（2026-11-04 ユーザー指摘）: 「〇〇を変える」の画面で、開き方・まとめ方の深さの背景が白く、文字が見にくい。
/// スクロールなしで収まるようにしたい。描いた画素で確かめる（ウィンドウは出さない）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class MediaDialogLookTests
{
    private static readonly MediaEditOptions Own = new(true, () => [], f => f.RelativePath);
    private static readonly MediaEditOptions Builtin = new(false, () => [], f => f.RelativePath);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dialog_HasNoWhiteBackgrounds_AndFitsWithoutScrolling(bool own)
    {
        var (white, height) = StaRunner.Run(() =>
        {
            // 自分のメディア（開き方を選べる）と基本メディア（選べない）。どちらもまとめ方なし = 深さの札は無効
            var request = new MediaEditRequest("架空のメディア", "image", MediaKind.Image, ["jpg", "png"],
                [new MediaFolder("root", "架空")], FolderGrouping.Auto);
            var dialog = new MediaDialog("「架空のメディア」の設定", request, null, _ => null, own ? Own : Builtin);
            var bitmap = Render(dialog);
            return (CountWhiteBlocks(bitmap), bitmap.PixelHeight);
        });
        Assert.True(white == 0, $"白い面が {white} 升あります（無効の一覧の既定の背景）");
        Assert.True(height <= 700, $"高さが {height}px あります（スクロールなしで収まる高さにする）");
    }

    private static RenderTargetBitmap Render(Window dialog)
    {
        var content = (UIElement)dialog.Content;
        dialog.Content = null;
        var host = new Border { Background = dialog.Background, Width = dialog.Width, Child = content };
        host.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) });
        TextElement.SetFontSize(host, dialog.FontSize);
        TextElement.SetForeground(host, dialog.Foreground);
        host.Measure(new Size(dialog.Width, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth), (int)Math.Ceiling(host.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        dialog.Close();
        return bitmap;
    }

    /// <summary>
    /// 白い面の大きさ（全部ほぼ白の 8×8 の升の数）。v1.7.0 でテーマの文字が Pocket と同じ純白（#FFFFFF）になったので、
    /// 画素の数では文字も数えてしまう。文字の線は 8×8 を埋めないので、面だけが数に入る。
    /// </summary>
    private static int CountWhiteBlocks(BitmapSource bitmap)
    {
        const int size = 8;
        var stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        bool White(int x, int y)
        {
            var i = y * stride + x * 4;
            return pixels[i] >= 250 && pixels[i + 1] >= 250 && pixels[i + 2] >= 250;
        }
        var count = 0;
        for (var top = 0; top + size <= bitmap.PixelHeight; top += size)
        {
            for (var left = 0; left + size <= bitmap.PixelWidth; left += size)
            {
                if (Enumerable.Range(top, size).All(y => Enumerable.Range(left, size).All(x => White(x, y))))
                    count++;
            }
        }
        return count;
    }
}
