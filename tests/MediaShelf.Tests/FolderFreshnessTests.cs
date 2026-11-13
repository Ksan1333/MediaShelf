using System.IO;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-13 ユーザー希望「そのフォルダを開いたら ls した結果を最新にするってだけでもできないんだろうか」:
/// 開いたフォルダーの直下の一覧で、走査し直すかを決める。
/// </summary>
public sealed class FolderFreshnessTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "MediaShelf-freshness-" + Guid.NewGuid().ToString("N"));
    private readonly string _folder;
    private readonly string _state;

    public FolderFreshnessTests()
    {
        _folder = Path.Combine(_dir, "library", "架空の作品");
        Directory.CreateDirectory(_folder);
        _state = Path.Combine(_dir, "folder-checks.json");
        Touch("01.mp4", DateTime.UtcNow.AddDays(-3));
        Directory.SetLastWriteTimeUtc(_folder, DateTime.UtcNow.AddDays(-3));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private void Touch(string name, DateTime writeUtc)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, name);
        File.SetLastWriteTimeUtc(path, writeUtc);
    }

    private FolderListing Read() => FolderFreshness.Read(_folder) ?? throw new InvalidOperationException("読めない");

    [Fact]
    public void FirstVisit_NothingNewerThanTheScan_IsFresh()
    {
        var freshness = new FolderFreshness(_state);
        Assert.False(freshness.IsStale("k", Read(), DateTime.UtcNow.AddDays(-1), ["01.mp4"]));
    }

    [Fact]
    public void FirstVisit_NeverScanned_IsStale() =>
        Assert.True(new FolderFreshness(_state).IsStale("k", Read(), null, []));

    [Fact]
    public void FirstVisit_FileAddedAfterTheScan_IsStale()
    {
        Touch("02.mp4", DateTime.UtcNow);
        Assert.True(new FolderFreshness(_state).IsStale("k", Read(), DateTime.UtcNow.AddDays(-1), ["01.mp4"]));
    }

    [Fact]
    public void FirstVisit_WorkDeletedFromDisk_IsStale() =>
        Assert.True(new FolderFreshness(_state).IsStale("k", Read(), DateTime.UtcNow.AddDays(-1), ["01.mp4", "消えた.mp4"]));

    [Fact]
    public void AfterRemembering_OnlyAChangeMakesItStale()
    {
        var freshness = new FolderFreshness(_state);
        freshness.Remember("k", Read());
        // 覚えたあとは、最後の走査より新しくても、一覧が同じなら読み直さない
        Assert.False(freshness.IsStale("k", Read(), null, []));
        // 古い日付のファイルを写してきた（更新日時は前のまま）ときも、一覧が変われば読み直す
        Touch("写した.mp4", DateTime.UtcNow.AddYears(-1));
        Assert.True(freshness.IsStale("k", Read(), null, []));
    }

    [Fact]
    public void RememberedListings_SurviveARestart()
    {
        new FolderFreshness(_state).Remember("k", Read());
        Assert.False(new FolderFreshness(_state).IsStale("k", Read(), null, []));
        File.Delete(Path.Combine(_folder, "01.mp4"));
        Assert.True(new FolderFreshness(_state).IsStale("k", Read(), null, []));
    }

    [Fact]
    public void MissingFolder_CannotBeRead() =>
        Assert.Null(FolderFreshness.Read(Path.Combine(_dir, "ない")));
}
