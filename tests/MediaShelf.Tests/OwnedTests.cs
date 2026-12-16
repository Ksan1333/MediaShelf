using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16: 新しいタブの窓に作品の番号・URL を貼ると、持っているか分かる。</summary>
[Collection(ViewCollection.Name)]
public sealed class OwnedTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("rj01234567", "dlsite", "RJ01234567")]
    [InlineData("RJ123456", "dlsite", "RJ123456")]
    [InlineData("https://www.pixiv.net/artworks/123456789", "pixiv", "123456789")]
    [InlineData("https://x.com/kakuu/status/1234567890123456789", "x", "1234567890123456789")]
    [InlineData("RJ1234", null, null)]
    [InlineData("架空の言葉", null, null)]
    [InlineData("https://example.com/", null, null)]
    public void Codes_AreRecognized(string text, string? source, string? id)
    {
        var code = ShellViewModel.WorkCodeOf(text);
        Assert.Equal((source, id), (code?.Source, code?.Id));
    }

    private static WorkSummary Work(string path) =>
        new(path, "r", path, WorkUnit.File, MediaKind.Image, Path.GetFileName(path), AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UnixEpoch);

    /// <summary>番号が名前に入っているものと、保存した記録の場所にあるものを出す。長い番号の一部・短い番号の名前は当てない。</summary>
    [Fact]
    public void Owned_MatchesByNameOrSavedPlace()
    {
        WorkSummary[] works = [Work(@"絵\123456789_p0.png"), Work(@"絵\9123456789_p0.png"), Work(@"絵\1234567890.png"), Work(@"棚\架空の本.zip"), Work(@"棚\別の本.zip"), Work(@"絵\12345.png")];
        var roots = new[] { new RootStatus(new RootRecord("r", "v", "", "架空の棚", null, null), RootState.Online, @"E:\架空") };
        Assert.Equal([@"絵\123456789_p0.png"], ShellViewModel.OwnedWorks(works, roots, "123456789", []).Select(w => w.SourcePath));
        Assert.Equal([@"棚\架空の本.zip"], ShellViewModel.OwnedWorks(works, roots, "12345", [@"E:\架空\棚\架空の本.zip", @"D:\よそ\別の本.zip"]).Select(w => w.SourcePath));
    }

    /// <summary>持っていなければ、ページを開く行だけ（押すまでサイトは開かない）。</summary>
    [Fact]
    public void Palette_SaysNotOwned_AndOpensThePageOnlyWhenChosen() => UiThread.Run(async () =>
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService());
        var opened = new List<string>();
        shell.SitePageRequested += opened.Add;
        shell.ShowPalette("RJ01234567", inPlace: false);
        await shell.PaletteLoading;
        var row = Assert.Single(shell.PaletteRows);
        Assert.Equal("まだ持っていません", row.Hint);
        Assert.Empty(opened);
        shell.RunPalette(other: false);
        Assert.Equal(MediaShelf.Collecting.Sources.CanonicalUrl("dlsite", "RJ01234567"), Assert.Single(opened));
    });
}
