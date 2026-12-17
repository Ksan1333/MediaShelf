using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>ビューアの左の一覧（2026-12-15）: 長い名前は 2 行まで出す。前は 1 行で切れて、シリーズの何巻かが見えなかった。名前はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class ViewerListTests
{
    private static IEnumerable<T> All<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                yield return found;
            foreach (var below in All<T>(child))
                yield return below;
        }
    }

    [Fact]
    public void LongNames_TakeTwoLines_WithoutMakingTheRowTaller() => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        var template = ((ListBox)new ShellView().FindPart("ViewerItemList")!).ItemTemplate;
        (double Name, double Row) Heights(string title)
        {
            var row = new WorkRow(new WorkSummary("w", "r1", @"30_manga\" + title + ".zip", WorkUnit.File, MediaKind.Manga, title,
                AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UnixEpoch), "架空", RootState.Online);
            var content = (FrameworkElement)template.LoadContent();
            content.DataContext = row;
            UiThread.Layout(content, 230, 200);
            return (All<TextBlock>(content).Single(t => t.Text == row.DisplayName).ActualHeight, content.DesiredSize.Height);
        }
        Assert.Equal((18, 40), Heights("架空の短い名前"));
        Assert.Equal((36, 40), Heights("架空のとても長いシリーズの名前 一行には入らない 第12巻"));
        Assert.Equal((36, 40), Heights("架空のとても長いシリーズの名前 " + new string('長', 80))); // 3 行目からは出さない（… で切る）
    });
}
