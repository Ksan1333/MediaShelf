using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>受信箱（§5.10。P3-1）: フォルダー設定で受信箱にしたフォルダーの未確認の作品（v0.79.0 から入れる先・ごみ箱へで仕分ける）。</summary>
public sealed class InboxTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly LibraryService _library;
    private readonly string _rootId;

    public InboxTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootId = _library.AddRoot(DemoLibrary.Create(_temp.Combine("E"))).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(Dialogs? dialogs = null, Opener? opener = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, opener ?? new Opener(), dialogs ?? new Dialogs()));
        shell.Reload();
        return shell;
    }

    private static void ShowInbox(ShellViewModel shell) => shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);

    private void MakeInbox(string path) => _library.SetFolderSetting(new FolderSetting(_rootId, path, FolderHandling.Inbox, null));

    private static string[] Titles(ShellViewModel shell) => [.. shell.Works.Select(w => w.Title)];

    [Fact]
    public void WithoutInboxFolders_TheInboxIsEmpty_AndExplainsHowToSetOne()
    {
        var shell = Shell();
        ShowInbox(shell);

        Assert.True(shell.IsInboxPage);
        Assert.True(shell.ShowEmpty);
        Assert.Contains("扱い › 新着の整理", shell.EmptyMessage);
        Assert.DoesNotContain("フォルダーがありません", shell.EmptyMessage); // 全部移して空になった @tmp があるときも、ここに来る
    }

    /// <summary>
    /// v1.15.0（2026-11-11 ユーザー希望「新着の整理はまずメディアごとにフォルダ分けしてその中でそれぞれ選択したい。入れる先もメディアごとに変えてほしい」）:
    /// 新着の作品は種類・拡張子でメディアのカードに分かれ、カードに入るとそのメディアの作品だけ、入れる先もそのメディアのフォルダーだけになる。
    /// </summary>
    [Fact]
    public void Inbox_IsSplitByMedia_AndDestinationsFollowTheOpenedMedia()
    {
        var root = _library.GetRoots().Single().CurrentPath!;
        Directory.CreateDirectory(Path.Combine(root, "@tmp"));
        File.WriteAllBytes(Path.Combine(root, "@tmp", "架空の新着動画.mp4"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(root, "@tmp", "架空の新着音声.mp3"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        shell.GroupBy = GroupBy.None; // 共通の表示がグループなしでも、新着の整理はメディアのカードから
        ShowInbox(shell);

        var cards = shell.Items.OfType<GroupCard>().ToList();
        Assert.Equal(["動画", "音声"], cards.Select(c => c.Label));
        Assert.All(cards, c => Assert.Equal(1, c.Count));
        var allDestinations = shell.Destinations.Select(d => d.Header).ToList();
        Assert.DoesNotContain(allDestinations, h => h.StartsWith("音声: ", StringComparison.Ordinal)); // 同じフォルダーは先のメディアの名前で 1 つだけ

        shell.OpenItemCommand.Execute(cards.Single(c => c.Label == "動画"));
        Assert.Equal(["架空の新着動画"], shell.Items.OfType<WorkRow>().Select(r => r.Title));
        Assert.Equal("動画", shell.OpenGroupLabel);
        Assert.Equal("新着の整理", shell.GroupCrumbText);
        Assert.NotEmpty(shell.Destinations);
        Assert.All(shell.Destinations, d => Assert.StartsWith("動画: ", d.Header));

        shell.CloseGroupCommand.Execute(null);
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(c => c.Label == "音声"));
        Assert.Equal(["架空の新着音声"], shell.Items.OfType<WorkRow>().Select(r => r.Title));
        Assert.NotEmpty(shell.Destinations);
        Assert.All(shell.Destinations, d => Assert.StartsWith("音声: ", d.Header)); // 音声のカードでは音声の入れる先

        shell.CloseGroupCommand.Execute(null);
        Assert.Equal(allDestinations, shell.Destinations.Select(d => d.Header));
        Assert.Equal(2, shell.Items.OfType<GroupCard>().Count());
    }

    [Fact]
    public void InboxFolder_ListsItsWorks_AndTheyStayEditable()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);

        Assert.Equal(["架空のささやき", "架空の動画作品", "架空の朗読", "架空の音声作品"], Titles(shell).Order(StringComparer.Ordinal));
        var row = shell.Works[0];
        Assert.True(row.IsInInbox);
        Assert.True(row.CanEditFiles); // 新着の整理は整理対象と同じく変更できる
        Assert.Equal("新着の整理", row.HandlingLabel);
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath.StartsWith("10_video", StringComparison.Ordinal));
    }

    /// <summary>右の欄: 最近使った先を先に、同じ先は 1 つにして並べ、押すと選んだ作品を移す。新着のフォルダーの作品も「確認済みにする」で外せる。</summary>
    [Fact]
    public async Task InboxPane_MovesTheSelectedWork_AndMarksItReviewed()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);

        Assert.Equal(shell.Destinations.Take(5).Select(d => d.Header), shell.PaneDestinations.Select(d => d.Header));
        var used = shell.Destinations[^1];
        shell.SeedRecentDestination(used.RootId, used.RelativePath);
        Assert.Equal(used.RelativePath, shell.PaneDestinations[0].RelativePath);
        Assert.Single(shell.PaneDestinations, d => d.RelativePath == used.RelativePath);

        var row = shell.Works[0];
        shell.SelectedItem = row;
        Assert.True(row.CanMarkReviewed);
        await shell.MarkReviewedCommand.ExecuteAsync(null);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == row.Work.Id);
        var kept = _library.ListWorks().Single(w => w.Id == row.Work.Id);
        Assert.NotNull(kept.ReviewedAt);
        Assert.Equal(row.Work.SourcePath, kept.SourcePath); // 場所は変わらない
        Assert.NotNull(shell.SelectedWork); // 同じ位置の次の作品を選ぶ
    }

    [Fact]
    public async Task KeptInOlderVersions_StayOutOfTheInbox_AndCanBeReturned()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        ShowInbox(shell);
        var first = shell.Works[0];
        // v0.78.0 までの「残す」（確認済みの印）。v0.79.0 で残すはなくしたが、前の印はそのまま
        _library.SetReviewed([first.Work], DateTime.UtcNow);
        await shell.ReloadAsync();
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);

        // 再走査しても確認済みのまま
        _library.ScanRoot(_library.GetRoots().Single());
        await shell.ReloadAsync();
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);

        // 「すべて」で右クリック → 受信箱に戻す
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別");
        var back = shell.Works.Single(w => w.Work.Id == first.Work.Id);
        Assert.True(back.CanReturnToInbox);
        await shell.ReturnToInboxCommand.ExecuteAsync(back);
        ShowInbox(shell);
        Assert.Contains(shell.Works, w => w.Work.Id == first.Work.Id);
    }

    [Fact]
    public async Task Delete_InTheInbox_MovesToTheRecycleBin_AndSelectsTheNext()
    {
        MakeInbox("40_voice");
        var shell = Shell(new Dialogs { ConfirmResult = true });
        ShowInbox(shell);
        var first = shell.Works[0];
        var second = shell.Works[1];
        shell.SelectCommand.Execute(first);

        await shell.DeleteCommand.ExecuteAsync(null);

        Assert.NotEmpty(_recycleBin.Recycled);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id);
        Assert.Equal(second.Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id);
    }

    /// <summary>
    /// 2026-11-24 ユーザー希望「メディア別でわけるか作者別で分けるかフォルダ別で分けるか選べるようにして」: 新着の整理を作者・フォルダーのカードで分ける。
    /// カードに入ると中の作品が並ぶ。メディア別に戻すとメディアのカード。
    /// </summary>
    [Fact]
    public void InboxGrouping_ByAuthorAndFolder()
    {
        MakeInbox("30_manga");
        MakeInbox("20_anime");
        var shell = Shell();
        ShowInbox(shell);
        Assert.True(shell.IsInboxByMedia);

        shell.SetInboxGroupingCommand.Execute("author");
        Assert.True(shell.IsInboxByAuthor);
        var authors = shell.Items.OfType<GroupCard>().Select(c => c.Label).ToList();
        Assert.Contains("架空作者", authors); // 作品の作者（「架空作者 (架空サークル)」のフォルダーの作品）
        Assert.Contains("作者なし", authors);
        Assert.All(shell.Items, i => Assert.IsType<GroupCard>(i));
        var card = shell.Items.OfType<GroupCard>().Single(c => c.Label == "架空作者");
        shell.OpenItemCommand.Execute(card);
        var inside = shell.Items.OfType<WorkRow>().ToList();
        Assert.Equal(card.Count, inside.Count);
        Assert.All(inside, r => Assert.Equal("架空作者", r.Author));
        Assert.Equal(["新着の整理", "架空作者"], shell.GroupCrumbs.Select(c => c.Label));

        shell.SetInboxGroupingCommand.Execute("folder");
        Assert.True(shell.IsInboxByFolder);
        var folders = shell.Items.OfType<GroupCard>().ToList();
        Assert.True(folders.Count >= 2);
        Assert.All(shell.Items, i => Assert.IsType<GroupCard>(i));

        shell.SetInboxGroupingCommand.Execute("media");
        Assert.All(shell.Items.OfType<GroupCard>(), c => Assert.NotNull(c.MediaId));
    }

    /// <summary>フォルダー別: 同じ名前のフォルダーが 2 か所にあれば、道筋で見分ける（前は例外になり、一覧が出なかった）。</summary>
    [Fact]
    public void InboxByFolder_TellsFoldersWithTheSameNameApart()
    {
        var root = _library.GetRoots().Single().CurrentPath!;
        foreach (var author in new[] { "架空の絵師", "ほかの絵師" })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "50_photo", "@tmp", author, "まとめ")).FullName;
            File.WriteAllBytes(Path.Combine(folder, author + ".jpg"), [1, 2, 3]);
        }
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        ShowInbox(shell);

        shell.SetInboxGroupingCommand.Execute("folder");

        var labels = shell.Items.OfType<GroupCard>().Select(c => c.Label).ToList();
        Assert.Contains("50_photo › @tmp › 架空の絵師 › まとめ", labels);
        Assert.Contains("50_photo › @tmp › ほかの絵師 › まとめ", labels);
    }

    /// <summary>別の登録フォルダー（別のドライブなど）の、同じ場所・同じ名前のフォルダーは、別のカードにする（1 枚にすると、消すときに両方が消える）。</summary>
    [Fact]
    public void InboxByFolder_TellsTheSamePlaceInTwoLibrariesApart()
    {
        var second = _temp.Combine("E", "もう 1 つ", "デモライブラリ");
        foreach (var root in new[] { _library.GetRoots().Single().CurrentPath!, second })
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "50_photo", "@tmp", "まとめ")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "架空の写真.jpg"), [1, 2, 3]);
        }
        Assert.Null(_library.AddRoot(second).Error);
        foreach (var root in _library.GetRoots())
            _library.ScanRoot(root);
        var shell = Shell();
        ShowInbox(shell);

        shell.SetInboxGroupingCommand.Execute("folder");

        var cards = shell.Items.OfType<GroupCard>().Where(c => c.Label.EndsWith("まとめ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, cards.Count);
        Assert.All(cards, c => Assert.Equal(1, c.Count));
        Assert.Contains(cards, c => c.Label.StartsWith("デモライブラリ（", StringComparison.Ordinal) && c.Label.EndsWith(" › もう 1 つ） › 50_photo › @tmp › まとめ", StringComparison.Ordinal));
    }

    /// <summary>2026-11-24 ユーザー指摘「新着を整理で削除できない」: カードを選んで Delete（右クリックの「ごみ箱へ」と同じ）で、中の作品をごみ箱へ。</summary>
    [Fact]
    public async Task InboxGroupCard_DeleteKey_RecyclesTheWorksInside()
    {
        MakeInbox("30_manga");
        var shell = Shell();
        ShowInbox(shell);
        shell.SetInboxGroupingCommand.Execute("author");
        var others = shell.Items.OfType<GroupCard>().Where(c => c.Label != "架空作者").Select(c => c.Label).ToList();
        var card = shell.Items.OfType<GroupCard>().Single(c => c.Label == "架空作者");
        shell.SelectCommand.Execute(card);

        await shell.DeleteSelectedGroupsCommand.ExecuteAsync(null);

        Assert.NotEmpty(_recycleBin.Recycled);
        Assert.DoesNotContain(shell.Items.OfType<GroupCard>(), c => c.Label == "架空作者");
        Assert.Equal(others, shell.Items.OfType<GroupCard>().Select(c => c.Label).ToList()); // ほかの作者はそのまま
    }

    /// <summary>
    /// 2026-11-24 ユーザー希望「作品の整理でビュワーからも右クリックからも作者を登録できるようにもしてほしい。…入れる先の候補に対応するメディア種別の作者のフォルダを出してほしい」:
    /// 作者を登録すると、作品のメディアの対象フォルダーに「作者^名前」を作り、入れる先の先頭に出す。押すとそこへ移す。
    /// （集めるを使っていないテストでは、名前だけを聞く。名前の候補は作品の作者）
    /// </summary>
    [Fact]
    public void RegisterAuthor_MakesTheAuthorFolder_AndOffersItAsADestination() => UiThread.Run(async () =>
    {
        MakeInbox(@"30_manga\架空作者 (架空サークル)");
        var dialogs = new Dialogs { PromptAnswer = "架空作者" };
        var shell = Shell(dialogs);
        var manga = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Document); // ドキュメント（マンガ）のメディアの対象フォルダーは 30_manga（実際の設定と同じ形）
        Assert.True(await shell.SaveMediaAsync(manga.Id, new MediaEditRequest(manga.Name, manga.Icon, manga.OpenAs, manga.Extensions, [new MediaFolder(_rootId, "30_manga")], null)));
        ShowInbox(shell);
        shell.SetInboxGroupingCommand.Execute("folder");
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().First());
        var work = shell.Items.OfType<WorkRow>().First();
        shell.SelectCommand.Execute(work);
        Assert.Empty(shell.AuthorDestinations);

        await shell.RegisterAuthorCommand.ExecuteAsync(work);

        Assert.Equal("架空作者", dialogs.Asked); // 作品の作者を候補にする
        var folder = Directory.GetDirectories(_temp.Combine("E"), "作者^架空作者", SearchOption.AllDirectories).Single();
        Assert.EndsWith(@"30_manga\作者^架空作者", folder);
        var author = Assert.Single(shell.AuthorDestinations);
        Assert.Equal(DestinationKind.Author, author.Kind);
        Assert.Same(author, shell.DestinationMenu[0]); // 入れる先の先頭
        Assert.Equal("作者: " + author.Header, author.MenuHeader);

        await shell.MoveToCommand.ExecuteAsync(author);

        Assert.True(File.Exists(Path.Combine(folder, Path.GetFileName(work.Work.SourcePath))));
    });

    /// <summary>「登録して入れる」: 作者を登録して作者のフォルダーを作り、選んだうち同じ作者の作品だけを、続けてそこへ移す。集めるが作品を動かし始めるのはそのあと。</summary>
    [Fact]
    public void RegisterAuthorAndMove_PutsTheSelectedWorksOfTheAuthorIntoTheirFolder() => UiThread.Run(async () =>
    {
        var root = _library.GetRoots().Single().CurrentPath!;
        foreach (var (author, name) in new[] { ("架空の絵師", "20260102-絵_p0.jpg"), ("架空の絵師", "20260102-絵_p1.jpg"), ("架空の絵師", "20260103-別の絵.jpg"), ("ほかの絵師", "20260104-よその絵.jpg") })
        {
            Directory.CreateDirectory(Path.Combine(root, "50_photo", "@tmp", author));
            File.WriteAllBytes(Path.Combine(root, "50_photo", "@tmp", author, name), [1, 2, 3]);
        }
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell(new Dialogs { PromptAnswer = "架空の絵師" }); // 集めるを使っていないテストでは、名前だけを聞く
        var image = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Image);
        Assert.True(await shell.SaveMediaAsync(image.Id, new MediaEditRequest(image.Name, image.Icon, image.OpenAs, image.Extensions, [new MediaFolder(_rootId, "50_photo")], null)));
        _library.UpdateMediaDefinition(image.Id, image.Name, image.Icon, hidden: false);
        shell = Shell(new Dialogs { PromptAnswer = "架空の絵師" });
        ShowInbox(shell);
        shell.SetInboxGroupingCommand.Execute("folder");
        var pictures = shell.Items.OfType<GroupCard>().ToList();
        Assert.Contains(pictures, c => c.Label.Contains("架空の絵師", StringComparison.Ordinal));
        var folder = Path.Combine(root, "50_photo", "作者^架空の絵師");
        bool? movedFirst = null;
        shell.AuthorRegistered = () => movedFirst = File.Exists(Path.Combine(folder, "20260102-絵_p1.jpg"));
        shell.OpenItemCommand.Execute(pictures.First(c => c.Label.Contains("架空の絵師", StringComparison.Ordinal)));
        var post = shell.Items.OfType<WorkRow>().Single(r => r.Work.Unit == WorkUnit.Group);
        shell.SelectCommand.Execute(post);
        Assert.Equal("「架空の絵師」を登録して入れる…", shell.RegisterAndMoveText);

        await shell.RegisterAuthorAndMoveCommand.ExecuteAsync(null);

        Assert.StartsWith("「絵」を", shell.StatusText);
        Assert.Equal(["20260102-絵_p0.jpg", "20260102-絵_p1.jpg"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(root, "50_photo", "@tmp", "架空の絵師", "20260103-別の絵.jpg"))); // 選んでいない作品は残す
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == post.Work.Id); // 新着の整理から外れる
        Assert.Equal(WorkUnit.Group, _library.ListWorks().Single(w => w.Id == post.Work.Id).Unit);
        Assert.True(movedFirst);
    });

    [Fact]
    public async Task FolderMenu_OffersInbox_AndShowsItOnTheFolder()
    {
        MakeInbox("40_voice");
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(_library.GetRoots().Single().CurrentPath!)); // 2026-11-13: フォルダー画面は PC のフォルダー
        await shell.FolderLoading;

        var folder = shell.Items.OfType<FolderItem>().Single(f => f.Title == "40_voice");
        Assert.True(folder.IsHandlingInbox);
        Assert.Contains("新着の整理", folder.Subtitle);
        shell.OpenItemCommand.Execute(folder);
        await shell.FolderLoading;
        Assert.Equal("親フォルダーに従う（新着の整理）", shell.Items.OfType<FolderItem>().Single(f => f.Title == "単体").InheritedHandlingText);
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public bool ConfirmResult { get; init; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmResult;

        /// <summary>1 行の入力の答え（作者を登録の名前）。聞かれた初めの値を Asked に覚える。</summary>
        public string? PromptAnswer { get; init; }

        public string? Asked { get; private set; }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate)
        {
            Asked = initial;
            return PromptAnswer;
        }
    }
}
