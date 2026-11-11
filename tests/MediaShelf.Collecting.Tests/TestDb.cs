using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
}

sealed class TestDb : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "MediaPickTests", Guid.NewGuid().ToString("N"));
    public FakeClock Clock { get; } = new(new DateTimeOffset(2026, 11, 5, 12, 0, 0, Jst.Offset));
    public Store Store { get; }
    public string Folder => dir;

    public TestDb()
    {
        Directory.CreateDirectory(dir);
        Store = new Store(Path.Combine(dir, "test.db"), Clock);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch (IOException) { }
    }

    public static CandidateInput Candidate(string source, int id, string? title = null, long? views = null) =>
        new() { Source = source, ExternalId = id.ToString(), Title = title ?? $"作品{id}", Views = views };

    public int Count(string source, ReviewFilter filter) =>
        Store.OpenBatch(new ReviewQuery(source, filter, SortKey.Newest, 10_000)).TotalMatching;
}

/// <summary>OS に合わせた絶対パスを作る（Windows は D:\…、Linux などは /d/…）。</summary>
static class P
{
    public static readonly string Root = OperatingSystem.IsWindows() ? @"D:\" : "/d/";

    /// <summary>StopMessage に出るドライブの表記。</summary>
    public static readonly string RootLabel = OperatingSystem.IsWindows() ? "D:" : "/";

    public static string Of(params string[] parts) => Path.Combine([Root, .. parts]);
}
