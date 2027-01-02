using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// メディアの一覧の「フォルダーの階層」（2026-11-22 ユーザー希望「全てのメディア別をフォルダで分け入れるようにしてください。（エクスプローラーみたいな感じ」）。
/// フォルダーのカードに入っていき、戻る・帯の区切りで上へ戻る。ファイル名・フォルダー名はすべて架空。
/// </summary>
public sealed class FolderTreeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public FolderTreeTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")); // 2026-11-23: 作品をフォルダーへ移すテスト
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), journal);
    }

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("data", "settings.json");

    private const string BookMedia = "架空の本";

    /// <summary>架空の本（PDF）を作者のフォルダー・シリーズのフォルダーに入れ、「架空の本」のメディア（対象フォルダーは folders）を作る。</summary>
    private void Library(params string[] folders)
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        foreach (var relative in new[]
        {
            @"30_book\作者^架空A\架空の本 一.pdf",
            @"30_book\作者^架空A\シリーズ甲\架空の本 甲1.pdf",
            @"30_book\作者^架空A\シリーズ甲\架空の本 甲2.pdf",
            @"30_book\作者^架空B\架空の本 乙.pdf",
            @"30_book\架空の本 単品.pdf",
            @"35_comic\作者^架空C\架空の本 丙.pdf",
            @"10_video\架空の動画.mp4",
        })
        {
            var path = Path.Combine(rootPath, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
        }
        _library.AddRoot(rootPath);
        var root = Assert.Single(_library.GetRoots());
        _library.ScanRoot(root);
        _library.AddMediaDefinition(BookMedia, "book", MediaKind.Manga, ["pdf"],
            [.. (folders.Length == 0 ? ["30_book"] : folders).Select(f => new MediaFolder(root.Root.Id, f))], null);
    }

    private ShellViewModel Shell(Dialogs? dialogs = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), dialogs ?? new Dialogs(), settings: new ViewSettingsStore(SettingsPath));
        shell.Reload();
        shell.ColumnCount = 4;
        return shell;
    }

    /// <summary>メディア別のカードからメディアに入る。</summary>
    private static void OpenMedia(ShellViewModel shell, string name)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(c => c.Label == name));
    }

    private static GroupCard Card(ShellViewModel shell, string label) => shell.Items.OfType<GroupCard>().Single(c => c.Label == label);

    /// <summary>並んでいるもの（フォルダーは「名前/」）。</summary>
    private static string[] Shown(ShellViewModel shell) =>
        [.. shell.Items.Select(i => i is GroupCard card ? card.Label + "/" : i.Title)];

    private static string[] Crumbs(ShellViewModel shell) => [.. shell.GroupCrumbs.Select(c => c.Label)];

    /// <summary>
    /// 2026-11-27 ユーザー希望「グループ化や並び替えの設定はそのフォルダだけに限定してそれは記憶して」: フォルダーの中で変えた並べ替え・グループは
    /// そのフォルダーだけに覚える。日時などで分けると、そのフォルダーの中（下の階層も）の作品だけを並べ、戻るで上のフォルダーへ。
    /// </summary>
    [Fact]
    public void FolderView_IsRememberedOnlyForThatFolder() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);
        shell.OpenItemCommand.Execute(Card(shell, "作者^架空A"));
        Assert.Equal("並べ替え・グループは「作者^架空A」だけに覚えます", shell.ViewScopeNote);

        shell.GroupBy = GroupBy.Year;
        Assert.Equal(GroupBy.Year, shell.GroupBy);
        Assert.Equal(["架空の本 一", "架空の本 甲1", "架空の本 甲2"], shell.Works.Select(r => r.Title).Order().ToArray()); // 下の階層の作品も、このフォルダーの中だけ
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia, "作者^架空A"], Crumbs(shell));

        // 戻ると上のフォルダー（メディアのいちばん上）。そこはメディアの表示（フォルダーの階層）のまま
        shell.CloseGroupCommand.Execute(null);
        Assert.Equal(GroupBy.Tree, shell.GroupBy);
        Assert.Equal(["作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell));

        // 覚えていないほかのフォルダーもメディアの表示。並べ替えを変えると、そのフォルダーだけに覚える
        shell.OpenItemCommand.Execute(Card(shell, "作者^架空B"));
        Assert.Equal((GroupBy.Tree, false), (shell.GroupBy, shell.SortDescending));
        shell.SortDescending = true;
        shell.CloseGroupCommand.Execute(null);
        Assert.False(shell.SortDescending);

        // 入り直す・アプリを開き直しても、そのフォルダーの表示
        shell.OpenItemCommand.Execute(Card(shell, "作者^架空A"));
        Assert.Equal(GroupBy.Year, shell.GroupBy);
        var again = Shell();
        OpenMedia(again, BookMedia);
        Assert.Equal(GroupBy.Tree, again.GroupBy);
        again.OpenItemCommand.Execute(Card(again, "作者^架空B"));
        Assert.True(again.SortDescending);
        return Task.CompletedTask;
    });

    /// <summary>この画面だけに覚えた並べ方は、どこに覚えたかと「既定に戻す」を出し、戻すとはじめの形になる（ほかの画面の分は変えない）。</summary>
    [Fact]
    public void OwnView_IsNamed_AndCanBeReset() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        Assert.False(shell.HasOwnView);
        OpenMedia(shell, BookMedia);
        Assert.False(shell.HasOwnView); // まだ変えていない

        shell.SortDescending = true;
        Assert.Equal((true, $"「{BookMedia}」だけの並べ方"), (shell.HasOwnView, shell.OwnViewText));
        shell.OpenItemCommand.Execute(Card(shell, "作者^架空A"));
        Assert.False(shell.HasOwnView); // 入ったフォルダーには、まだ覚えていない
        shell.GroupBy = GroupBy.Year;
        Assert.Equal((true, "「作者^架空A」だけの並べ方"), (shell.HasOwnView, shell.OwnViewText));

        shell.ResetOwnViewCommand.Execute(null);
        Assert.Equal((false, GroupBy.Tree, true), (shell.HasOwnView, shell.GroupBy, shell.SortDescending)); // フォルダーの分だけ忘れ、メディアの並べ方になる
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia, "作者^架空A"], Crumbs(shell)); // 同じフォルダーにいる

        shell.CloseGroupCommand.Execute(null);
        Assert.True(shell.HasOwnView);
        shell.ResetOwnViewCommand.Execute(null);
        Assert.Equal((false, false), (shell.HasOwnView, shell.SortDescending));
        Assert.Equal(["作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell));

        var again = Shell(); // 忘れたことも覚えている
        OpenMedia(again, BookMedia);
        Assert.False(again.HasOwnView);
        return Task.CompletedTask;
    });

    [Fact]
    public void Media_IsBrowsedByFolders_LikeExplorer() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();

        OpenMedia(shell, BookMedia);

        // まだ表示を変えていないメディアはフォルダーの階層。対象フォルダーが 1 つなら、その中から始める（フォルダーが先）
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (shell.GroupBy, shell.GroupDisplay));
        Assert.Equal(["作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell));
        Assert.Equal(3, Card(shell, "作者^架空A").Count); // 下の階層の作品も数える
        Assert.Equal("フォルダー", Card(shell, "作者^架空A").KindLabel);
        Assert.Equal("2 フォルダー・1 件（全 5 件）", shell.CountText);
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia], Crumbs(shell));

        shell.OpenItemCommand.Execute(Card(shell, "作者^架空A"));
        Assert.Equal(["シリーズ甲/", "架空の本 一"], Shown(shell));
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia, "作者^架空A"], Crumbs(shell));
        Assert.Equal($"{BookMedia} › 作者^架空A", shell.OpenGroupLabel);

        shell.OpenItemCommand.Execute(Card(shell, "シリーズ甲"));
        Assert.Equal(["架空の本 甲1", "架空の本 甲2"], Shown(shell));
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia, "作者^架空A", "シリーズ甲"], Crumbs(shell));
        Assert.True(shell.GroupCrumbs[^1].IsCurrent);
        Assert.Equal("シリーズ甲", shell.ActiveTab.Title);
        Assert.Equal($"{ShellViewModel.MediaHubLabel} › {BookMedia} › 作者^架空A › シリーズ甲", shell.ActiveTab.Path);

        // 戻る（Backspace）は 1 つ上のフォルダー。入っていたフォルダーのカードを選ぶ
        shell.CloseGroupCommand.Execute(null);
        Assert.Equal(["シリーズ甲/", "架空の本 一"], Shown(shell));
        Assert.Same(Card(shell, "シリーズ甲"), shell.SelectedItem);

        // 帯の区切り（メディアの名前）でいちばん上へ。入っていたフォルダーへ向かうカードを選ぶ
        shell.OpenItemCommand.Execute(Card(shell, "シリーズ甲"));
        shell.GoToGroupCrumbCommand.Execute(shell.GroupCrumbs[1]);
        Assert.Equal(["作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell));
        Assert.Same(Card(shell, "作者^架空A"), shell.SelectedItem);

        // いちばん上から戻ると、メディアのカードの一覧（そのメディアのカードを選ぶ）
        shell.CloseGroupCommand.Execute(null);
        Assert.True(shell.Items.OfType<GroupCard>().All(c => c.IsMediaCard));
        Assert.Equal(BookMedia, ((GroupCard)shell.SelectedItem!).Label);
        return Task.CompletedTask;
    });

    /// <summary>
    /// 2026-11-23 ユーザー指摘「メディア別でもフォルダを下るように…エクスプローラーと程遠い」「ギャラリーのファイルをギャラリーのフォルダに移動」「フォルダを作れてホシイ」:
    /// 作品のない本物のフォルダーもカードに出して入れ、そこに新しいフォルダーを作れ、作品をフォルダーのカードへドラッグして移せる（Ctrl+Z で戻せる）。
    /// </summary>
    [Fact]
    public void EmptyFolders_NewFolder_AndDraggingWorksIntoFolders() => UiThread.Run(async () =>
    {
        Library();
        var book = _temp.Combine("E", "Library", "30_book");
        Directory.CreateDirectory(Path.Combine(book, "空のフォルダー"));
        Directory.CreateDirectory(Path.Combine(book, ".隠し"));
        var shell = Shell(new Dialogs { Answer = "新しい棚" });
        OpenMedia(shell, BookMedia);
        await shell.TreeFoldersLoading;
        Assert.Equal(["空のフォルダー/", "作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell)); // エクスプローラーの名前の順
        Assert.Equal(0, Card(shell, "空のフォルダー").Count);

        // 空のフォルダーに入っても、上へ戻されない
        shell.OpenItemCommand.Execute(Card(shell, "空のフォルダー"));
        await shell.TreeFoldersLoading;
        Assert.Empty(shell.Items);
        Assert.Equal("空のフォルダー", Crumbs(shell)[^1]);

        // 新しいフォルダー（名前を聞く）
        Assert.True(shell.CanCreateFolder);
        await shell.NewFolderCommand.ExecuteAsync(null);
        Assert.True(Directory.Exists(Path.Combine(book, "空のフォルダー", "新しい棚")));
        Assert.Equal(["新しい棚/"], Shown(shell));
        Assert.Same(Card(shell, "新しい棚"), shell.SelectedItem);

        // 作品をフォルダーのカードへ移す
        shell.CloseGroupCommand.Execute(null);
        await shell.TreeFoldersLoading;
        var single = shell.Items.OfType<WorkRow>().Single(r => r.Title == "架空の本 単品");
        var key = Card(shell, "空のフォルダー").FolderKey;
        Assert.True(shell.CanDragLibraryWorks);
        Assert.False(shell.CanDropOnTreeFolder([single], Card(shell, "空のフォルダー").FolderKey![..^@"\空のフォルダー".Length])); // 今あるフォルダーへは落とせない
        Assert.True(shell.CanDropOnTreeFolder([single], key));
        await shell.DropOnTreeFolderAsync([single], key!);
        Assert.True(File.Exists(Path.Combine(book, "空のフォルダー", "架空の本 単品.pdf")), shell.StatusText);
        Assert.Equal(["空のフォルダー/", "作者^架空A/", "作者^架空B/"], Shown(shell));
        Assert.Equal(1, Card(shell, "空のフォルダー").Count);

        // Ctrl+Z で元の場所へ
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(book, "架空の本 単品.pdf")));
        Assert.Contains("架空の本 単品", Shown(shell));
    });

    private const string VoiceMedia = "架空の音声";

    /// <summary>音声のフォルダー: 「架空の作品」は、版のフォルダーの曲が 1 曲ずつの作品に分かれたままの状態（split）か、まだ走査していない状態。</summary>
    private RootStatus VoiceLibrary(bool split)
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        void Write(string relative)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(rootPath, relative))!);
            File.WriteAllBytes(Path.Combine(rootPath, relative), [1, 2, 3]);
        }
        Write(@"6_voice\作者^架空B\別の作品\1 はじめ.wav");
        Write(@"6_voice\作者^架空B\別の作品\2 おわり.wav");
        Write(@"6_voice\作者^架空C\ほかの作品\1 はじめ.wav");
        Write(@"6_voice\作者^架空C\ほかの作品\2 おわり.wav");
        _library.AddRoot(rootPath);
        var root = Assert.Single(_library.GetRoots());
        _library.ScanRoot(root);
        string[] tracks = [@"01_SEあり\1 はじめ.wav", @"01_SEあり\2 おわり.wav", @"02_SEなし\1 はじめ.wav", @"02_SEなし\2 おわり.wav"];
        foreach (var track in tracks)
            Write(@"6_voice\架空の作品\" + track);
        if (split)
            new CatalogStore(new CatalogDatabase(_temp.Combine("data", "library.db"))).ApplyScan(root.Root.Id, [.. tracks.Select(t =>
                new WorkCandidate(@"6_voice\架空の作品\" + t, WorkUnit.File, MediaKind.Audio, Path.GetFileNameWithoutExtension(t), "前の判定", false,
                    [new CandidateAsset(@"6_voice\架空の作品\" + t, 3, DateTime.UtcNow, AssetRole.AudioTrack, 0)]))], [], DateTime.UtcNow, scope: [@"6_voice\架空の作品"]);
        _library.AddMediaDefinition(VoiceMedia, "headphones", MediaKind.Audio, ["wav"], [new MediaFolder(root.Root.Id, "6_voice")], null);
        return root;
    }

    /// <summary>
    /// 2026-12-25 ユーザー指摘「まとめてもらった音声が、またフォルダ扱いになってます」: 一覧を開いたあとで 1 作品にまとまったフォルダーは、
    /// 作品のカードだけにする（まとまる前に読んだ本物のフォルダーのカードを残さない）。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FolderThatBecameAWork_IsNotShownAsAFolderToo(bool split) => UiThread.Run(async () =>
    {
        var root = VoiceLibrary(split);
        var shell = Shell();
        OpenMedia(shell, VoiceMedia);
        await shell.TreeFoldersLoading;
        Assert.Equal(["架空の作品/", "作者^架空B/", "作者^架空C/"], Shown(shell));

        _library.ScanRoot(root);
        shell.Reload();
        await shell.TreeFoldersLoading;

        Assert.Equal(["作者^架空B/", "作者^架空C/", "架空の作品"], Shown(shell));
    });

    /// <summary>まとまる前のフォルダー（か、その下の版のフォルダー）に入っていたら、作品のあるフォルダーへ戻す。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsideAFolderThatBecameAWork_GoesUpToTheWork(bool deeper) => UiThread.Run(async () =>
    {
        var root = VoiceLibrary(split: false);
        var shell = Shell();
        OpenMedia(shell, VoiceMedia);
        await shell.TreeFoldersLoading;
        shell.OpenItemCommand.Execute(Card(shell, "架空の作品"));
        await shell.TreeFoldersLoading;
        if (deeper)
        {
            shell.OpenItemCommand.Execute(Card(shell, "01_SEあり"));
            await shell.TreeFoldersLoading;
        }
        Assert.Equal(deeper ? "01_SEあり" : "架空の作品", Crumbs(shell)[^1]);

        _library.ScanRoot(root);
        shell.Reload();
        await shell.TreeFoldersLoading;

        Assert.Equal(["作者^架空B/", "作者^架空C/", "架空の作品"], Shown(shell));
    });

    /// <summary>メディア別の区切りは、どの階層からでもメディアのカードの一覧へ戻る（1 つずつ戻らない）。</summary>
    [Fact]
    public void MediaHubCrumb_LeavesTheMediaFromAnyDepth() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);
        shell.OpenItemCommand.Execute(Card(shell, "作者^架空A"));
        shell.OpenItemCommand.Execute(Card(shell, "シリーズ甲"));

        shell.GoToGroupCrumbCommand.Execute(shell.GroupCrumbs[0]);

        Assert.True(shell.Items.OfType<GroupCard>().All(c => c.IsMediaCard));
        Assert.False(shell.IsInGroup);
        return Task.CompletedTask;
    });

    /// <summary>フォルダーのカードの右クリックは、下の階層も含めた中の作品にまとめて行う。そのあともカードを選んだまま。</summary>
    [Fact]
    public void FolderCardMenu_ActsOnAllWorksBelow() => UiThread.Run(async () =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);
        var card = Card(shell, "作者^架空A");
        shell.SelectCommand.Execute(card);

        Assert.Equal("このフォルダーの 3 件をまとめて変更", shell.GroupSelectionText);
        Assert.Equal("お気に入りに追加（3 件）", shell.FavoriteMenuText);
        // 2026-11-24: フォルダー・作者・タグと同じメニュー（CardMenu）。フォルダーの階層のカードはエクスプローラーで開ける
        shell.PrepareCardMenu(card);
        Assert.Equal("このフォルダーの 3 件をまとめて変更", shell.CardSelectionText);
        Assert.True(shell.CardCanReveal);
        Assert.True(shell.CardCanDelete);
        Assert.Equal("お気に入りに追加（3 件）", shell.FavoriteMenuText);
        await shell.ToggleFavoriteCommand.ExecuteAsync(null);

        var favorites = _library.ListWorks().Where(w => w.IsFavorite).Select(w => w.Title).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["架空の本 一", "架空の本 甲1", "架空の本 甲2"], favorites);
        Assert.Equal(["作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell));
        Assert.Equal("作者^架空A", (shell.SelectedItem as GroupCard)?.Label);

        // 作品といっしょに選んだときは、その作品も入れる
        shell.ToggleSelectCommand.Execute(shell.Items.OfType<WorkRow>().Single());
        Assert.Equal("1 フォルダーと 1 件（計 4 件）をまとめて変更", shell.GroupSelectionText);
    });

    /// <summary>検索欄に入れたら、今のフォルダーの中（下の階層も）で合う作品を平らに並べる（エクスプローラーの検索と同じ）。</summary>
    [Fact]
    public void Search_ListsMatchingWorksFlat() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);

        shell.SearchText = "甲";
        Assert.Equal(["架空の本 甲1", "架空の本 甲2"], Shown(shell));

        shell.SearchText = "";
        Assert.Equal(["作者^架空A/", "作者^架空B/", "架空の本 単品"], Shown(shell));
        return Task.CompletedTask;
    });

    /// <summary>降順はエクスプローラーと同じく、作品が先でフォルダーが後ろ（名前も逆）。</summary>
    [Fact]
    public void DescendingOrder_PutsFoldersLast() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);

        shell.SortDescendingOrderCommand.Execute(null);

        Assert.Equal(["架空の本 単品", "作者^架空B/", "作者^架空A/"], Shown(shell));
        return Task.CompletedTask;
    });

    /// <summary>対象フォルダーが 2 つあれば、いちばん上はそのフォルダーのカード。帯にもそのフォルダーが出る。</summary>
    [Fact]
    public void TwoTargetFolders_StartWithTheirCards() => UiThread.Run(() =>
    {
        Library("30_book", "35_comic");
        var shell = Shell();
        OpenMedia(shell, BookMedia);

        Assert.Equal(["30_book/", "35_comic/"], Shown(shell));
        Assert.Equal("2 フォルダー（全 6 件）", shell.CountText);

        shell.OpenItemCommand.Execute(Card(shell, "35_comic"));
        Assert.Equal(["作者^架空C/"], Shown(shell));
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia, "35_comic"], Crumbs(shell));
        shell.OpenItemCommand.Execute(Card(shell, "作者^架空C"));
        Assert.Equal([ShellViewModel.MediaHubLabel, BookMedia, "35_comic", "作者^架空C"], Crumbs(shell));

        shell.CloseGroupCommand.Execute(null);
        shell.CloseGroupCommand.Execute(null);
        Assert.Equal(["30_book/", "35_comic/"], Shown(shell));
        Assert.Equal("35_comic", (shell.SelectedItem as GroupCard)?.Label);
        return Task.CompletedTask;
    });

    /// <summary>ルート全体が対象のメディアで作品がみな 1 つのフォルダーの下にあれば、そのフォルダーから始める（「10_video」のカードだけを挟まない）。</summary>
    [Fact]
    public void WholeRootMedia_StartsWhereTheWorksAre() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();

        OpenMedia(shell, "動画");

        Assert.Equal(["架空の動画"], Shown(shell));
        return Task.CompletedTask;
    });

    /// <summary>
    /// 2026-11-22: 見せ方のメニューはなくし、フォルダーの階層はいつもフォルダーのカードに入る形（前の設定の「見出しで分ける」でも）。
    /// 右クリックで日時・年齢区分を選ぶと、そのメディアに覚える。
    /// </summary>
    [Fact]
    public void OtherGroupingsStaySelectable() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);

        shell.SetGroupDisplayCommand.Execute(GroupDisplay.Sections);
        Assert.Contains(shell.Items, i => i is GroupCard);

        shell.SetGroupByCommand.Execute(GroupBy.Year);
        Assert.Equal(GroupBy.Year, shell.GroupBy);
        Assert.All(shell.Items, i => Assert.IsType<WorkRow>(i));
        var again = Shell();
        OpenMedia(again, BookMedia);
        Assert.Equal(GroupBy.Year, again.GroupBy);
        return Task.CompletedTask;
    });

    /// <summary>
    /// 前の版の設定ファイル（版 3）は、覚えていたメディアの表示のまとめ方を 1 回だけフォルダーの階層にそろえる（ゲームも）。並べ替えなどは変えない。
    /// そのあと変えた分は覚える。
    /// </summary>
    [Fact]
    public void OldSettings_SwitchEveryMediaToTheFolderTreeOnce() => UiThread.Run(() =>
    {
        Library();
        var first = Shell();
        var audioId = first.MediaRows.Single(r => r.Name == "音声").Media.Id;
        const string gameId = "game";
        var store = new ViewSettingsStore(SettingsPath);
        store.Save(store.Load() with
        {
            ViewDefaultsVersion = 3,
            MediaViews = new()
            {
                [audioId] = new MediaViewSettings(SortBy: SortBy.Size, GroupBy: GroupBy.TopFolder),
                [gameId] = new MediaViewSettings(GroupBy: GroupBy.None, GroupDisplay: GroupDisplay.Sections),
            },
        });

        var shell = Shell();
        var saved = new ViewSettingsStore(SettingsPath).Load();
        Assert.Equal(ViewSettings.CurrentViewDefaultsVersion, saved.ViewDefaultsVersion);
        // 音声だけは、続けて平らに並べる（2027-01-02 ユーザー希望「作者別のフォルダにわけず、全て同じように出したい」）
        Assert.Equal((GroupBy.None, GroupDisplay.Folders, SortBy.Size), (saved.MediaViews![audioId].GroupBy, saved.MediaViews[audioId].GroupDisplay, saved.MediaViews[audioId].SortBy));
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (saved.MediaViews[gameId].GroupBy, saved.MediaViews[gameId].GroupDisplay));

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "音声");
        Assert.Equal(GroupBy.None, shell.GroupBy);
        shell.SetGroupByCommand.Execute(GroupBy.Age);
        var again = Shell(); // 2 回目からはそろえない
        again.SelectedNav = again.NavItems.Single(n => n.Label == "音声");
        Assert.Equal(GroupBy.Age, again.GroupBy);
        return Task.CompletedTask;
    });

    /// <summary>フォルダーのカードを新しいタブで開くと、そのタブはそのフォルダーの中。</summary>
    [Fact]
    public void FolderCard_OpensInANewTab() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        OpenMedia(shell, BookMedia);

        shell.OpenItemInNewTabCommand.Execute(Card(shell, "作者^架空A"));

        Assert.Equal(["シリーズ甲/", "架空の本 一"], Shown(shell));
        Assert.Equal("作者^架空A", shell.ActiveTab.Title);
        return Task.CompletedTask;
    });

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        /// <summary>名前を聞かれたときに返す名前（null なら取り消す）。</summary>
        public string? Answer { get; init; }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => Answer is { } answer && validate(answer) is null ? answer : null;
    }
}
