using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>コレクションの画面（docs/design/features/collections.md）。名前はすべて架空。</summary>
public sealed class CollectionPageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly Dialogs _dialogs = new();
    private DateTime? _now;

    public CollectionPageTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector())) { UtcNow = () => _now ?? DateTime.UtcNow };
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
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(_ => null), _dialogs,
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.SetFeature(Feature.Collections, true);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    private static async Task OpenList(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        shell.SelectedNav = shell.NavItems.First(n => n.IsCollections);
        await shell.CollectionsLoading;
    }

    private static async Task Open(ShellViewModel shell, string name)
    {
        await OpenList(shell);
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single(c => c.Name == name));
        await shell.CollectionsLoading;
    }

    private static List<WorkRow> Rows(ShellViewModel shell) => [.. shell.Items.OfType<WorkRow>()];

    /// <summary>コレクションの一覧も、上の段のボタンで並べ替える（2026-12-23）。手で並べた順のときだけドラッグで動かせる。</summary>
    [Fact]
    public async Task List_SortsFromTheCommonButtons_AndRemembers()
    {
        foreach (var (name, count) in new[] { ("架空のB", 1), ("架空のC", 3), ("架空のA", 2) })
            _library.AddToCollection(_library.CreateCollection(name), [.. Pictures(count).Select(w => w.Id)]);
        var shell = Shell();
        await OpenList(shell);
        string[] Names() => [.. shell.Collections.Select(c => c.Name)];
        var byHand = Names();
        Assert.Equal((true, false, true, true), (shell.CanSortView, shell.CanGroupView, shell.CanLookView, shell.CanDragCollections));

        shell.GalleryPage!.SetSort("name", descending: false);
        await shell.CollectionsLoading;
        Assert.Equal(["架空のA", "架空のB", "架空のC"], Names());
        Assert.False(shell.CanDragCollections);
        shell.GalleryPage!.SetSort("count", descending: true);
        await shell.CollectionsLoading;
        Assert.Equal(["架空のC", "架空のA", "架空のB"], Names());

        var again = Shell();
        await OpenList(again);
        Assert.Equal("並べ替え: 件数（降順）", again.SortViewText);
        again.GalleryPage!.SetSort("hand", descending: true);
        await again.CollectionsLoading;
        Assert.Equal(byHand, again.Collections.Select(c => c.Name));
        Assert.Null(again.GalleryPage!.Descending);

        var width = again.CollectionCardWidth;
        again.SetCardSizeCommand.Execute(CardSize.Large);
        Assert.True(again.CollectionCardWidth > width);
    }

    private List<WorkSummary> Pictures(int count) => [.. _library.ListWorks().Where(w => w.Kind == MediaKind.Image).Take(count)];

    [Fact]
    public async Task AddFromTheMenu_MakesACollection_AndUndoTakesItBack()
    {
        var shell = Shell();
        var row = shell.Works.First();
        _dialogs.Pick = (null, "架空の旅");
        await shell.AddToCollectionCommand.ExecuteAsync(row);
        Assert.Equal(("架空の旅", 1), _library.ListCollections().Select(c => (c.Name, c.Count)).Single());

        await Open(shell, "架空の旅");
        Assert.Equal([row.Work.Id], Rows(shell).Select(r => r.Work.Id));
        Assert.Equal(("架空の旅", true), (shell.CollectionPage!.Name, shell.IsHandCollection));
        Assert.StartsWith("1 件", shell.CollectionPage.Detail);
        Assert.IsType<CollectionHeaderRow>(shell.Rows.First());

        await shell.UndoCommand.ExecuteAsync(null);
        await shell.CollectionsLoading;
        Assert.Empty(_library.ListCollections());
        Assert.True(shell.IsCollectionsPage); // 開いていたものが消えたので、一覧へ
    }

    [Fact]
    public async Task HandOrder_NotesAndRemove_WorkInsideTheCollection()
    {
        var works = Pictures(3);
        var id = _library.CreateCollection("架空の旅");
        _library.AddToCollection(id, [.. works.Select(w => w.Id)]);
        var shell = Shell();
        await Open(shell, "架空の旅");
        shell.SetSortByCommand.Execute(SortBy.Manual);
        shell.SortDescending = false;
        Assert.True(shell.CanArrangeCollection);
        Assert.Equal(works.Select(w => w.Id), Rows(shell).Select(r => r.Work.Id));

        await shell.ArrangeAsync([Rows(shell)[2]], Rows(shell)[0]);
        await shell.CollectionsLoading;
        Assert.Equal([works[2].Id, works[0].Id, works[1].Id], Rows(shell).Select(r => r.Work.Id));

        _dialogs.Text = "1 日目";
        await shell.EditCollectionNoteCommand.ExecuteAsync(Rows(shell)[0]);
        await shell.CollectionsLoading;
        Assert.Equal("1 日目", Rows(shell)[0].CollectionNote);

        await shell.RemoveFromCollectionCommand.ExecuteAsync(Rows(shell)[0]);
        await shell.CollectionsLoading;
        Assert.Equal([works[0].Id, works[1].Id], Rows(shell).Select(r => r.Work.Id));
        await shell.UndoCommand.ExecuteAsync(null);
        await shell.CollectionsLoading;
        Assert.Equal((works[2].Id, "1 日目"), (Rows(shell)[0].Work.Id, Rows(shell)[0].CollectionNote)); // 並びとメモも戻る

        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        Assert.Null(shell.CollectionPage);
        Assert.NotEqual(SortBy.Manual, shell.SortBy); // 「手で並べた順」は、ほかの画面へ持ち出さない
    }

    [Fact]
    public async Task Rule_PicksWorksByItself()
    {
        var works = Pictures(2);
        _library.CreateCollection("星空の作品", new CollectionRule(["星空"], [], []));
        var shell = Shell();
        await Open(shell, "星空の作品");
        Assert.Empty(Rows(shell));
        Assert.Contains("条件に合う作品がありません", shell.CollectionPage!.Empty);

        _library.SetTagsForWorks(works, ["星空"], []);
        shell.Reload();
        await Open(shell, "星空の作品");
        Assert.Equal(works.Select(w => w.Id).Order(), Rows(shell).Select(r => r.Work.Id).Order());
        Assert.False(shell.IsHandCollection);
    }

    /// <summary>一覧を開いている間に作品のタグが変わった（AI・走査・スマホ・ほかの窓）: カードの件数も変わる。</summary>
    [Fact]
    public async Task List_CountsAgain_WhenWorksChange()
    {
        var works = Pictures(2);
        _library.CreateCollection("星空の作品", new CollectionRule(["星空"], [], []));
        var shell = Shell();
        await OpenList(shell);
        Assert.Equal(0, shell.Collections.Single().Count);

        _library.SetTagsForWorks(works, ["星空"], []);
        await shell.RefreshWorksAsync(works.Select(w => w.Id).ToHashSet());
        await shell.CollectionsLoading;

        Assert.Equal(2, shell.Collections.Single().Count);
    }

    [Fact]
    public async Task Lock_HidesWorksEverywhere_UntilThePin_AndClosesWhenAway()
    {
        var secret = Pictures(1).Single();
        var id = _library.CreateCollection("架空の書類");
        _library.AddToCollection(id, [secret.Id]);
        var shell = Shell();
        Assert.Contains(shell.Works, w => w.Work.Id == secret.Id);
        await OpenList(shell);
        _dialogs.Pin = "1234";
        await shell.LockCollectionCommand.ExecuteAsync(id);
        await shell.CollectionsLoading;
        Assert.Equal((ShellViewModel.LockedName, true), shell.Collections.Select(c => (c.Name, c.IsLocked)).Single());
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        TestShell.ShowAllMedia(shell);
        Assert.NotEmpty(shell.Works);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == secret.Id);

        _dialogs.Pin = "9999";
        await OpenList(shell);
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        Assert.Equal((false, "PIN が違います"), (shell.IsCollectionView, _dialogs.PinError));

        _dialogs.Pin = "1234";
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        await shell.CollectionsLoading;
        Assert.True(shell is { IsCollectionView: true, HasOpenedLock: true });
        Assert.Equal([secret.Id], Rows(shell).Select(r => r.Work.Id));

        shell.CloseLocksWhenAway(TimeSpan.FromMinutes(9));
        Assert.True(shell.HasOpenedLock);
        await shell.CloseLocksCommand.ExecuteAsync(null);
        Assert.False(shell.HasOpenedLock || shell.IsCollectionView);
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        TestShell.ShowAllMedia(shell);
        Assert.NotEmpty(shell.Works);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == secret.Id);
    }

    [Fact]
    public async Task FiveWrongPins_MakeYouWait()
    {
        var id = _library.CreateCollection("架空の書類");
        _library.LockCollection(id, "1234");
        var shell = Shell();
        await OpenList(shell);
        _now = DateTime.UtcNow;
        _dialogs.Pin = "9999";
        for (var i = 0; i < 5; i++)
            await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        _dialogs.Pin = "1234";
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        Assert.Contains("60 秒待って", _dialogs.PinError);
        _now = _now.Value.AddMinutes(1);
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        Assert.True(shell.IsCollectionView);
    }

    [Fact]
    public async Task ForgottenPin_NeedsTheWindowsUser()
    {
        var id = _library.CreateCollection("架空の書類");
        _library.LockCollection(id, "1234");
        var shell = Shell();
        await OpenList(shell);
        _dialogs.Forgot = true;
        _dialogs.UserError = "確かめられませんでした";
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        Assert.True(_library.ListCollections().Single().IsLocked);
        _dialogs.UserError = null;
        await shell.OpenCollectionCardCommand.ExecuteAsync(shell.Collections.Single());
        Assert.False(_library.ListCollections().Single().IsLocked);
    }

    [Theory]
    [InlineData("", true, null, null)]
    [InlineData("2024/7/12 - 2024/7/15", true, "2024-07-12", "2024-07-15")]
    [InlineData("2024/7/12", true, "2024-07-12", "2024-07-12")]
    [InlineData("2024/7/12 -", true, "2024-07-12", null)]
    [InlineData("2024/7/15 - 2024/7/12", false, null, null)]
    [InlineData("きのう", false, null, null)]
    public void Period_IsReadFromText(string text, bool ok, string? from, string? to)
    {
        Assert.Equal(ok, ShellViewModel.TryPeriod(text, out var period));
        if (ok)
            Assert.Equal((from, to), (period.From?.ToString("yyyy-MM-dd"), period.To?.ToString("yyyy-MM-dd")));
    }

    private sealed class Dialogs : IDialogService
    {
        public (string? Id, string Name)? Pick;
        public string? Text, Pin, PinError, UserError;
        public bool Forgot;

        public string? PickFolder(string title) => null;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public (string? Id, string Name)? PickCollection(string heading, IReadOnlyList<(string Id, string Name, string Detail)> choices, Func<string, string?> validate) => Pick;

        public PinAnswer AskPin(PinRequest request)
        {
            if (Forgot)
                return PinAnswer.Forgot;
            PinError = Task.Run(() => request.Submit(Pin!)).GetAwaiter().GetResult();
            return PinError is null ? PinAnswer.Ok : PinAnswer.Cancel;
        }

        public Task<string?> VerifyWindowsUserAsync(string reason) => Task.FromResult(UserError);

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => Text;
    }
}
