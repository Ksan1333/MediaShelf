using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16: お手入れ（バックアップ・重複・掃除を 1 つにまとめた画面）。</summary>
[Collection(ViewCollection.Name)]
public sealed class CareTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public CareTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell()
    {
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare);
        return shell;
    }

    /// <summary>カードは 3 枚。押すと細かい画面に入り、上へで戻る。左の一覧では「お手入れ」が選ばれたまま。</summary>
    [Fact]
    public void Cards_OpenTheDetailPages_AndUpComesBack()
    {
        var shell = Shell();
        Assert.Equal(["バックアップ", "重複", "掃除"], shell.CareCards.Select(c => c.Page));
        Assert.False(shell.CanPageUp);
        foreach (var card in shell.CareCards)
        {
            shell.OpenCareCommand.Execute(card);
            Assert.Equal(card.Page, shell.SelectedNav.Label);
            Assert.Equal("お手入れ", shell.SidebarNav?.Label);
            Assert.False(shell.HasPageTabs);
            Assert.False(shell.IsPlaceholderPage);
            Assert.True(shell.CanPageUp);
            shell.PageUpCommand.Execute(null);
            Assert.True(shell.IsCarePage);
        }
    }

    /// <summary>まだ何もしていないときの文と、決めることが残っているときのボタン（細かい画面へ）。</summary>
    [Fact]
    public async Task EmptyState_SaysSo_AndButtonsLeadToTheSetup()
    {
        var shell = Shell();
        shell.LoadBackups();
        Assert.Equal(["まだ決めていません", "まだ探していません", "まだ調べていません"], shell.CareCards.Select(c => c.State));
        Assert.All(shell.CareCards, c => Assert.False(c.NeedsAttention));
        await shell.RunCareCommand.ExecuteAsync(shell.CareCards[0]);
        Assert.True(shell.IsBackupPage);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare);
        await shell.RunCareCommand.ExecuteAsync(shell.CareCards[1]); // 探すフォルダーがない
        Assert.True(shell.IsDuplicatesPage);
    }

    /// <summary>重複を探すと、空けられる大きさがカードに出て、次に起動しても残る。</summary>
    [Fact]
    public async Task Duplicates_AreRememberedOnTheCard()
    {
        var folder = _temp.Combine("棚");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.bin", "b.bin", "c.bin" })
            File.WriteAllBytes(Path.Combine(folder, name), new byte[2048]);
        var shell = Shell();
        shell.AddDuplicateFolderPath(folder);
        await shell.RunCareCommand.ExecuteAsync(shell.CareCards[1]);
        Assert.True(shell.IsCarePage); // その場で探す
        Assert.Equal(("約 4.0 KB 空けられます", "見る", false), (shell.CareCards[1].State, shell.CareCards[1].Action, shell.CareCards[1].IsBusy));

        var again = Shell();
        Assert.Equal(("約 4.0 KB 空けられます", "探す"), (again.CareCards[1].State, again.CareCards[1].Action));
        again.RefreshCare(DateTime.UtcNow.AddDays(9).AddMinutes(1));
        Assert.Equal("9 日前に探した・1 組", again.CareCards[1].Detail);
    }

    /// <summary>画面: カード 3 枚が横に並び、知らせは出すものがなければ出ない。掃除の中身もここで出る。</summary>
    [Fact]
    public void View_ShowsThreeCards() => UiThread.Run(() =>
    {
        var shell = Shell();
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var page = Assert.IsType<CarePage>(((ContentControl)view.FindName("CareHost")).Content);
        var cards = (ItemsControl)page.FindName("Cards");
        var places = cards.Items.Cast<object>().Select(i => (FrameworkElement)cards.ItemContainerGenerator.ContainerFromItem(i)).Select(c => c.TranslatePoint(default, page)).ToList();
        Assert.Equal(3, places.Select(p => p.X).Distinct().Count());
        Assert.Single(places.Select(p => p.Y).Distinct());
        Assert.Equal(Visibility.Collapsed, ((Button)page.FindName("InterruptedAlert")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((Button)page.FindName("ProblemAlert")).Visibility);

        shell.OpenCareCommand.Execute(shell.CareCards[2]);
        UiThread.Layout(view, 1280, 800);
        Assert.True(((ScrollViewer)page.FindName("CleanupScroll")).ActualHeight > 100);
        return Task.CompletedTask;
    });
}
