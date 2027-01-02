using System.IO;
using System.Windows;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>左の一覧の下の「裏の作業」の行と、押すと開く一覧（2026-12-25 ユーザー希望「右下にあって被っちゃう」「作業は見たいけど、べつのひょうじに」）。</summary>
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

    /// <summary>行は「動いている 2・40%」（割合は平均）、一覧の見出しは全部の段。列に乗らない作業も数え、知らせは札で数える。</summary>
    [Fact]
    public void Row_ShowsWhatIsRunning_AndTheListShowsEverything()
    {
        var shell = CreateShell();
        Assert.False(shell.ShowsActivityPanel);
        shell.BeginActivity("架空の展開").Percent = 40;
        var other = shell.BeginActivity("架空のコピー");
        Assert.Equal(("動いている 2・40%", "動いている 2", 40.0), (shell.ActivityLine, shell.ActivitySummary, shell.ActivityPercent));
        var said = 0;
        shell.PropertyChanged += (_, e) => said += e.PropertyName == nameof(ShellViewModel.ActivityLine) ? 1 : 0;
        other.Percent = 81;
        Assert.Equal("動いている 2・60%", shell.ActivityLine);
        Assert.Equal(1, said);
        Assert.False(shell.ShowsNoticeBadge);

        var notice = shell.BeginActivity("架空の知らせ");
        notice.IsNotice = true;
        Assert.Equal(("動いている 2・60%", "動いている 2・知らせ 1", true), (shell.ActivityLine, shell.ActivitySummary, shell.ShowsNoticeBadge));
        Assert.Equal("架空の展開\n架空のコピー\n架空の知らせ\n押すと一覧を開きます", shell.ActivityTip);

        shell.IsActivityOpen = true;
        foreach (var work in shell.Running.Items.Where(a => !a.IsNotice).ToList())
            shell.EndActivity(work);
        Assert.Equal(("知らせ 1", false, null, true), (shell.ActivityLine, shell.ShowsNoticeBadge, shell.ActivityPercent, shell.IsActivityOpen)); // 知らせだけなら、行の文がその数になる
        shell.EndActivity(notice);
        Assert.Equal((false, false), (shell.ShowsActivityPanel, shell.IsActivityOpen)); // 全部なくなったら、行も一覧も消す
    }

    /// <summary>サイトで 1 件ずつ調べている間は、件数と割合を出す。掃除は止めない（2027-01-02）。</summary>
    [Fact]
    public void Lookup_ShowsHowFarItIs_AndDoesNotBlockTheCleanup()
    {
        var shell = CreateShell();
        using (var shown = new LookupActivity(shell, "架空の情報を調べています"))
        {
            shown.Left(0);
            Assert.False(shell.ShowsActivityPanel); // 調べるものがなければ出さない
            shown.Left(8);
            shown.Left(6);
            var row = Assert.Single(shell.Running.Items);
            Assert.Equal(("2 / 8 件", 25.0, "設定"), (row.Detail, row.Percent, row.OpenText));
            Assert.True(shell.ShowsActivityPanel);
            Assert.Null(shell.CleanupBlocker());
            shown.Left(5);
            Assert.StartsWith("3 / 8 件・残り ", row.Detail);
            shell.OpenLookupSettingsCommand.Execute(null);
            Assert.True(shell.IsSettingsPage);
        }
        Assert.False(shell.ShowsActivityPanel);
        shell.BeginActivity("架空の展開");
        Assert.False(shell.CleanupBlocker()!.Value.IsShort);
    }

    /// <summary>行は左の一覧の中に収まり、画面には何も重ねない。左の一覧を閉じている間は、丸い進み具合だけ。</summary>
    [Fact]
    public void Row_StaysInsideTheSidebar() => UiThread.Run(() =>
    {
        var shell = CreateShell();
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1000, 640);
        var row = view.Side.JobsRow;
        Assert.Equal(Visibility.Collapsed, row.Visibility);
        shell.BeginActivity("架空の展開").Percent = 40;
        shell.BeginActivity("架空の知らせ").IsNotice = true;
        foreach (var (collapsed, width) in new[] { (false, 232), (true, 68) })
        {
            shell.IsSidebarCollapsed = collapsed;
            UiThread.Layout(view, 1000, 640);
            var place = new Rect(row.TranslatePoint(default, view), row.RenderSize);
            Assert.Equal(Visibility.Visible, row.Visibility);
            Assert.True(new Rect(0, 0, width, 640).Contains(place), $"{place}");
            Assert.Equal(collapsed ? Visibility.Collapsed : Visibility.Visible, view.Side.NoticeBadge.Visibility);
            Assert.True(row.ActualHeight is > 28 and < 44, $"{row.ActualHeight}");
            if (Environment.GetEnvironmentVariable("MEDIASHELF_DRAW") is { Length: > 0 } folder)
                MediaShelf.App.Diagnostics.SnapshotRenderer.RenderToPng(view, 1000, 640, 1, Path.Combine(folder, $"jobs-row-{collapsed}-{Guid.NewGuid():N}.png"));
        }
        Assert.True(view.Side.JobsRing.StrokeDashArray[0] is > 7.7 and < 7.9); // 円周 19.5 の 40%
        return Task.CompletedTask;
    });

    /// <summary>作業がどれだけ多くても、一覧は窓に入る高さまでで、中を送れる。どの段の作業も、休む・止めるを押せる。</summary>
    [Fact]
    public void List_ScrollsWhenLong() => UiThread.Run(() =>
    {
        var shell = CreateShell();
        for (var i = 0; i < 14; i++)
            shell.BeginActivity($"架空の作業 {i}").Percent = i;
        var view = new ActivityPanel { DataContext = shell };
        UiThread.Layout(view, 520, 620);
        var list = (System.Windows.Controls.ScrollViewer)view.FindName("List");
        Assert.True(list.ScrollableHeight > 0);
        Assert.True(list.ActualHeight <= 480);
        Assert.Equal("動いている 14", shell.ActivitySummary);
        return Task.CompletedTask;
    });
}
