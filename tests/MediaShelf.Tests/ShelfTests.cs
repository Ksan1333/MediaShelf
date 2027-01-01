using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Remote.Desk;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.Tests;

/// <summary>
/// 新着の整理の「しまう」（ADR 0026）: 場所を選ばずにメディアのフォルダーへ入れ、作者のフォルダーは作らない。作者は作品に付けて残し、作者別に出す。名前はすべて架空。
/// </summary>
public sealed class ShelfTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly FakeFileMemos _memos = new();
    private readonly string _root, _data, _rootId;

    public ShelfTests()
    {
        (_root, _data) = (_temp.Combine("E", "棚"), _temp.Combine("data"));
        Directory.CreateDirectory(Path.Combine(_root, "5_fan"));
        Directory.CreateDirectory(Path.Combine(_root, "6_voice"));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(Path.Combine(_data, "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(Path.Combine(_data, "journal", "operations.jsonl")))
        {
            Memos = _memos,
        };
        _rootId = _library.AddRoot(_root).Root!.Id;
        Media(BuiltinMedia.Fan, "5_fan");
        Media(BuiltinMedia.Audio, "6_voice");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private void Media(string key, string folder)
    {
        var media = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == key);
        _library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, [new MediaFolder(_rootId, folder)], null);
    }

    private string Full(string relative) => Path.Combine(_root, relative);

    private void Put(string folder, params string[] names)
    {
        Directory.CreateDirectory(Full(folder));
        foreach (var name in names)
            File.WriteAllBytes(Full(Path.Combine(folder, name)), [(byte)name.Length]);
    }

    private void Rescan() => _library.ScanRoot(_library.GetRoots().Single());

    private ShellViewModel Inbox()
    {
        Rescan();
        var shell = TestShell.Unhurried(TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NullDialogs(),
            settings: new ViewSettingsStore(Path.Combine(_data, "settings.json")), dataDirectory: _data)));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        return shell;
    }

    private static async Task ShelveAsync(ShellViewModel shell, string path)
    {
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == path);
        await shell.MoveToCommand.ExecuteAsync(shell.ShelfDestination);
        await shell.MemosWritten;
    }

    private WorkSummary Work(string path) => _library.ListWorks().Single(w => w.SourcePath == path);

    private static string[] Authors(WorkSummary work) => [.. work.Facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value)];

    private static AuthorItem Author(ShellViewModel shell, string name)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        return shell.AuthorItems.Single(a => a.Name == name);
    }

    [Fact]
    public async Task Shelving_PutsTheFileStraightIntoItsMedia_AndKeepsTheAuthor()
    {
        Put(@"5_fan\@tmp\架空の投稿者", "架空の絵.png");
        var shell = Inbox();
        var id = shell.Works.Single().Work.Id;
        shell.SelectedItem = shell.Works.Single();
        Assert.Equal("→ ファンサイト", shell.ShelfPlaceText);

        await ShelveAsync(shell, @"5_fan\@tmp\架空の投稿者\架空の絵.png");

        Assert.True(File.Exists(Full(@"5_fan\架空の絵.png")), shell.StatusText);
        Assert.Empty(Directory.GetDirectories(Full("5_fan"), "作者*"));
        Assert.Equal((id, "架空の投稿者"), (Work(@"5_fan\架空の絵.png").Id, Authors(Work(@"5_fan\架空の絵.png")).Single()));
        Assert.Empty(shell.Works);
        Assert.Equal("「架空の絵」を「棚\\5_fan」にしまいました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.Empty(shell.RecentDestinations); // 自分で選んだ先ではないので、最近使った先に入れない

        // 作者のフォルダーがなくても、走査し直しても、作者別に出る
        Rescan();
        shell.Reload();
        var author = Author(shell, "架空の投稿者");
        Assert.Equal((1, "ファンサイト"), (author.Count, author.MediaLabels.Single()));
        shell.OpenAuthorByName("架空の投稿者");
        Assert.Equal([id], shell.Works.Select(w => w.Work.Id));

        // ファイルのメモにも書く
        Assert.Equal(["架空の投稿者"], FileMemo.FromText(_memos.Read(Full(@"5_fan\架空の絵.png")))!.Authors);
    }

    [Fact]
    public async Task ShelvingTheSameName_AddsANumber_AndUndoBringsTheNameBack()
    {
        Put("5_fan", "架空の絵.png", "架空の絵 (2).png");
        Put(@"5_fan\@tmp\架空の投稿者", "架空の絵.png", "架空の絵.txt");
        var shell = Inbox();

        await ShelveAsync(shell, @"5_fan\@tmp\架空の投稿者\架空の絵.png");

        Assert.True(File.Exists(Full(@"5_fan\架空の絵 (3).png")), shell.StatusText);
        Assert.Equal(["架空の投稿者"], Authors(Work(@"5_fan\架空の絵 (3).png")));

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Full(@"5_fan\@tmp\架空の投稿者\架空の絵.png")), shell.StatusText);
        Assert.False(File.Exists(Full(@"5_fan\架空の絵 (3).png")));
        Assert.Contains(shell.Works, w => w.Work.SourcePath == @"5_fan\@tmp\架空の投稿者\架空の絵.png");
    }

    /// <summary>何枚かの投稿（束）も、本 1 冊のフォルダーも、しまったあと走査し直して 1 つの作品のまま。</summary>
    [Fact]
    public async Task ShelvedPosts_StayOneWork_AfterScanning()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "5_fan", null, null, FormatId: FolderFormats.FanPostsId));
        Put(@"5_fan\@tmp\架空の投稿者", "2024-09-01_架空の投稿_1.png", "2024-09-01_架空の投稿_2.png");
        Put(@"5_fan\@tmp\架空の投稿者\2024-09-02_架空の本", "001.png", "002.png");
        var shell = Inbox();
        var before = shell.Works.ToDictionary(w => w.Work.Unit, w => w.Work);
        Assert.Equal([WorkUnit.Folder, WorkUnit.Group], before.Keys.Order());

        foreach (var work in before.Values)
            await ShelveAsync(shell, work.SourcePath);

        Assert.True(File.Exists(Full(@"5_fan\2024-09-01_架空の投稿_1.png")), shell.StatusText);
        Assert.True(File.Exists(Full(@"5_fan\2024-09-02_架空の本\001.png")), shell.StatusText);
        Rescan();
        var after = _library.ListWorks().OrderBy(w => w.Unit).ToList();
        Assert.Equal(before.Values.OrderBy(w => w.Unit).Select(w => (w.Id, w.Unit)), after.Select(w => (w.Id, w.Unit)));
        Assert.All(after, w => Assert.Equal(["架空の投稿者"], Authors(w)));
    }

    /// <summary>投稿のフォルダーに分けてある 1 枚ずつのファイルは、裸のファイルにせず、作者のフォルダーに投稿のフォルダーのまま入れる。</summary>
    [Fact]
    public async Task FilesInsideAPostFolder_KeepTheirFolder()
    {
        Put(@"5_fan\@tmp\架空の投稿者\2024-09-01_架空の投稿", "001.png", "002.png");
        Put(@"5_fan\@tmp\架空の投稿者", "架空の絵.png");
        var shell = Inbox();
        var path = @"5_fan\@tmp\架空の投稿者\2024-09-01_架空の投稿\001.png";
        if (!shell.Works.Any(w => w.Work.SourcePath == path))
            path = @"5_fan\@tmp\架空の投稿者\2024-09-01_架空の投稿"; // フォルダーで 1 作品

        await ShelveAsync(shell, path);

        Assert.True(File.Exists(Full(@"5_fan\作者^架空の投稿者\2024-09-01_架空の投稿\001.png")) || File.Exists(Full(@"5_fan\2024-09-01_架空の投稿\001.png")), shell.StatusText);
        Assert.False(File.Exists(Full(@"5_fan\001.png")));
    }

    /// <summary>「2 階層目のフォルダーで 1 作品」のメディアでは、すぐ下に置くと作品の分かれ方が変わるので、今までどおり作者のフォルダーに入れる。</summary>
    [Fact]
    public async Task MediaSplitByFolderLevels_StillUsesTheAuthorFolder()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "5_fan", null, null, Grouping: new FolderGrouping(GroupingRules.Folder, 2)));
        _library.SetFolderSetting(new FolderSetting(_rootId, @"5_fan\@tmp", FolderHandling.Inbox, null, Grouping: FolderGrouping.Auto));
        Put(@"5_fan\@tmp\架空の投稿者", "架空の絵.png", "架空の動画.mp4");
        var shell = Inbox();

        await ShelveAsync(shell, @"5_fan\@tmp\架空の投稿者\架空の絵.png");

        Assert.True(File.Exists(Full(@"5_fan\作者^架空の投稿者\架空の絵.png")), shell.StatusText);
    }

    /// <summary>集めるで保存した音声は、もう自分の場所にある。動かさずに、確認済みにする。</summary>
    [Fact]
    public async Task SavedAudio_StaysWhereItIs_AndIsMarkedReviewed()
    {
        const string audio = @"6_voice\Dlsite\[架空のサークル] 架空の音声作品";
        Put(audio + @"\mp3", "01 はじまり.mp3", "02 おわり.mp3");
        var store = new Store(Path.Combine(_data, CollectImport.FileName));
        CollectImport.MarkOwned(store);
        store.RecordSaved(Sources.Dlsite, "RJ00000101", null, "架空の音声作品", Full(audio));
        var shell = Inbox();
        Assert.Equal([audio], shell.Works.Select(w => w.Work.SourcePath));

        await ShelveAsync(shell, audio);

        Assert.True(Directory.Exists(Full(audio)));
        Assert.Empty(shell.Works);
        Assert.NotNull(Work(audio).ReviewedAt);
        Assert.Equal("「[架空のサークル] 架空の音声作品」は、もうメディアのフォルダーにあるので、そのまま確認済みにしました（Ctrl+Z で元に戻せます）", shell.StatusText);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Null(Work(audio).ReviewedAt);
        Assert.Equal([audio], shell.Works.Select(w => w.Work.SourcePath));

        // スマホからも: 場所は変わらないが、できたと返す
        var reply = (await shell.AnswerPhoneAsync(new DeskRequest("move", new JsonObject { ["ids"] = new JsonArray(Work(audio).Id), ["root"] = "*shelf*", ["path"] = "" }, false)))!;
        await shell.MemosWritten;
        Assert.True(reply.Status == 200, reply.Json.ToJsonString());
        Assert.NotNull(Work(audio).ReviewedAt);
    }

    /// <summary>作者のフォルダーがない人を統合しても、作品の置いてあるメディアのフォルダーは動かさない。付けた作者の名前だけを変える。</summary>
    [Fact]
    public async Task MergingAnAuthorWithoutAFolder_OnlyChangesTheName()
    {
        Put("5_fan", "架空の絵.png", "ほかの絵.png");
        Rescan();
        _library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [Work(@"5_fan\架空の絵.png").Id] = ["架空の投稿者"] });
        var shell = Inbox();
        Assert.Equal(1, Author(shell, "架空の投稿者").Count);

        Assert.Empty(shell.PlanAuthorFolderMerge(AuthorFolders.Key("架空の投稿者"), null, "架空の作者"));
        await shell.MoveAuthorPlaceAsync("架空の投稿者", "架空の作者");

        Assert.Equal(["架空の作者"], Authors(Work(@"5_fan\架空の絵.png")));
        Assert.Equal(1, Author(shell, "架空の作者").Count);
        Assert.DoesNotContain(shell.AuthorItems, a => a.Name == "架空の投稿者");
        Assert.True(File.Exists(Full(@"5_fan\ほかの絵.png")));
    }

    /// <summary>統合した先の名前が、ファイルの名前からも読めていた作品も、付けた作者として残す（あとで名前を変えても消えないように）。</summary>
    [Fact]
    public void RenamingIntoANameReadFromTheFile_KeepsItAttached()
    {
        const string path = @"5_fan\架空の作者 - 20240901 - 架空の絵.png"; // P8（「作者 - 日付 - 題名」）
        Put("5_fan", Path.GetFileName(path));
        Rescan();
        var id = Work(path).Id;
        Assert.Equal(["架空の作者"], Authors(Work(path)));
        _library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [id] = ["架空の投稿者"] });

        Assert.Equal([id], _library.RenameKeptAuthor("架空の投稿者", "架空の作者"));

        var author = Work(path).Facts.Single(f => f.Field == NameFields.Author);
        Assert.Equal("架空の作者", author.Value);
        Assert.True(RegisteredAuthors.IsAttached(author));
    }

    /// <summary>作者が何人か付いている作品は、みんなの作品として出す。登録した人の別名義なら、その人にする。</summary>
    [Fact]
    public void AttachedAuthors_AreAllListed_AndAliasesGoToTheRegisteredPerson()
    {
        Put("5_fan", "架空の合作.png");
        Rescan();
        _library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [Work(@"5_fan\架空の合作.png").Id] = ["架空の作者A", "Sample Artist"] });
        var collect = new Store(Path.Combine(_data, CollectImport.FileName));
        collect.SaveCreator(null, new CreatorDraft("架空の作者B", null, false, [], [], Aliases: ["sample artist"]));
        var shell = Inbox();
        shell.UseRegisteredAuthors(collect.GetCreators());

        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        Assert.Equal(["架空の作者A", "架空の作者B"], shell.AuthorItems.Select(a => a.Name));
    }

    /// <summary>しまう先のメディアがなければ、動かさずに、作り方を知らせる。</summary>
    [Fact]
    public async Task WithoutAMediaFolder_SaysHowToMakeOne()
    {
        var video = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Video);
        _library.SaveMediaDefinition(video.Id, video.Name, video.Icon, video.OpenAs, video.Extensions, [], null);
        _library.SetFolderSetting(new FolderSetting(_rootId, "届いたもの", FolderHandling.Inbox, null));
        Put("届いたもの", "架空の動画.mp4");
        var shell = Inbox();
        Assert.Equal("", shell.ShelfPlaceText);

        await ShelveAsync(shell, @"届いたもの\架空の動画.mp4");

        Assert.True(File.Exists(Full(@"届いたもの\架空の動画.mp4")));
        Assert.Contains("メディアを足す", shell.StatusText);
        Assert.Single(shell.Works); // 一覧に戻す
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}

