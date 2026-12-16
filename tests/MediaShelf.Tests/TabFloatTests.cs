using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>帯の外へ引き出したタブの札（2026-12-16 ユーザー希望「タブの角丸長方形だけがフヨフヨする感じ」）。</summary>
[Collection(ViewCollection.Name)]
public sealed class TabFloatTests
{
    private static void OnSta(Action body) => StaRunner.Run(() =>
    {
        body();
        return true;
    });

    /// <summary>ゆれはマウスに遅れて始まり、札はマウスから離れず、止めると落ち着く。</summary>
    [Fact]
    public void Sway_LagsBehindThePointer_StaysNear_AndSettles()
    {
        var sway = default(Sway).Next(new Vector(20, 0), 1 / 60.0);
        Assert.True(sway.X < 0); // 右へ動かすと、左に遅れる
        Assert.True(sway.Angle > 0);

        for (var i = 0; i < 30; i++)
            sway = sway.Next(new Vector(200, -200), 1 / 60.0);
        Assert.InRange(sway.X, -Sway.Limit, Sway.Limit);
        Assert.InRange(sway.Y, -Sway.Limit, Sway.Limit);

        var overshot = false;
        for (var i = 0; i < 120; i++)
        {
            sway = sway.Next(default, 1 / 60.0);
            overshot |= sway.X > 0.5; // 行き過ぎて戻る（ゆれる）
        }
        Assert.True(overshot);
        Assert.InRange(sway.X, -0.1, 0.1);
        Assert.InRange(sway.Y, -0.1, 0.1);
    }

    /// <summary>こまが抜けても（0.05 秒ごとでも）発散しない。</summary>
    [Fact]
    public void Sway_DoesNotBlowUp_WhenFramesAreDropped()
    {
        var sway = default(Sway);
        for (var i = 0; i < 100; i++)
            sway = sway.Next(new Vector(i % 2 == 0 ? 300 : -300, 50), 0.05);
        for (var i = 0; i < 60; i++)
            sway = sway.Next(default, 0.05);
        Assert.InRange(sway.X, -0.1, 0.1);
        Assert.InRange(sway.SpeedX, -1, 1);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(10, 0)]
    [InlineData(150, 1)]
    [InlineData(350, 3)]
    [InlineData(9999, 3)]
    public void InsertIndex_IsThePlaceUnderThePointer(double along, int expected) =>
        Assert.Equal(expected, TabStripPanel.InsertIndex(along, 100, 3));

    /// <summary>離した所が画面の端でも、窓の上の端（つかむ所）が画面の中に入る。</summary>
    [Fact]
    public void DroppedWindow_IsKeptInsideTheScreen()
    {
        var screen = new Rect(0, 0, 1920, 1040);
        Assert.Equal(new Rect(100, 50, 800, 600), TabWindows.KeepInside(new Rect(100, 50, 800, 600), screen));
        Assert.Equal(new Rect(0, 0, 800, 600), TabWindows.KeepInside(new Rect(-40, -300, 800, 600), screen));
        Assert.Equal(new Rect(1120, 440, 800, 600), TabWindows.KeepInside(new Rect(1800, 900, 800, 600), screen));
        Assert.Equal(0, TabWindows.KeepInside(new Rect(10, 10, 2500, 1300), screen).Top);
    }

    /// <summary>引き出したタブの場所はつまり、重ねた所にすき間があく（横・縦とも）。</summary>
    [Theory]
    [InlineData(Orientation.Horizontal)]
    [InlineData(Orientation.Vertical)]
    public void Strip_ClosesTheLiftedPlace_AndOpensAGapUnderThePointer(Orientation orientation) => OnSta(() =>
    {
        var panel = new TabStripPanel { Orientation = orientation, MaxTabWidth = 100, RowHeight = 34 };
        var tabs = Enumerable.Range(0, 4).Select(i => new Border { DataContext = "タブ" + i }).ToList();
        foreach (var tab in tabs)
            panel.Children.Add(tab);
        var length = orientation == Orientation.Vertical ? 34 : 100;
        double[] Places()
        {
            panel.Measure(new Size(800, 800));
            panel.Arrange(new Rect(0, 0, 800, 800));
            return [.. tabs.Select(t => panel.Along((Point)VisualTreeHelper.GetOffset(t)) / length)];
        }
        Assert.Equal([0, 1, 2, 3], Places());
        try
        {
            panel.SetLifted(tabs[1].DataContext);
            var lifted = Places();
            Assert.Equal((0, 1, 2), (lifted[0], lifted[2], lifted[3]));
            Assert.Equal(3 * length, panel.Along((Point)(Vector)panel.DesiredSize));

            panel.GapIndex = 2;
            var gap = Places();
            Assert.Equal((0, 1, 3), (gap[0], gap[2], gap[3]));
            Assert.Equal(2, panel.InsertIndexAt(2.5 * length)); // あけたすき間の上にいる間、答えが変わらない

            panel.GapIndex = -1;
        }
        finally
        {
            panel.SetLifted(null);
        }
        Assert.Equal([0, 1, 2, 3], Places());
    });

    /// <summary>別の窓の帯では、入る分だけ 1 つ広く数える。</summary>
    [Fact]
    public void AnotherStrip_MakesRoomForTheComingTab() => OnSta(() =>
    {
        var panel = new TabStripPanel { MaxTabWidth = 200 };
        for (var i = 0; i < 3; i++)
            panel.Children.Add(new Border { DataContext = "別のタブ" + i });
        panel.Measure(new Size(400, 34));
        Assert.Equal(400.0 / 3, panel.TabLength, 3);
        panel.GapIndex = 1;
        panel.Measure(new Size(400, 34));
        Assert.Equal(100, panel.TabLength, 3);
    });

    /// <summary>札の絵はタブの角丸の長方形だけで、まわりは透けている（窓は出さずに描く。絵は環境変数 MS_SHOTS_DIR があれば残す）。</summary>
    [Fact]
    public void Float_IsOnlyTheRoundedTab() => OnSta(() =>
    {
        var tab = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x30)),
            CornerRadius = new CornerRadius(8),
            Child = new TextBlock { Text = "架空のフォルダー", Foreground = Brushes.White, Margin = new Thickness(12, 8, 0, 0) },
        };
        tab.Measure(new Size(190, 34));
        tab.Arrange(new Rect(40, 0, 190, 34)); // 帯の途中にあるタブ（ずれが絵に入らないこと）
        var floating = new TabFloat(tab, new Point(30, 10));
        var content = (FrameworkElement)floating.Content;
        floating.Content = null;
        var size = new Size(floating.Width, floating.Height);
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        if (Environment.GetEnvironmentVariable("MS_SHOTS_DIR") is { Length: > 0 } folder)
        {
            var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
            using var file = File.Create(Path.Combine(folder, "tab-float.png"));
            encoder.Save(file);
        }
        byte[] Pixel(double x, double y)
        {
            var at = new byte[4];
            bitmap.CopyPixels(new Int32Rect((int)x, (int)y, 1, 1), at, 4, 0);
            return at;
        }
        Assert.True(Pixel(1, 1)[3] < 8); // 窓の角は透けている
        Assert.Equal(255, Pixel(size.Width / 2, size.Height / 2)[3]);
        Assert.Equal(0x30, Pixel(size.Width / 2 + 60, size.Height / 2)[0]); // タブの地
        floating.Close();
    });
}
