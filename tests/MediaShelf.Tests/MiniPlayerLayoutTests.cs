using System.Windows;
using System.Windows.Controls;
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
}
