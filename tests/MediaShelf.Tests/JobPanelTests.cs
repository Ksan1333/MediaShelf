using System.Windows;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>「裏の作業」のパネルの大きさと場所（2026-12-23 ユーザー希望「最大表示、最低限表示、最小表示に分けたい」「つかんで移動できるようにしたい」）。</summary>
[Collection(ViewCollection.Name)]
public sealed class JobPanelTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public JobPanelTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private ShellViewModel CreateShell() =>
        new(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));

    /// <summary>見出しは、列に乗らない作業も数える。1 行だけの間は、割合の平均も出す。</summary>
    [Fact]
    public void Heading_CountsEverything_AndShowsThePercentWhenSmall()
    {
        var shell = CreateShell();
        Assert.False(shell.HasActivityPanel);
        shell.BeginActivity("架空の展開").Percent = 40;
        var other = shell.BeginActivity("架空のコピー");
        Assert.Equal("動いている 2", shell.ActivitySummary);
        shell.Jobs.ShrinkCommand.Execute(null);
        Assert.Equal("動いている 2・40%", shell.ActivitySummary);
        var said = 0;
        shell.PropertyChanged += (_, e) => said += e.PropertyName == nameof(ShellViewModel.ActivitySummary) ? 1 : 0;
        other.Percent = 81;
        Assert.Equal("動いている 2・60%", shell.ActivitySummary);
        Assert.Equal(1, said);
    }

    /// <summary>つかんだ分だけ動き、窓の外へは出ない。窓や中身の大きさが変わっても収まり、次に起動しても同じ大きさと場所。</summary>
    [Fact]
    public void Panel_CanBeMoved_StaysInside_AndIsRemembered() => UiThread.Run(() =>
    {
        var shell = CreateShell();
        shell.BeginActivity("架空の展開").Percent = 40;
        var view = new ActivityPanel { DataContext = shell };
        Rect Card() => new(view.Card.TranslatePoint(default, view), view.Card.RenderSize);
        void Move(double x, double y)
        {
            view.Grab();
            view.Drag(new Vector(x, y));
            view.LetGo();
            UiThread.Layout(view, 1000, 700);
        }
        UiThread.Layout(view, 1000, 700);
        var first = Card();
        Assert.Equal((980, 652), (Math.Round(first.Right), Math.Round(first.Bottom))); // はじめは右下
        Assert.Equal(2, shell.ToastRoom);

        Move(-2, 1); // 押しただけ
        Assert.Equal(first, Card());
        Move(-300, -200);
        Assert.Equal((Math.Round(first.X - 300), Math.Round(first.Y - 200)), (Math.Round(Card().X), Math.Round(Card().Y)));
        Assert.Equal(0, shell.ToastRoom); // 知らせは、空いた右下まで使う
        Move(-5000, -5000);
        Assert.Equal((12, 12), (Card().X, Card().Y));
        Move(400, 5000);
        Assert.Equal(652, Math.Round(Card().Bottom));

        shell.Jobs.GrowCommand.Execute(null); // 下の端に置いたまま大きくすると、上へ伸びる
        UiThread.Layout(view, 1000, 700);
        Assert.Equal(652, Math.Round(Card().Bottom));
        UiThread.Layout(view, 620, 420);
        Assert.True(new Rect(0, 0, 620, 420).Contains(Card()));
        for (var i = 0; i < 12; i++)
            shell.BeginActivity($"架空の作業 {i}").Percent = i;
        UiThread.Layout(view, 620, 420); // 作業が多くて入りきらなければ、中を送る（下が切れて見えなくならない）
        var list = (System.Windows.Controls.ScrollViewer)view.FindName("List");
        Assert.True(list.ScrollableHeight > 0);
        Assert.True(list.TranslatePoint(new Point(0, list.ActualHeight), view).Y <= Card().Bottom);
        Assert.True(Card().Bottom <= 420);

        var again = CreateShell();
        Assert.Equal(shell.Jobs.Look, again.Jobs.Look);
        Assert.True(again.Jobs.IsOpen);
        return Task.CompletedTask;
    });
}
