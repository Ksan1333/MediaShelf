using MediaShelf.App;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>おすすめ（docs/design/features/recommend.md）。</summary>
public sealed class RecommendTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogDatabase _database;
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private int _days = 100; // 走査した日から 100 日あと

    public RecommendTests()
    {
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _store = new CatalogStore(_database);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector())) { UtcNow = () => DateTime.UtcNow.AddDays(_days) };
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.SetFeature(Feature.Recommend, true);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    private static async Task Open(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        shell.SelectedNav = shell.NavItems.First(n => n.IsRecommend);
        await shell.RecommendLoading;
    }

    private WorkSummary Work(string title) => _library.ListWorks().First(w => w.Title.Contains(title, StringComparison.Ordinal));

    private static List<string> Ids(ShellViewModel shell, string shelf) =>
        [.. (shell.Recommendations.FirstOrDefault(r => r.Key == shelf)?.Tiles ?? []).Select(t => t.Row!.Work.Id)];

    /// <summary>その作品が出ている段。</summary>
    private static List<string> ShelvesOf(ShellViewModel shell, WorkSummary work) =>
        [.. shell.Recommendations.Where(r => r.Tiles.Any(t => t.Row!.Work.Id == work.Id)).Select(r => r.Key)];

    private static HashSet<string> AllIds(ShellViewModel shell) => [.. shell.Recommendations.SelectMany(r => r.Tiles).Select(t => t.Row!.Work.Id)];

    [Fact]
    public async Task Continue_ShowsUnfinishedWorks_NewestFirst_WithThePlace()
    {
        _library.SaveProgress(Work("架空のまんが 第1巻"), 1, null); // 3 ページの 2 ページ目
        _library.SaveProgress(Work("架空のまんが 第2巻"), 1, null); // 2 ページの最後
        _library.SaveProgress(Work("夜明けの記録"), 0, 95_000);
        _library.SaveProgress(Work("架空の品番作品"), 0, 0); // 開いただけ
        var shell = Shell();
        await Open(shell);

        var row = shell.Recommendations.Single(r => r.Key == ShellViewModel.ContinueShelf);
        Assert.Equal([Work("夜明けの記録").Id, Work("架空のまんが 第1巻").Id], row.Tiles.Select(t => t.Row!.Work.Id));
        Assert.Equal(["1:35", "2 / 3"], row.Tiles.Select(t => t.Badge));
    }

    [Fact]
    public async Task Rarely_NeedsFavoriteOrFourStars_AndNinetyDays_AndStaysTheSameAllDay()
    {
        _library.SetFavorite([Work("架空のまんが 第1巻"), Work("架空のまんが 第2巻"), Work("夜明けの記録")], true);
        _library.SetRating([Work("架空の画集")], 4);
        _library.SetRating([Work("架空の品番作品")], 3);
        var shell = Shell();
        await Open(shell);
        var first = Ids(shell, LibraryService.RarelyShelf);
        Assert.Equal(3, first.Count); // 同じシリーズの巻は 1 つだけ
        Assert.DoesNotContain(Work("架空の品番作品").Id, first);

        _library.SetFavorite([Work("架空のゲーム")], true); // その日のうちは、足しても並びは同じ
        shell.Reload();
        await Open(shell);
        Assert.Equal(first, Ids(shell, LibraryService.RarelyShelf));

        _days++;
        await Open(shell);
        Assert.Contains(Work("架空のゲーム").Id, Ids(shell, LibraryService.RarelyShelf));

        _days = 30; // まだ 90 日たっていない
        await Open(shell);
        Assert.Empty(Ids(shell, LibraryService.RarelyShelf));
    }

    [Fact]
    public async Task Similar_ComesFromRecentlyOpenedWorks()
    {
        Assert.Null(_library.SetTagsForWorks([Work("夜明けの記録"), Work("架空の旅行記")], ["星空"], []));
        _library.SaveProgress(Work("夜明けの記録"), 0, 95_000);
        var shell = Shell();
        await Open(shell);
        Assert.Equal([Work("架空の旅行記").Id], Ids(shell, LibraryService.SimilarShelf));
    }

    [Fact]
    public async Task LockedCollections_NeverAppear()
    {
        var (byHand, byRule, open) = (Work("架空のまんが 第1巻"), Work("夜明けの記録"), Work("架空の画集"));
        Assert.Null(_library.SetTagsForWorks([byHand, byRule, open], ["星空"], []));
        Assert.Null(_library.SetTagsForWorks([Work("夜明けの記録")], ["星空", "ひみつ"], []));
        _library.SetFavorite([byHand, byRule, open], true);
        foreach (var work in new[] { byHand, byRule, open })
            _library.SaveProgress(work, 1, 95_000);
        var hand = _store.CreateCollection("手で入れた");
        _store.AddToCollection(hand, [byHand.Id]);
        var rule = _store.CreateCollection("条件で作った", new CollectionRule(["ひみつ"], [], []));

        var shell = Shell();
        await Open(shell);
        Assert.Superset(new HashSet<string> { byHand.Id, byRule.Id, open.Id }, AllIds(shell)); // 鍵がなければ出る

        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"UPDATE collections SET lock_hash = x'00' WHERE id IN ('{hand}', '{rule}');";
            Assert.Equal(2, command.ExecuteNonQuery());
        }
        await Open(shell); // その日の並びを決めたあとに鍵をかけても、出ない
        Assert.DoesNotContain(byHand.Id, AllIds(shell));
        Assert.DoesNotContain(byRule.Id, AllIds(shell));
        Assert.Contains(open.Id, AllIds(shell));

        _days++;
        await Open(shell); // 次の日に選び直しても、出ない
        Assert.DoesNotContain(byHand.Id, AllIds(shell));
        Assert.DoesNotContain(byRule.Id, AllIds(shell));
    }

    [Fact]
    public async Task Hide_RemovesFromEveryShelf_AndCanBeUndone()
    {
        var work = Work("架空のまんが 第1巻");
        _library.SetFavorite([work], true);
        _library.SaveProgress(work, 1, null);
        var shell = Shell();
        await Open(shell);
        Assert.Equal([ShellViewModel.ContinueShelf, LibraryService.RarelyShelf], ShelvesOf(shell, work));

        await shell.HideRecommendedCommand.ExecuteAsync(shell.Recommendations[0].Tiles[0]);
        await shell.RecommendLoading;
        Assert.Empty(ShelvesOf(shell, work));
        Assert.Contains("作品 1", shell.RecommendHiddenText);

        await shell.UndoCommand.ExecuteAsync(null);
        await shell.RecommendLoading;
        Assert.Equal(2, ShelvesOf(shell, work).Count);
        Assert.False(shell.HasRecommendHidden);
    }

    [Fact]
    public async Task HideShelf_IsRemembered_UntilShowAll()
    {
        _library.SaveProgress(Work("架空のまんが 第1巻"), 1, null);
        var shell = Shell();
        await Open(shell);
        shell.HideRecommendShelfCommand.Execute(shell.Recommendations[0]);
        await shell.RecommendLoading;
        Assert.DoesNotContain(shell.Recommendations, r => r.Key == ShellViewModel.ContinueShelf);

        var again = Shell();
        await Open(again);
        Assert.DoesNotContain(again.Recommendations, r => r.Key == ShellViewModel.ContinueShelf);
        Assert.Contains("「続きを読む・見る」の段", again.RecommendHiddenText);
        await again.ShowAllRecommendedCommand.ExecuteAsync(null);
        await again.RecommendLoading;
        Assert.Contains(again.Recommendations, r => r.Key == ShellViewModel.ContinueShelf);
    }

    [Fact]
    public async Task AgeFilter_AppliesToEveryShelf()
    {
        var work = Work("架空のまんが 第1巻");
        _library.SetWorkAgeRating(work, AgeRating.R18);
        _library.SetFavorite([work], true);
        _library.SaveProgress(work, 1, null);
        var shell = Shell();
        shell.ShowR18 = false;
        await Open(shell);
        Assert.Empty(ShelvesOf(shell, work));
        shell.ShowR18 = true;
        await Open(shell);
        Assert.Equal(2, ShelvesOf(shell, work).Count);
    }

    [Fact]
    public async Task NewVolumes_UseTheLastOwnedVolumeAsThePicture()
    {
        var shell = Shell();
        shell.ShowNewVolumes([new NewVolume(MediaShelf.Collecting.NewReleases.FoldTitle("架空のまんが"), "架空のまんが", 3, "2026-12-11", "https://example.com/3", 2, 1)]);
        await Open(shell);
        var tile = Assert.Single(shell.Recommendations.Single(r => r.Key == ShellViewModel.NewVolumesShelf).Tiles);
        Assert.Equal(("架空のまんが 3 巻", "3 巻", false), (tile.Name, tile.Badge, tile.IsWork));
        Assert.Equal(Work("架空のまんが 第2巻").Id, tile.Row!.Work.Id);
    }

    [Fact]
    public void Similar_MixesTheSeeds_AndLeavesImagesToImages()
    {
        var now = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var sample = Work("夜明けの記録");
        WorkSummary Make(string id, MediaKind kind, params string[] tags) => sample with { Id = id, Title = id, Kind = kind, Tags = tags, Facts = [], CreatedAt = now.AddYears(-1) };
        var works = new[]
        {
            Make("a", MediaKind.Manga, "海"), Make("b", MediaKind.Video, "山"), Make("a1", MediaKind.Manga, "海"), Make("a2", MediaKind.Manga, "海", "空"),
            Make("b1", MediaKind.Video, "山"), Make("絵", MediaKind.Image, "海"), Make("c", MediaKind.Manga, "川"),
        }.ToDictionary(w => w.Id);
        var opened = new[] { new OpenedWork("a", 1, null, now), new OpenedWork("b", 0, 9000, now.AddDays(-1)) }.ToDictionary(o => o.WorkId);
        Assert.Equal(["a1", "b1", "a2"], Recommender.Similar(works, opened, w => w.Id, now));
    }
}
