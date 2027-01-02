using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16: お手入れ（バックアップ・重複・掃除を 1 つにまとめた画面）。</summary>
[Collection(ViewCollection.Name)]
public sealed class CareTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public CareTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _volumes.Set("vol", _temp.Combine(""));
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin(), new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(IDialogService? dialogs = null)
    {
        var shell = new ShellViewModel(_library, new ShellFileOpener(_ => null), dialogs ?? new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));
        shell.SetFeature(MediaShelf.Core.Features.Feature.Watch, true); // 新しく入れた人は切
        shell.SetFeature(MediaShelf.Core.Features.Feature.Phone, true);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare);
        return shell;
    }

    /// <summary>カードは 5 枚（スマホから見るは 2027-01-02 にツールから移した）。押すと細かい画面に入り、上へで戻る。左の一覧では「お手入れ」が選ばれたまま。</summary>
    [Fact]
    public void Cards_OpenTheDetailPages_AndUpComesBack()
    {
        var shell = Shell();
        Assert.Equal(["バックアップ", "重複", "掃除", "ファイルの見張り", "スマホから見る"], shell.CareCards.Select(c => c.Page));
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

    /// <summary>フォルダーを選ぶ窓の代わり（選ぶものを順に返す）。確認の窓は、出した明細を覚えて「やめる」。</summary>
    private sealed class Dialogs(params string[] picks) : IDialogService
    {
        private readonly Queue<string> _picks = new(picks);

        public bool ConfirmResult { get; init; }

        public List<string> Asked { get; } = [];

        public IReadOnlyList<string> Confirmed { get; private set; } = [];

        public string? PickFolder(string title)
        {
            Asked.Add(title);
            return _picks.TryDequeue(out var path) ? path : null;
        }

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed = details;
            return ConfirmResult;
        }
    }

    private string Folder(string name, params string[] files)
    {
        var folder = Directory.CreateDirectory(_temp.Combine(name)).FullName;
        foreach (var file in files)
            File.WriteAllBytes(Path.Combine(folder, file), new byte[2048]);
        return folder;
    }

    /// <summary>重複: カードでフォルダーを足し、チェックを外したフォルダーは探さない。外しても一覧に残り、次に起動しても同じ。</summary>
    [Fact]
    public async Task DuplicateFolders_ArePickedOnTheCard()
    {
        var a = Folder("架空A", "1.bin", "2.bin");
        var b = Folder("架空B", "1.bin");
        var inner = Folder(@"架空A\中", "1.bin");
        var shell = Shell(new Dialogs(a, b, inner));
        var card = shell.CareCards[1];
        Assert.Equal((false, "フォルダーを選ぶ…"), (card.HasFolders, card.Action));
        await shell.RunCareCommand.ExecuteAsync(card); // 1 つもなければ、ボタンがそのまま選ぶ窓になる
        await shell.AddCareFolderCommand.ExecuteAsync(card);
        await shell.AddCareFolderCommand.ExecuteAsync(card);
        Assert.Equal(["架空A", "架空B", "中"], card.Folders.Select(f => f.Text));
        Assert.True(shell.IsCarePage);

        card.Folders[1].IsOn = false;
        card.Folders[2].IsOn = false;
        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.Equal("見る", card.Action);
        Assert.Equal(["1.bin", "2.bin"], shell.DuplicateGroups.Single().Files.Select(f => Path.GetRelativePath(a, f.File.FullPath)).Order()); // 中のフォルダーも、外せば探さない
        card.Folders[1].IsOn = true;
        Assert.Equal("探す", card.Action); // 範囲を変えたら探し直す
        Assert.True(shell.HasDuplicateResult); // 前の結果は残る

        var again = Shell().CareCards[1];
        Assert.Equal([true, true, false], again.Folders.Select(f => f.IsOn));
        foreach (var folder in again.Folders.ToList())
            again.Folders.Single(f => f.Key == folder.Key).IsOn = false;
        Assert.All(again.Folders, f => Assert.False(f.IsOn));
    }

    /// <summary>バックアップ: カードでチェックを付けた組だけを比べる。</summary>
    [Fact]
    public async Task Backup_RunsOnlyTheChosenPairs()
    {
        var (a, b) = (Folder("架空A", "a.bin"), Folder("架空B", "b.bin"));
        var (toA, toB) = (Folder("写しA"), Folder("写しB"));
        var dialogs = new Dialogs(a, toA, b, toB) { ConfirmResult = true };
        var shell = Shell(dialogs);
        shell.LoadBackups();
        var card = shell.CareCards[0];
        Assert.Equal("フォルダーを選ぶ…", card.Action);
        await shell.RunCareCommand.ExecuteAsync(card);
        await shell.AddCareFolderCommand.ExecuteAsync(card);
        Assert.Equal((2, "すべてバックアップ…"), (card.Folders.Count, card.Action));

        card.Folders.Single(f => f.Text.StartsWith("架空B", StringComparison.Ordinal)).IsOn = false;
        Assert.Equal("選んだ 1 組をバックアップ…", card.Action);
        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.True(File.Exists(Path.Combine(toA, "a.bin")));
        Assert.Empty(Directory.GetFiles(toB));

        card.Folders.Single(f => f.IsOn).IsOn = false;
        await shell.RunCareCommand.ExecuteAsync(card);
        Assert.Equal("バックアップするフォルダーにチェックを入れてください", shell.StatusText);
    }

    /// <summary>タブの場所は、設定のボタンでも右クリックでも切り替えられ、次に起動しても同じ。</summary>
    [Fact]
    public void TabPlace_CanBeChosen()
    {
        var shell = Shell();
        Assert.Equal((true, "タブをサイドバーに並べる"), (shell.ShowTopTabs && shell.TabsOnTop, shell.TabPlaceText));
        shell.SetTabPlaceCommand.Execute("side");
        Assert.True(shell.ShowSideTabs);
        var again = Shell();
        Assert.True(again.ShowSideTabs);
        again.ToggleTabPlaceCommand.Execute(null);
        Assert.True(again.ShowTopTabs);
    }

    /// <summary>まだ何もしていないときの文と、決めることが残っているときのボタン（その場でフォルダーを選ぶ）。</summary>
    [Fact]
    public async Task EmptyState_SaysSo_AndButtonsPickFolders()
    {
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        shell.LoadBackups();
        Assert.Equal(["まだ決めていません", "まだ探していません", "まだ調べていません", "まだ調べていません", "止まっています"], shell.CareCards.Select(c => c.State));
        Assert.All(shell.CareCards, c => Assert.False(c.NeedsAttention));
        await shell.RunCareCommand.ExecuteAsync(shell.CareCards[0]);
        await shell.RunCareCommand.ExecuteAsync(shell.CareCards[1]); // 探すフォルダーがない
        Assert.Equal(2, dialogs.Asked.Count); // 何も選ばなければ、そのまま
        Assert.True(shell.IsCarePage);
        Assert.All(shell.CareCards, c => Assert.Empty(c.Folders));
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

    /// <summary>画面: カードが横に 3 枚ずつ並び、知らせは出すものがなければ出ない。掃除の中身もここで出る。</summary>
    [Fact]
    public void View_ShowsCardsInRowsOfThree() => UiThread.Run(() =>
    {
        var shell = Shell();
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var page = Assert.IsType<CarePage>(((ContentControl)view.FindName("CareHost")).Content);
        var cards = (ItemsControl)page.FindName("Cards");
        var places = cards.Items.Cast<object>().Select(i => (FrameworkElement)cards.ItemContainerGenerator.ContainerFromItem(i)).Select(c => c.TranslatePoint(default, page)).ToList();
        Assert.Equal(3, places.Select(p => p.X).Distinct().Count());
        Assert.Single(places.Take(3).Select(p => p.Y).Distinct());
        Assert.True(places[3].Y > places[0].Y);
        Assert.Equal(Visibility.Collapsed, ((Button)page.FindName("InterruptedAlert")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((Button)page.FindName("ProblemAlert")).Visibility);

        shell.OpenCareCommand.Execute(shell.CareCards[2]);
        UiThread.Layout(view, 1280, 800);
        Assert.True(((ScrollViewer)page.FindName("CleanupScroll")).ActualHeight > 100);
        return Task.CompletedTask;
    });
}
