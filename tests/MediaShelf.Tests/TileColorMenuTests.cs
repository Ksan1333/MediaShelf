using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>
/// アイコンの色のメニュー: どの項目にも、その色の見本が描かれる
/// （2026-11-10 ユーザー指摘「灰色以外色が描画されてない」。見本の部品を使い回して最後の項目にしか出ていなかった）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class TileColorMenuTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void EveryChoice_DrawsItsOwnSwatch()
    {
        var path = _temp.Combine("menu.png");
        var pixels = StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 300, 480, 1.0, Demo: true) { Page = "設定", Dialog = "tile-color-menu" });
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var data = new uint[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(data, converted.PixelWidth * 4, 0);
            return data;
        });

        // 1 行目は「既定の色」、2 行目から NavTiles.Palette の順。見本は左の 0〜80px にある
        bool HasColor(int row, Color color) =>
            Enumerable.Range(row * 30, 30).Any(y => Enumerable.Range(0, 80).Any(x =>
            {
                var c = pixels[y * 300 + x];
                return Math.Abs((int)((c >> 16) & 0xFF) - color.R) < 6 && Math.Abs((int)((c >> 8) & 0xFF) - color.G) < 6 && Math.Abs((int)(c & 0xFF) - color.B) < 6;
            }));
        for (var i = 0; i < NavTiles.Palette.Count; i++)
        {
            var (name, color) = NavTiles.Palette[i];
            Assert.True(HasColor(i + 1, color), $"「{name}」の見本が描かれていない");
        }
    }
}
