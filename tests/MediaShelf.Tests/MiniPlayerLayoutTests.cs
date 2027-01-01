using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>
/// 音声のミニプレイヤーの幅（2026-12-15）: 窓が狭くても再生位置のバーの場所を残し、長い曲名は … で切る。
/// 前は左の作品名の欄がいつも 300 で、幅 1000 では再生位置のバーがなくなっていた。作品名・曲名は架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class MiniPlayerLayoutTests
{
    /// <summary>再生中の作品の代わり（画面が読む値だけ）。</summary>
    private sealed class Playing
    {
        public string Title => "架空の作品のとても長い名前 途中で切れるはず";
        public string ItemText => "3 / 12";
        public string ItemTitle => "架空の曲のとても長い名前 途中で切れるはず";
        public string TimeText => "1:02:03 / 4:56:07";
        public string SpeedText => "1x";
        public bool HasManyItems => true;
        public bool IsVideo => false;
        public double SeekMaximum => 296;
        public double SeekPosition { get; set; } = 83;
        public double Volume { get; set; } = 70;
    }

    [Theory]
    [InlineData(1280, 300, 200)] // 窓を開いたときの幅では、左の欄は前と同じ 300
    [InlineData(1000, 200, 60)]
    public void SeekBar_KeepsItsRoom_AndTheTrackNameIsTrimmed(double width, double left, double seek) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        var view = new MiniPlayerView { DataContext = new Playing() };
        UiThread.Layout(view, width, 80);

        var column = ((Grid)((Border)view.Content).Child).ColumnDefinitions[0].ActualWidth;
        Assert.InRange(column, left - 25, left);
        Assert.InRange(((FrameworkElement)view.FindName("SeekBar")).ActualWidth, seek, width);

        var name = (FrameworkElement)view.FindName("ItemName");
        Assert.InRange(name.TranslatePoint(new Point(name.ActualWidth, 0), view).X, 0, 16 + column); // 左の欄からはみ出さない（… が見える）
    });

    /// <summary>音量を 100% の前後に動かしても、音量のバーの場所と幅は変わらない（2027-01-02 ユーザー指摘「つかんでる位置が変わっちゃう」）。</summary>
    [Fact]
    public void VolumeBar_StaysInPlace_WhenTheVolumeGoesPast100() => UiThread.Run(async () =>
    {
        await Task.Yield();
        using var player = new PlayerViewModel(new PlaybackTests.FakePlayer(), "架空の作品", [new(@"X:\曲\01.mp3", "01")], isVideo: false);
        var view = new MiniPlayerView { DataContext = player };
        var bar = (Slider)view.FindName("VolumeBar");
        var number = (TextBlock)view.FindName("VolumeNumber");
        Rect At(double volume)
        {
            player.VolumeSlider = volume;
            UiThread.Layout(view, 1280, 80);
            Assert.Equal($"{volume:0}%", number.Text);
            number.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(new FormattedText(number.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(number.FontFamily, number.FontStyle, number.FontWeight, number.FontStretch),
                number.FontSize, Brushes.White, 1).Width <= number.Width, number.Text); // 切れない
            return new(bar.TranslatePoint(default, view), bar.RenderSize);
        }
        var before = At(100);
        Assert.Equal(before, At(120));
        Assert.Equal(before, At(200));
        Assert.Equal(before, At(5));
    });

    /// <summary>再生バーの上のホイールは 10 秒送り（下へ回すと進む）。音量のバーの上では音量（2027-01-02 ユーザー希望「音声も動画と同じようにスクロールで１０秒送りなどしたい」）。</summary>
    [Fact]
    public void Wheel_SeeksOnTheBar_AndChangesTheVolumeOnItsSlider() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var fake = new PlaybackTests.FakePlayer();
        using var player = new PlayerViewModel(fake, "架空の作品", [new(@"X:\曲\01.mp3", "01")], isVideo: false);
        fake.Loaded();
        fake.SetPosition(20);
        var view = new MiniPlayerView { DataContext = player };
        UiThread.Layout(view, 1280, 80);
        var seek = (FrameworkElement)view.FindName("SeekBar");

        Turn(seek, -120);
        Assert.Equal(30, fake.SeekedTo);
        Turn(seek, 240);
        Assert.Equal(10, fake.SeekedTo);
        Turn(seek, -60); // タッチパッドの細かい動きは、1 目盛り分たまってから
        Assert.Equal(10, fake.SeekedTo);
        Turn(seek, -60);
        Assert.Equal(20, fake.SeekedTo);

        player.Volume = 50;
        Turn((FrameworkElement)view.FindName("VolumeBar"), 120);
        Assert.Equal((55, 20), (player.Volume, fake.SeekedTo));
        Turn((FrameworkElement)view.FindName("VolumeBar"), -240);
        Assert.Equal((45, 20), (player.Volume, fake.SeekedTo));
    });

    internal static void Turn(UIElement on, int delta) =>
        on.RaiseEvent(new MouseWheelEventArgs(InputManager.Current.PrimaryMouseDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });
}