/// <summary>新着の整理の右の欄の、画面での並び。名前はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class InboxPaneTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>
    /// 2027-01-01 ユーザー希望「整理のところは、入れる先を消して、しまう、削除、タグ追加ボタンを追加する形にしてほしい」。
    /// 窓が低くても、選んだ作品の絵と 3 つのボタンは隠れない。欄をしまうと、同じ 3 つが帯に出て、帯のほかのボタンは動かない。
    /// </summary>
    [Fact]
    public void Inbox_HasThreeButtons_AndNoPlacesToChoose() => UiThread.Run(async () =>
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        string[] folders = [.. Enumerable.Range(1, 6).Select(i => $"架空の棚{i}")];
        foreach (var folder in folders)
            Directory.CreateDirectory(_temp.Combine("E", "棚", folder));
        Directory.CreateDirectory(_temp.Combine("E", "棚", folders[0], "@tmp"));
        File.WriteAllBytes(_temp.Combine("E", "棚", folders[0], "@tmp", "架空の絵.png"), [1]);
        var root = library.AddRoot(_temp.Combine("E", "棚")).Root!.Id;
        library.AddMediaDefinition("架空の絵", "image", MediaKind.Image, ["png"], [.. folders.Select(f => new MediaFolder(root, f))], null);
        library.ScanRoot(library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs()));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.SelectedItem = shell.Works.Single();
        var view = new ShellView { DataContext = shell };
        await Task.Yield();

        UiThread.Layout(view, 1000, 640);
        var pane = (Border)view.List.FindName("InboxPane");
        var inside = new Rect(pane.RenderSize);
        Assert.Equal(["しまう", "タグを追加", "削除"], Shown(pane).Select(Name));
        foreach (var button in Shown(pane))
            Assert.True(inside.Contains(button.TransformToAncestor(pane).TransformBounds(new Rect(button.RenderSize))), Name(button));
        var band = (Border)All<PageBar>(view).Single().FindName("InboxBand");
        Assert.Equal(["右の欄をしまう", "年齢区分（R）", "確認済みにする"], Shown(band).Select(Name));
        var age = Left(Shown(band)[1]);
        Assert.DoesNotContain(All<TextBlock>(view), t => t.ActualHeight > 0 && t.Text.Contains("入れる先", StringComparison.Ordinal));
        var picture = All<ScrollViewer>(pane).First(s => s.ActualHeight > 0);
        Assert.True(picture.ActualHeight >= 50, $"絵の欄の高さ {picture.ActualHeight}");

        shell.ToggleInboxPreviewCommand.Execute(null);
        UiThread.Layout(view, 1000, 640);
        Assert.Equal(["右の欄を出す", "年齢区分（R）", "確認済みにする", "しまう", "タグを追加（T）", "削除（Del）"], Shown(band).Select(Name));
        Assert.Equal(age, Left(Shown(band)[1]));
        foreach (var button in Shown(band))
            Assert.True(new Rect(band.RenderSize).Contains(button.TransformToAncestor(band).TransformBounds(new Rect(button.RenderSize))), Name(button));

        double Left(Button button) => button.TransformToAncestor(band).Transform(default).X;
    });

    /// <summary>ビューアの帯も同じ 3 つ。「タグを追加」と「削除」は、見ている作品に効く。</summary>
    [Fact]
    public void ViewerBar_HasTheSameButtons() => UiThread.Run(async () =>
    {
        var bar = new WorkActionBar { DataContext = new { IsInboxPage = true, HasActionWork = true, HasPicks = false } };
        await Task.Yield();
        UiThread.Layout(bar, 700, 60);
        var buttons = Shown(bar);
        Assert.Equal(["しまう", "タグを追加", "削除"], buttons.Select(Name));
        Assert.Equal([null, "tags", "delete"], buttons.Select(b => b.CommandParameter as string));
    });

    private static List<Button> Shown(DependencyObject parent) => [.. All<Button>(parent).Where(b => b.ActualHeight > 0 && IsShown(b, parent))];

    private static bool IsShown(DependencyObject? node, DependencyObject top)
    {
        for (; node is not null && node != top; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: not Visibility.Visible })
                return false;
        return true;
    }

    /// <summary>ボタンの文（絵文字は除く）。</summary>
    private static string Name(Button button) => button.Content as string ?? All<TextBlock>(button).First(t => t.Text.Length > 1).Text;

    private static IEnumerable<T> All<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                yield return found;
            foreach (var below in All<T>(child))
                yield return below;
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}

/// <summary>ファイルのメモを、ファイルではなく手元に持つ（テストのフォルダーが NTFS でなくても試せるように）。</summary>
internal sealed class FakeFileMemos : IFileMemos
{
    public Dictionary<string, string> Texts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>メモを書けないドライブ。</summary>
    public string? Unsupported { get; set; }

    public int Writes { get; private set; }

    public bool CanWrite(string path) => Unsupported is null || !path.StartsWith(Unsupported, StringComparison.OrdinalIgnoreCase);

    public string? Read(string path)
    {
        lock (Texts)
            return Texts.GetValueOrDefault(path);
    }

    public void Write(string path, string text)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new FileNotFoundException(path);
        lock (Texts)
            Texts[path] = text;
        Writes++;
    }
}
