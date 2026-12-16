using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16 軽量化: 開いていない画面の部品は作らない。</summary>
[Collection(ViewCollection.Name)]
public sealed class LazyPagesTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Pages_AreBuiltWhenFirstOpened() => UiThread.Run(() =>
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService());
        shell.ShowHome();
        var view = new ShellView { DataContext = shell };
        view.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.DataBind); // アプリは窓を出す前に、結びつけを先に済ませる（TabWindows.BindBeforeShow）
        UiThread.Layout(view, 1200, 800);
        var hosts = new[] { "SettingsHost", "TagsHost", "AuthorsHost", "BackupHost", "DuplicatesHost", "Viewer" }.ToDictionary(n => n, n => (ContentControl)view.FindName(n));
        Assert.All(hosts.Values, h => Assert.False(ShellView.IsBuilt(h)));
        Assert.Null(view.FindPart("SettingsColumn"));

        shell.SelectedNav = shell.NavItems.First(n => n.Label == "設定");
        UiThread.Layout(view, 1200, 800);
        Assert.Equal(["SettingsHost"], hosts.Where(h => ShellView.IsBuilt(h.Value)).Select(h => h.Key));
        Assert.NotNull(view.FindPart("SettingsColumn"));
        return Task.CompletedTask;
    });
}
