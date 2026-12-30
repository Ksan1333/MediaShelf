using System.Windows.Media;
using MediaShelf.App.Themes;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>描いた画面の点と比べるための、画面のさし色（ダーク。0xRRGGBB）。</summary>
internal static class PageColor
{
    public static uint Of(string screen, string name = "Accent")
    {
        var color = Skin.PageTint(name, (Color)new Palette(false)[name + "Color"], NavTiles.DefaultColorOfScreen(screen), light: false);
        return (uint)(color.R << 16 | color.G << 8 | color.B);
    }
}
