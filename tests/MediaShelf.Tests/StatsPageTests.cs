using MediaShelf.App;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>「記録」の画面（docs/design/features/stats.md）。集計そのものは ViewStatsTests。</summary>
[Collection(ViewCollection.Name)]
public sealed class StatsPageTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Local);

    private readonly TempDirectory _temp = new();
    private readonly CatalogDatabase _database;
    private readonly CatalogStore _store;
    private readonly LibraryService _library;

    public StatsPageTests()
    {
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _store = new CatalogStore(_database);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector())) { UtcNow = Now.ToUniversalTime };
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private ShellViewModel Shell(bool on = true)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.SetFeature(Feature.Records, on);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    private static async Task Open(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        shell.SelectedNav = shell.NavItems.First(n => n.IsStats);
        await shell.StatsLoading;
    }

    private WorkSummary Work(string title) => _library.ListWorks().First(w => w.Title.Contains(title, StringComparison.Ordinal));

    private void View(string title, int daysAgo, int minutes, ViewKind kind = ViewKind.Read, bool finished = false) =>
        _store.AddViewEvent(new(Work(title).Id, Now.AddDays(-daysAgo).ToUniversalTime(), minutes * 60, kind, Finished: finished));

    [Fact]
    public async Task Numbers_AreComparedWithTheSamePartOfTheSpanBefore()
    {
        View("架空のまんが 第1巻", 0, 90, finished: true);
        View("架空のまんが 第2巻", 20, 30, finished: true); // 11月30日: 先月の同じ日（20 日）より後なので、比べる相手に入らない
        View("架空のまんが 第2巻", 35, 60, finished: true); // 11月15日
        View("架空のゲーム", 1, 45, ViewKind.Play);
        var shell = Shell();
        await Open(shell);
        Assert.Equal("2026年12月1日 ～ 12月20日", shell.Stats!.RangeText);
        Assert.Equal(["1 時間 30 分", "1 巻", "0 本", "45 分"], shell.Stats.Cards.Select(c => c.Value));
        Assert.Equal("先月の同じ日までより ＋30 分", shell.Stats.Cards[0].Diff);
        Assert.Equal("先月の同じ日までより ±0", shell.Stats.Cards[1].Diff);
        Assert.True(shell.Stats.Cards[0].IsUp);

        await shell.ChooseStatsSpan(shell.StatsSpans[2]);
        Assert.Equal("3 巻", shell.Stats.Cards[1].Value);
        Assert.Equal("", shell.Stats.Cards[0].Diff); // 去年の記録はない
        await shell.ChooseStatsSpan(shell.StatsSpans[3]);
        Assert.StartsWith("2026年11月15日", shell.Stats.RangeText);
    }

    [Theory]
    [InlineData("2026-03-31", "2026-02-01", "2026-03-01")]
    [InlineData("2026-12-20", "2026-11-01", "2026-11-21")]
    public void Month_IsComparedUpToTheSameDay(string today, string from, string to) =>
        Assert.Equal((DateOnly.Parse(from), DateOnly.Parse(to)), ShellViewModel.StatsRange(StatsSpan.Month, DateOnly.Parse(today), default).Before);

    [Fact]
    public async Task Day_ShowsTheWorks_AndTopRowsLeadToTheWork()
    {
        View("架空のまんが 第1巻", 3, 10);
        View("夜明けの記録", 3, 50, ViewKind.Watch);
        var shell = Shell();
        await Open(shell);
        var day = DateOnly.FromDateTime(Now).AddDays(-3);
        await shell.OpenStatsDayAsync(day);
        Assert.Equal("2026年12月17日（木）に開いた作品　2", shell.StatsDayText);
        Assert.Equal(2, shell.StatsDayWorks.Count);
        await shell.OpenStatsDayAsync(day);
        Assert.False(shell.HasStatsDay);

        Assert.Equal(Work("夜明けの記録").Id, shell.StatsTopRows[0].Work!.Id);
        Assert.Equal((1.0, 0.2), (shell.StatsTopRows[0].Share, shell.StatsTopRows[1].Share));
        shell.ChooseStatsTop(shell.StatsTops[2]);
        await shell.OpenStatsTopAsync(shell.StatsTopRows[0]);
        Assert.Equal(shell.SelectedNav.Label, shell.StatsTopRows.Count == 0 ? "" : shell.StatsTopRows[0].Name);
    }

    [Fact]
    public async Task LockedWorks_AreNowhere_AndHiddenRatingsAreNotNamed()
    {
        View("架空のまんが 第1巻", 1, 30);
        View("夜明けの記録", 1, 30, ViewKind.Watch);
        _library.SetWorkAgeRating(Work("夜明けの記録"), AgeRating.R18);
        var locked = _store.CreateCollection("ひみつ");
        _store.AddToCollection(locked, [Work("架空のまんが 第1巻").Id]);
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE collections SET lock_hash = x'00';";
            command.ExecuteNonQuery();
        }
        var shell = Shell();
        shell.ShowR18 = false;
        await Open(shell);
        Assert.Equal("30 分", shell.Stats!.Cards[0].Value);
        Assert.Empty(shell.StatsTopRows);
        await shell.OpenStatsDayAsync(DateOnly.FromDateTime(Now).AddDays(-1));
        Assert.Empty(shell.StatsDayWorks);
    }

    [Fact]
    public async Task Empty_SaysSo_AndThePageGoesAwayWithTheFeature()
    {
        var shell = Shell();
        await Open(shell);
        Assert.False(shell.HasStats);
        Assert.StartsWith("まだ記録がありません", shell.StatsMessage);
        Assert.True(shell.CanShowPage(ShellViewModel.StatsLabel));
        Assert.False(Shell(on: false).CanShowPage(ShellViewModel.StatsLabel));
    }

    [Fact]
    public void DayGrid_FindsTheDayUnderThePointer() => UiThread.Run(() =>
    {
        var today = new DateOnly(2026, 12, 20); // 日曜
        var grid = new DayGrid { Data = new("", [], new Dictionary<DateOnly, long> { [today] = 100, [today.AddDays(-1)] = 10, [today.AddDays(-2)] = 1 }, today, new long[24], new Dictionary<StatsTop, IReadOnlyList<StatsTopRow>>(), null) };
        grid.Measure(new(530, 400));
        grid.Arrange(new(0, 0, 530, grid.DesiredSize.Height));
        Assert.Equal(new DateOnly(2025, 12, 15), grid.DayAt(new(1, 21))); // 左上は 53 週前の月曜
        Assert.Equal(today, grid.DayAt(new(529, 20 + 69)));
        Assert.Null(grid.DayAt(new(1, 5)));
        Assert.Equal((-1, 1, 2, 3), (grid.LevelOf(0), grid.LevelOf(1), grid.LevelOf(10), grid.LevelOf(100)));
        return Task.CompletedTask;
    });
}
