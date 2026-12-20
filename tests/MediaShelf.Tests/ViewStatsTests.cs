using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Tests;

/// <summary>記録の集計。名前はすべて架空。</summary>
public sealed class ViewStatsTests : IDisposable
{
    private static readonly HashSet<string> None = [];
    private static readonly DateOnly Day = new(2026, 5, 10);
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly string _picture, _video, _book;

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public ViewStatsTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new(database);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var shelf = Directory.CreateDirectory(_temp.Combine("E", "棚")).FullName;
        foreach (var name in new[] { "a.png", "b.mp4", "c.pdf" })
            File.WriteAllText(Path.Combine(shelf, name), name);
        var library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(shelf);
        library.ScanRoot(library.GetRoots().Single());
        string Id(string name) => library.ListWorks().Single(w => w.SourcePath.EndsWith(name, StringComparison.Ordinal)).Id;
        (_picture, _video, _book) = (Id("a.png"), Id("b.mp4"), Id("c.pdf"));
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>その土地の時刻で記録する。</summary>
    private void Add(string work, DateOnly day, int hour, int seconds, ViewKind kind, bool finished = false) =>
        _store.AddViewEvent(new(work, DateTime.SpecifyKind(day.ToDateTime(new(hour, 0)), DateTimeKind.Local).ToUniversalTime(), seconds, kind, Finished: finished));

    [Fact]
    public void Totals_CountFinishedBooks_AndDistinctVideos_AndKeepPlayingApart()
    {
        Add(_book, Day, 9, 100, ViewKind.Read);
        Add(_book, Day, 10, 200, ViewKind.Read, finished: true);
        Add(_video, Day, 11, 300, ViewKind.Watch);
        Add(_video, Day, 12, 300, ViewKind.Watch);
        Add(_picture, Day, 13, 10, ViewKind.Watch); // 画像は、動画の本数に入れない
        Add(_video, Day, 14, 5000, ViewKind.Play);
        Assert.Equal(new(910, 1, 1, 5000), _store.GetViewTotals(Day, Day.AddDays(1), None));
        Assert.Equal(new(0, 0, 0, 0), _store.GetViewTotals(Day.AddDays(1), Day.AddDays(2), None));
    }

    [Fact]
    public void Stats_UseTheLocalDayAndHour_AndLeaveOutLockedWorks()
    {
        Add(_book, Day, 0, 60, ViewKind.Read);
        Add(_video, Day, 23, 120, ViewKind.Watch);
        Add(_book, Day.AddDays(1), 0, 7, ViewKind.Read);
        var stats = _store.GetViewStats(Day, Day.AddDays(1), None);
        Assert.Equal(180, Assert.Single(stats.Days, d => d.Key == Day).Value);
        Assert.Equal((60, 120), (stats.Hours[0], stats.Hours[23]));
        Assert.Equal([(_video, 120L), (_book, 60L)], stats.Works);
        Assert.Equal([_book, _video], _store.GetWorksViewedOn(Day, None));
        Assert.Equal(Day, _store.GetFirstViewDay());

        var locked = _store.GetViewStats(Day, Day.AddDays(2), new HashSet<string> { _video });
        Assert.Equal((67L, 0), (locked.Totals.Seconds, locked.Totals.Videos));
        Assert.Equal([_book], locked.Works.Select(w => w.WorkId));
        Assert.Equal([_book], _store.GetWorksViewedOn(Day, new HashSet<string> { _video }));
    }

    [Fact]
    public void OneYear_IsCountedQuickly()
    {
        using (var connection = new SqliteConnection($"Data Source={_temp.Combine("data", "library.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 49999)
                INSERT INTO view_events (work_id, started_at, seconds, kind, finished)
                SELECT CASE i % 2 WHEN 0 THEN $a ELSE $b END, strftime('%Y-%m-%dT%H:%M:%S.000Z', '2026-01-02', (i * 10) || ' minutes'), 60, CASE i % 2 WHEN 0 THEN 'Read' ELSE 'Watch' END, 1 FROM n;
                """;
            command.Parameters.AddWithValue("$a", _book);
            command.Parameters.AddWithValue("$b", _video);
            command.ExecuteNonQuery();
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var stats = _store.GetViewStats(new(2026, 1, 1), new(2027, 2, 1), None);
        Assert.Equal(50_000 * 60, stats.Totals.Seconds);
        _output.WriteLine($"1 年 5 万行: {watch.ElapsedMilliseconds} ms");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.ElapsedMilliseconds} ms"); // 目安は 0.3 秒（混んだ PC でも落ちないように広く取る）
    }
}
