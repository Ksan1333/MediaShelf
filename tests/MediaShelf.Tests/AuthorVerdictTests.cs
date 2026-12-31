using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// 新着の整理でよく消す作者の作品は、保存を止める（2026-12-30 ユーザー希望「整理でよく削除される作者を紐づけてDLを阻害するとかの仕組みが欲しい」）。
/// 数え方と止める決まりは MediaShelf.Collecting.Tests の AuthorVerdictTests。ここは、整理の操作・保存の列・画面とのつながり。名前はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class AuthorVerdictTests : IDisposable
{
    private const string Arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
    private const string Account = "patreon.1";

    private readonly TempDirectory _temp = new();
    private readonly string? _arguments = Environment.GetEnvironmentVariable(Arguments);
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _root, _data;

    public AuthorVerdictTests()
    {
        Environment.SetEnvironmentVariable(Arguments, "--host-resolver-rules=\"MAP * ~NOTFOUND\""); // 外のサイトへ出さない
        (_root, _data) = (_temp.Combine("E", "Library"), _temp.Combine("data"));
        Directory.CreateDirectory(_root);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(Path.Combine(_data, "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin { Holding = _temp.Combine("bin") }, new OperationJournal(Path.Combine(_data, "journal", "operations.jsonl")));
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Arguments, _arguments);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    // ───────────── 整理の操作 ─────────────

    private Store Collect()
    {
        var store = new Store(Path.Combine(_data, CollectImport.FileName));
        CollectImport.MarkOwned(store);
        return store;
    }

    /// <summary>架空の作者（patreon.1）の動画を、保存したことにして置く。</summary>
    private void Save(Store store, string relative, int id)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, (byte)id]);
        store.RecordSaved(Sources.Pawchive, $"{Account}.{id}", null, null, path);
    }

    private const string Tmp = @"1_video\@tmp\架空の作者\";

    private void AddMedia()
    {
        var rootId = _library.AddRoot(_root).Root?.Id ?? _library.GetRoots().Single().Root.Id;
        var video = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Video);
        _library.SaveMediaDefinition(video.Id, video.Name, video.Icon, video.OpenAs, video.Extensions, [new MediaFolder(rootId, "1_video")], null);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(),
            settings: new ViewSettingsStore(Path.Combine(_data, "settings.json")), dataDirectory: _data));
        shell.Reload();
        shell.ShowNavPage("新着の整理");
        return shell;
    }

    private static WorkRow Row(ShellViewModel shell, int id) => shell.Works.Single(w => w.Title.EndsWith($"動画{id}", StringComparison.Ordinal));

    private static WorkRow RowOf(WorkSummary work) => new(work, "架空のフォルダー", RootState.Online);

    private async Task<AuthorVerdict> VerdictAsync(Store store)
    {
        await _library.Sorting!.TakeStoppedAsync(); // 裏で書き終えるのを待つ
        return store.VerdictOf(Sources.Pawchive, Account);
    }

    [Fact]
    public void DeletingInTheInbox_StopsTheAuthor_AndUndoTakesItBack() => UiThread.Run(async () =>
    {
        var store = Collect();
        foreach (var id in Enumerable.Range(1, 4))
            Save(store, $"{Tmp}架空の動画{id}.mp4", id);
        Save(store, @"1_video\残した作品\架空の動画9.mp4", 9);
        AddMedia();
        var shell = Shell();

        await shell.DeleteCommand.ExecuteAsync(Row(shell, 1));
        await shell.DeleteCommand.ExecuteAsync(Row(shell, 2));
        Assert.DoesNotContain("保存しません", shell.StatusText, StringComparison.Ordinal);
        await shell.DeleteCommand.ExecuteAsync(Row(shell, 3));

        Assert.EndsWith("「架空の作者」は 3 件をすべて消したので、次からは保存しません（設定の「集める」で変えられます）", shell.StatusText, StringComparison.Ordinal);
        Assert.NotNull(store.StopOf(Sources.Pawchive, $"{Account}.50", null, pageRead: false));
        await shell.DeleteCommand.ExecuteAsync(Row(shell, 4));
        Assert.DoesNotContain("保存しません", shell.StatusText, StringComparison.Ordinal); // 知らせるのは 1 度だけ

        await shell.UndoCommand.ExecuteAsync(null);
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(2, (await VerdictAsync(store)).Deleted);
        Assert.Null(store.StopOf(Sources.Pawchive, $"{Account}.50", null, pageRead: false));

        // 新着の整理のほかで消したものは、数えない
        shell.ShowNavPage("フォルダー");
        await shell.DeleteCommand.ExecuteAsync(RowOf(_library.ListWorks().Single(w => w.SourcePath.EndsWith("動画9.mp4", StringComparison.Ordinal))));
        Assert.False(File.Exists(Path.Combine(_root, @"1_video\残した作品\架空の動画9.mp4")));
        Assert.Equal((2, 0), ((await VerdictAsync(store)).Deleted, (await VerdictAsync(store)).Kept));
    });

    [Fact]
    public void MovingOut_AndMarkingAsReviewed_CountAsKept() => UiThread.Run(async () =>
    {
        var store = Collect();
        foreach (var id in Enumerable.Range(1, 2))
            Save(store, $"{Tmp}架空の動画{id}.mp4", id);
        AddMedia();
        Directory.CreateDirectory(Path.Combine(_root, @"1_video\架空の作品"));
        var shell = Shell();
        var root = _library.GetRoots().Single().Root.Id;
        WorkSummary Work(int id) => _library.ListWorks().Single(w => w.SourcePath.EndsWith($"動画{id}.mp4", StringComparison.Ordinal));

        Assert.Null(_library.MoveWorkTo(Work(1), root, @"1_video\架空の作品", _library.GetRoots()).Error);
        Assert.Equal((0, 1), ((await VerdictAsync(store)).Deleted, (await VerdictAsync(store)).Kept));
        Assert.Null(_library.MoveWorkTo(Work(1), root, Tmp.TrimEnd('\\'), _library.GetRoots()).Error); // 元に戻す
        Assert.Equal(0, (await VerdictAsync(store)).Total);

        var row = Row(shell, 2);
        await shell.MarkReviewedCommand.ExecuteAsync(row);
        Assert.Equal(1, (await VerdictAsync(store)).Kept);
        await shell.ReturnToInboxCommand.ExecuteAsync(RowOf(Work(2)));
        Assert.Equal(0, (await VerdictAsync(store)).Total);
    });

    /// <summary>この機能ができる前の整理は、操作の記録から 1 度だけ数える。</summary>
    [Fact]
    public void PastSorting_IsCountedOnce_FromTheJournal() => UiThread.Run(async () =>
    {
        var store = Collect();
        foreach (var id in Enumerable.Range(1, 6))
            Save(store, $"{Tmp}架空の動画{id}.mp4", id);
        Save(store, @"1_video\残した作品\架空の動画9.mp4", 9);
        AddMedia();
        Directory.CreateDirectory(Path.Combine(_root, @"1_video\架空の作品"));
        var root = _library.GetRoots().Single().Root.Id;
        WorkSummary Work(int id) => _library.ListWorks().Single(w => w.SourcePath.EndsWith($"動画{id}.mp4", StringComparison.Ordinal));
        Assert.Null(_library.Sorting); // まだ数えていない
        foreach (var id in new[] { 1, 2, 3, 9 })
            Assert.Null(_library.Recycle(Work(id), _library.PlanDelete(Work(id), _library.GetRoots())));
        Assert.Null(_library.MoveWorkTo(Work(4), root, @"1_video\架空の作品", _library.GetRoots()).Error);
        _library.SetReviewed([Work(5)], DateTime.UtcNow);
        var shell = Shell();
        Assert.Equal(0, store.VerdictOf(Sources.Pawchive, Account).Total);

        await shell.CountPastSortingAsync();

        var verdict = await VerdictAsync(store);
        Assert.Equal(("架空の作者", 3, 2), (verdict.Name, verdict.Deleted, verdict.Kept));
        store.RecordVerdicts([Path.Combine(_root, $"{Tmp}架空の動画1.mp4")], kept: null);
        await shell.CountPastSortingAsync(); // 2 度目は数えない
        Assert.Equal(2, (await VerdictAsync(store)).Deleted);
    });

    // ───────────── 保存の列 ─────────────

    private DownloadService Downloads(out Store store)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        store = new Store(Path.Combine(folder, "collect.db"));
        return new DownloadService(store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder);
    }

    private static EnqueueResult Ask(DownloadService downloads, int id, bool? evenIfStopped = null) =>
        downloads.Enqueue(Sources.Pawchive, $"{Account}.{id}", "https://example.invalid/", $"架空の投稿 {id}", evenIfStopped: evenIfStopped);

    private static DownloadJob Job(DownloadService downloads, int id) => downloads.Find(Sources.Pawchive, $"{Account}.{id}")!;

    [Fact]
    public void AStoppedAuthorsWork_IsNotSaved_UntilItIsAskedForAgain() => UiThread.Run(() =>
    {
        var downloads = Downloads(out var store);
        store.SetAuthorRule(Sources.Pawchive, Account, stop: true, "架空の作者");

        Assert.Equal(EnqueueResult.Stopped, Ask(downloads, 1));
        var job = Job(downloads, 1);
        Assert.Equal((DownloadState.Stopped, "それでも保存", true), (job.State, job.RetryLabel, job.CanRetry));
        Assert.EndsWith("「架空の作者」は、保存しないことにした作者です。保存を止めました", job.ProblemText, StringComparison.Ordinal);
        Assert.Empty(Downloads(out _).Jobs); // 起動し直したら、一覧から消える

        // まとめて保存するときは、もう一度頼んでも止めたまま（前に止めたものが、まとめて保存されないように）
        Assert.Equal(EnqueueResult.Stopped, Ask(downloads, 1, evenIfStopped: false));
        Assert.Single(downloads.Jobs);
        Assert.Equal(0, downloads.RetryErrors(null)); // 「全部もう一度」にも入れない
        Assert.Equal(DownloadState.Stopped, Job(downloads, 1).State);

        // 1 件ずつもう一度頼んだら、それでも保存する。待っている間に起動し直しても、止めない
        Assert.Equal(EnqueueResult.Added, Ask(downloads, 1));
        Assert.Equal((DownloadState.Waiting, true), (Job(downloads, 1).State, Job(downloads, 1).EvenIfStopped));
        Assert.True(Job(Downloads(out _), 1).EvenIfStopped);

        // 止めないと決めたら、止めていたものを保存する
        Assert.Equal((EnqueueResult.Stopped, EnqueueResult.Stopped, EnqueueResult.Stopped), (Ask(downloads, 2), Ask(downloads, 3), Ask(downloads, 4)));
        downloads.Forget(Job(downloads, 4));
        var (author, started) = downloads.AllowAuthorOf(Job(downloads, 3));
        Assert.Equal(("架空の作者", 2), (author!.Name, started));
        Assert.All(downloads.Jobs, j => Assert.Equal(DownloadState.Waiting, j.State));
        Assert.Equal(EnqueueResult.Added, Ask(downloads, 4));

        store.SetAuthorRule(Sources.Pawchive, Account, stop: true);
        Ask(downloads, 5);
        downloads.ClearFinished();
        Assert.Null(downloads.Find(Sources.Pawchive, $"{Account}.5"));
        return Task.CompletedTask;
    });

    /// <summary>待っている間に止める作者になったものは、取り始める前に止める。</summary>
    [Fact]
    public void AWaitingWork_IsStopped_WhenItsTurnComes() => UiThread.Run(async () =>
    {
        var downloads = Downloads(out var store);
        downloads.Attach((CoreWebView2Environment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        downloads.SetPaused(Sources.Pawchive, true);
        Assert.Equal(EnqueueResult.Added, Ask(downloads, 1));
        store.SetAuthorRule(Sources.Pawchive, Account, stop: true);

        downloads.SetPaused(Sources.Pawchive, false);
        for (var i = 0; i < 250 && Job(downloads, 1).IsActive; i++)
            await Task.Delay(20);

        Assert.Equal(DownloadState.Stopped, Job(downloads, 1).State);
    });

    // ───────────── 画面 ─────────────

    private static string FakePage([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "FakeSites", "pawchive.html"))
            .Replace("/thumbs/${id}.svg", "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSIzMjAiIGhlaWdodD0iMTgwIi8+");

    /// <summary>サイトの一覧: 止めた作品に理由を出し、もう一度押すと保存する。右クリックで、作者ごとに止める・止めないを変える。</summary>
    [Fact]
    public void TheSiteList_ShowsWhyItStopped_AndTheMenuChangesTheAuthor() => UiThread.Run(async () =>
    {
        const string member = "patreon.101"; // 一覧の 2 件目の作者
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
            store.SetAuthorRule(Sources.Pawchive, member, stop: true, "架空の作者");
        }, _ => FakePage(), width: 1400);
        try
        {
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("Pawchive");
            var page = (SitePage)collect.Created["Pawchive"];
            await CollectWindow.WaitAsync(() => page.ItemsView is { Tiles.Count: 50 }, "Pawchive の一覧");
            var tile = page.ItemsView!.Tiles[1];
            Assert.StartsWith(member, tile.Item.Id, StringComparison.Ordinal);
            string[] Menu(SiteItemTile t)
            {
                var menu = new ContextMenu();
                page.ItemsView!.FillMenu!(t.Item, menu);
                return [.. menu.Items.OfType<MenuItem>().Select(i => (string)i.Header)];
            }
            void Choose(SiteItemTile t, string text)
            {
                var menu = new ContextMenu();
                page.ItemsView!.FillMenu!(t.Item, menu);
                menu.Items.OfType<MenuItem>().Single(i => (string)i.Header == text).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }

            tile.Press(new Point(100, 100));
            await CollectWindow.WaitAsync(() => tile.Item.IsStopped, "止めた");
            Assert.Equal("「架空の作者」は、保存しないことにした作者です。保存を止めました（もう一度押すと、それでも保存します）", collect.Shell.StatusText);
            Assert.Equal("「架空の作者」は、保存しないことにした作者です", tile.Item.StopReason);
            Assert.Contains(tile.Item.StopReason!, (string)tile.ToolTip, StringComparison.Ordinal);
            Assert.Equal(["それでも保存する", "「架空の作者」の作品を止めない"], Menu(tile).Where(m => m.Contains("保存する") || m.Contains("止め")));

            tile.Item.PressedAt = long.MinValue; // 続けて押した 2 回目とみなさない
            tile.Press(new Point(100, 100));
            await CollectWindow.WaitAsync(() => tile.Item.IsBusy, "それでも保存");
            Assert.Equal(DownloadState.Waiting, collect.Downloads.Find(Sources.Pawchive, tile.Item.Id)!.State);

            // 止めないことにすると、数で決まる元の扱いに戻る。名前の分からない作者は「この作者」
            Choose(tile, "「架空の作者」の作品を止めない");
            Assert.False(collect.Store.VerdictOf(Sources.Pawchive, member).Stops);
            var other = page.ItemsView.Tiles[2];
            Choose(other, "この作者の作品は保存しない");
            Assert.True(collect.Store.VerdictOf(Sources.Pawchive, "patreon.102").Stops);
            other.Press(new Point(100, 100));
            await CollectWindow.WaitAsync(() => other.Item.IsStopped, "選んだ作者を止める");
            Assert.StartsWith("この作者は、保存しないことにした作者です", collect.Shell.StatusText, StringComparison.Ordinal);
            Choose(other, "この作者の作品を止めない"); // 止めていたものも保存する
            await CollectWindow.WaitAsync(() => other.Item.IsBusy, "止めない");

            // 切っていれば、止めないし、選ぶ所も出さない
            collect.Store.SetSetting(SettingKeys.StopOftenDeleted, "false");
            Assert.DoesNotContain(Menu(page.ItemsView.Tiles[3]), m => m.Contains("この作者の作品")); // 「この作者の投稿を見る」は、いつも出す
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [Fact]
    public void TheSettings_CountTheAuthors_AndTheListChangesThem() => UiThread.Run(async () =>
    {
        var store = Collect();
        foreach (var id in Enumerable.Range(1, 8))
            store.RecordSaved(Sources.Pawchive, $"{Account}.{id}", null, null, $@"E:\Library\@tmp\架空の作者\架空の投稿{id}_1.jpg");
        store.RecordVerdicts([.. Enumerable.Range(1, 7).Select(id => $@"E:\Library\@tmp\架空の作者\架空の投稿{id}_1.jpg")], kept: false);
        store.RecordVerdicts([@"E:\Library\@tmp\架空の作者\架空の投稿8_1.jpg"], kept: true);
        store.SetAuthorRule(Sources.Rule34Video, "artists/sample_artist", stop: true);
        var said = "";
        var panel = new SettingsPanel(store, _temp.Path, text => said = text);
        panel.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Collect/Ui/CollectTheme.xaml") });
        var (toggle, row, button) = ((SettingsSwitch)panel.FindName("StopToggle"), (SettingsRow)panel.FindName("StopRow"), (Button)panel.FindName("StopButton"));

        await panel.CountStoppedAsync();
        Assert.Equal((true, "2 人の作品を止めています", true), (toggle.IsChecked, row.Note, button.IsEnabled));
        toggle.IsChecked = false;
        Assert.False(store.StopsOftenDeleted);
        await CollectWindow.WaitAsync(() => row.Note == "2 人（今は止めていません）", "切った");
        toggle.IsChecked = true;
        Assert.True(store.StopsOftenDeleted);
        await CollectWindow.WaitAsync(() => row.Note == "2 人の作品を止めています", "入れた");

        var authors = store.GetStoppedAuthors();
        var closed = false;
        var list = StoppedAuthorsDialog.Build(authors, panel.ChooseAuthor, () => closed = true);
        UiThread.Layout(list, 640, 520);
        var rows = Find<SettingsSwitch>(list);
        Assert.Equal([("架空の作者", "Pawchive　8 件中 7 件を消した"), ("sample__artist", "Rule34Video　自分で決めた作者")], rows.Select(r => ((string)r.Content, r.Note)));
        rows[0].IsChecked = false;
        Assert.Equal("「架空の作者」の作品は、これから止めずに保存します。", said);
        Assert.False(store.VerdictOf(Sources.Pawchive, Account).Stops);
        rows[0].IsChecked = true;
        Assert.Equal((true, null), (store.VerdictOf(Sources.Pawchive, Account).Stops, store.VerdictOf(Sources.Pawchive, Account).Rule)); // 数で決まるのと同じなら、印を残さない
        Find<Button>(list).Single().RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.True(closed);
    });

    private static List<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        var found = new List<T>();
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) found.Add(hit);
            found.AddRange(Find<T>(child));
        }
        return found;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }
}
