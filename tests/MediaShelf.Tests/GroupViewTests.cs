using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>v0.58.0: 一覧の少しずつの表示と、グループの見せ方（見出しで分ける・畳んで並べる・フォルダーにまとめる）。ファイル名はすべて架空。</summary>
public sealed class GroupViewTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public GroupViewTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private void Demo()
    {
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    /// <summary>動画を count 本（3 つのフォルダーに分ける）。</summary>
    private void Videos(int count)
    {
        var root = _temp.Combine("E", "Library");
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(root, $"架空の棚{i % 3}", $"架空の動画{i:D4}.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
        }
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: settings);
        if (settings is null)
            TestShell.Flat(shell); // 設定を保存するテストは、既定のまま（Flat は設定を書くため）
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.ColumnCount = 4;
        return shell;
    }

    private static int CardCount(ShellViewModel shell) => shell.Rows.OfType<CardRow>().Sum(r => r.Items.Count);

    [Fact]
    public void LargeList_ShowsFirstPage_ThenMoreOnRequest()
    {
        Videos(450);
        var shell = Shell();
        shell.GroupBy = GroupBy.None;

        Assert.Equal(450, shell.Works.Count);
        Assert.Equal(ShellViewModel.ShownPageSize, CardCount(shell));
        Assert.True(shell.HasMoreToShow);
        Assert.Equal(250, Assert.IsType<MoreRow>(shell.Rows[^1]).Remaining);
        var firstRow = shell.Rows[0];

        shell.ShowMoreCommand.Execute(null);
        Assert.Equal(400, CardCount(shell));
        Assert.Same(firstRow, shell.Rows[0]); // 前の行は残す（スクロールの位置が飛ばない）

        shell.ShowMoreCommand.Execute(null);
        Assert.Equal(450, CardCount(shell));
        Assert.False(shell.HasMoreToShow);
        Assert.DoesNotContain(shell.Rows, r => r is MoreRow);
    }

    [Fact]
    public void ShownCount_ResetsOnSearchAndNavigation_ButNotOnRefresh()
    {
        Videos(450);
        var shell = Shell();
        shell.GroupBy = GroupBy.None;
        shell.ShowMoreCommand.Execute(null);
        Assert.Equal(400, CardCount(shell));

        shell.SearchText = "架空の動画";
        Assert.Equal(ShellViewModel.ShownPageSize, CardCount(shell));

        shell.ShowMoreCommand.Execute(null);
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "動画");
        Assert.Equal(ShellViewModel.ShownPageSize, CardCount(shell));
    }

    [Fact]
    public void SelectingAnUnshownWork_ShowsUpToIt()
    {
        Videos(450);
        var shell = Shell();
        shell.GroupBy = GroupBy.None;

        shell.SelectedItem = shell.Items[300];

        Assert.Contains(shell.Rows.OfType<CardRow>(), r => r.Items.Contains(shell.Items[300]));
    }

    [Fact]
    public void GroupedList_StopsAtThePage_AndCountsOnlyOpenGroups()
    {
        Videos(450);
        var shell = Shell();
        shell.GroupBy = GroupBy.Folder; // 3 つのフォルダー × 150 本

        Assert.Equal(ShellViewModel.ShownPageSize, CardCount(shell));
        Assert.Equal(2, shell.Rows.OfType<GroupHeaderRow>().Count()); // 3 つ目の見出しは足したときに出す
        Assert.Equal(250, Assert.IsType<MoreRow>(shell.Rows[^1]).Remaining);

        shell.ShowMoreCommand.Execute(null);
        shell.ShowMoreCommand.Execute(null);
        Assert.Equal(450, CardCount(shell));
        Assert.Equal(3, shell.Rows.OfType<GroupHeaderRow>().Count());
    }

    [Fact]
    public void RemovedChoices_AreReplacedWhenLoadingOldSettings()
    {
        // v0.70.0: 「登録したフォルダー」と「見出しを畳んで並べる」をなくした。古い設定ファイルは読めて、残っている選択肢になる
        var path = Path.Combine(Path.GetTempPath(), "mediashelf-test-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                { "GroupingVersion": 1, "ViewDefaultsVersion": 1, "GroupBy": "Root", "GroupDisplay": "Collapsed", "CardSize": "Large",
                  "MediaViews": { "動画": { "CardSize": "Small", "IsGridView": true, "SortBy": "Name", "SortDescending": false, "GroupBy": "Root", "GroupDisplay": "Collapsed" } } }
                """);
            var settings = new ViewSettingsStore(path).Load();
            Assert.Equal(GroupBy.Tree, settings.GroupBy); // 2026-11-22: なくした分け方はフォルダーの階層
            Assert.Equal(GroupDisplay.Sections, settings.GroupDisplay);
            Assert.Equal(GroupBy.Tree, settings.MediaViews!["動画"].GroupBy);
            Assert.Equal(GroupDisplay.Sections, settings.MediaViews["動画"].GroupDisplay);
            Assert.Equal(CardSize.Large, settings.CardSize); // ほかの設定は消えない
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RemovedChoices_CannotBePicked()
    {
        Demo();
        var shell = Shell();
        shell.SetGroupByCommand.Execute(GroupBy.Root);
        Assert.Equal(GroupBy.Tree, shell.GroupBy);
        shell.SetGroupDisplayCommand.Execute(GroupDisplay.Collapsed);
        Assert.Equal(GroupDisplay.Sections, shell.GroupDisplay);
    }

    [Fact]
    public void FolderDisplay_ShowsGroupCards_OpenAndCloseAGroup()
    {
        Demo();
        var shell = Shell();
        shell.GroupBy = GroupBy.Kind;

        shell.GroupDisplay = GroupDisplay.Folders;

        var cards = shell.Items.Cast<GroupCard>().ToList();
        Assert.Equal(["動画", "ドキュメント", "音声", "ゲーム", "画像", "混在"], cards.Select(c => c.Label));
        Assert.Equal(shell.Works.Count, cards.Sum(c => c.Count));
        Assert.DoesNotContain(shell.Rows, r => r is GroupHeaderRow);
        Assert.False(shell.IsInGroup);
        Assert.StartsWith("6 グループ", shell.CountText);

        var audio = cards.Single(c => c.Label == "音声");
        shell.OpenItemCommand.Execute(audio);
        Assert.True(shell.IsInGroup);
        Assert.Equal("音声", shell.OpenGroupLabel);
        Assert.Equal(audio.Count, shell.Items.Count);
        Assert.All(shell.Items, i => Assert.Equal("音声", Assert.IsType<WorkRow>(i).KindLabel));

        // Backspace（グループの一覧へ）: 出てきたグループを選ぶ
        shell.GoUpCommand.Execute(null);
        Assert.False(shell.IsInGroup);
        Assert.Equal("音声", Assert.IsType<GroupCard>(shell.SelectedItem).Label);

        // v1.0.2（2026-11-06 ユーザー指摘「設定画面で←全てのグループ>動画が表示されている、タグでも出てる」）:
        // グループの帯は作品の一覧の画面だけ。設定・タグの画面へ移ると出さず、戻ればまた出す
        shell.OpenItemCommand.Execute(audio);
        Assert.True(shell.ShowGroupBar);
        var list = shell.SelectedNav;
        shell.SelectedNav = shell.NavItems.Single(n => n.IsSettings);
        Assert.False(shell.ShowGroupBar);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        Assert.False(shell.ShowGroupBar);
        shell.SelectedNav = list;
        Assert.Equal(shell.IsInGroup, shell.ShowGroupBar);

        shell.OpenItemCommand.Execute(audio);
        shell.GroupDisplay = GroupDisplay.Sections; // 見せ方を変えたら出る
        Assert.False(shell.IsInGroup);
        Assert.Contains(shell.Rows, r => r is GroupHeaderRow);
    }

    [Fact]
    public void FolderDisplay_LeavesTheGroup_WhenTheNavigationChanges()
    {
        Demo();
        var shell = Shell();
        shell.GroupBy = GroupBy.Kind;
        shell.GroupDisplay = GroupDisplay.Folders;
        shell.OpenItemCommand.Execute(shell.Items.Cast<GroupCard>().First());

        shell.SelectedNav = shell.NavItems.First(n => n.Label == "新着の整理");
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");

        Assert.False(shell.IsInGroup);
        Assert.All(shell.Items, i => Assert.IsType<GroupCard>(i));
    }

    [Fact]
    public void NoGrouping_IgnoresTheDisplayStyle()
    {
        Demo();
        var shell = Shell();
        shell.GroupDisplay = GroupDisplay.Folders;

        shell.GroupBy = GroupBy.None;

        Assert.All(shell.Items, i => Assert.IsType<WorkRow>(i));
        Assert.All(shell.Rows, r => Assert.IsType<CardRow>(r));
    }

    [Fact]
    public void GroupDisplay_IsSaved()
    {
        Demo();
        var store = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var shell = Shell(store);

        shell.SetGroupDisplayCommand.Execute(GroupDisplay.Folders);

        Assert.Equal(GroupDisplay.Folders, store.Load().GroupDisplay);
        Assert.Equal(GroupDisplay.Folders, Shell(store).GroupDisplay);
        Assert.Equal("フォルダーにまとめる", shell.GroupDisplayLabel);
    }

    [Fact]
    public void GroupCardMenu_ChangesEveryWorkInTheGroup() => UiThread.Run(async () =>
    {
        // v0.59.0: グループのカードの右クリックで、中の作品をまとめて変える
        Demo();
        var shell = Shell();
        shell.GroupBy = GroupBy.Kind;
        shell.GroupDisplay = GroupDisplay.Folders;
        var audio = shell.Items.Cast<GroupCard>().Single(c => c.Label == "音声");

        shell.ContextSelectCommand.Execute(audio);
        Assert.Equal($"このグループの {audio.Count} 件をまとめて変更", shell.GroupSelectionText);
        Assert.Equal($"お気に入りに追加（{audio.Count} 件）", shell.FavoriteMenuText);

        await shell.ToggleFavoriteCommand.ExecuteAsync(null);
        Assert.All(shell.Works.Where(w => w.KindLabel == "音声"), w => Assert.True(w.Work.IsFavorite));
        Assert.Equal("音声", Assert.IsType<GroupCard>(shell.SelectedItem).Label); // 同じグループを選び直す
        Assert.False(shell.IsInGroup);

        // Ctrl+クリックで 2 つのグループを選んで年齢区分
        shell.ToggleSelectCommand.Execute(shell.Items.Cast<GroupCard>().Single(c => c.Label == "ゲーム"));
        var targets = shell.Works.Where(w => w.KindLabel is "音声" or "ゲーム").Select(w => w.Work.Id).ToHashSet();
        var others = _library.ListWorks().Where(w => !targets.Contains(w.Id)).ToDictionary(w => w.Id, w => w.AgeRating);
        Assert.StartsWith("2 グループの", shell.GroupSelectionText);
        await shell.SetWorkAgeRatingCommand.ExecuteAsync("r15");
        Assert.All(_library.ListWorks().Where(w => targets.Contains(w.Id)), w => Assert.Equal(AgeRating.R15, w.AgeRating));
        Assert.All(_library.ListWorks().Where(w => !targets.Contains(w.Id)), w => Assert.Equal(others[w.Id], w.AgeRating)); // ほかのグループは変えない
    });

    [Fact]
    public void Xaml_GroupCardsHaveTheirOwnMenu()
    {
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        var menu = xaml[xaml.IndexOf("x:Key=\"GroupMenu\"", StringComparison.Ordinal)..];
        menu = menu[..menu.IndexOf("</ContextMenu>", StringComparison.Ordinal)];
        foreach (var command in new[] { "ToggleFavoriteCommand", "EditTagsCommand", "SetWorkAgeRatingCommand", "TagWithAiCommand" })
            Assert.Contains(command, menu);
        // 多くの作品をうっかり動かさないよう、削除・すぐ移動・名前の変更は出さない
        foreach (var command in new[] { "DeleteCommand", "MoveNowCommand", "RenameCommand" })
            Assert.DoesNotContain(command, menu);
        var card = xaml[xaml.IndexOf("DataType=\"{x:Type vm:GroupCard}\"", StringComparison.Ordinal)..];
        Assert.Contains("views:LazyMenu.Key=\"GroupMenu\"", card[..800]); // v1.4.2: 右クリックしたときに作る（LazyMenu）
        Assert.Contains("<DataTrigger Binding=\"{Binding KindLabel}\" Value=\"グループ\">", xaml); // リスト表示でも
    }

    [Fact]
    public void Xaml_OffersTheDisplayStyles_AndLoadsMoreOnScroll()
    {
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        Assert.DoesNotContain("SetGroupDisplayCommand", xaml); // 2026-11-22: 見せ方のメニューはなくした
        foreach (var removed in new[] { "Auto", "Kind", "Folder", "TopFolder" })
            Assert.DoesNotContain($"svc:GroupBy.{removed}}}", xaml);
        Assert.DoesNotContain("GroupDisplay.Collapsed", xaml); // v0.70.0 でなくした
        Assert.DoesNotContain("GroupBy.Root", xaml);
        Assert.DoesNotContain("Header=\"判定根拠\"", xaml);
        Assert.DoesNotContain("前の名前", xaml);
        Assert.Contains("DataType=\"{x:Type vm:GroupCard}\"", xaml);
        Assert.Contains("DataType=\"{x:Type vm:MoreRow}\"", xaml);
        Assert.Equal(3, xaml.Split("ScrollViewer.ScrollChanged=\"OnGalleryScrollChanged\"").Length - 1); // カードとリストと投稿（v1.15.0 ファンサイト）
        Assert.Contains("x:Name=\"GroupBar\"", xaml);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }

    // ---- v0.69.0（2026-11-05 ユーザー希望）: 既定は「おまかせ」＋「フォルダーにまとめる」、「すべて」はメディアのカード、タグはカード ----

    [Fact]
    public void Defaults_AreAutoAndFolders_AndAllShowsOneCardPerMedia()
    {
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs()); // 既定のまま
        shell.Reload();

        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (shell.GroupBy, shell.GroupDisplay)); // 2026-11-22: 既定はフォルダーの階層
        Assert.Equal("メディア別", shell.SelectedNav.Label);
        var cards = shell.Items.Cast<GroupCard>().ToList();
        Assert.All(cards, c => Assert.True(c.IsMediaCard));
        var mediaNames = shell.NavItems.Where(n => n.IsMedia && !n.Media!.Hidden).Select(n => n.Label).ToList();
        Assert.Equal(mediaNames.Where(name => cards.Any(c => c.Label == name)), cards.Where(c => c.Label != ShellViewModel.OtherMediaLabel).Select(c => c.Label));
        Assert.Equal("メディア", cards[0].KindLabel);
        // カードの数は、そのメディアの画面の作品の数と同じ
        foreach (var card in cards.Where(c => c.Label != ShellViewModel.OtherMediaLabel))
        {
            var media = shell.NavItems.Single(n => n.IsMedia && n.Label == card.Label);
            Assert.Equal(shell.Works.Count(r => media.Filter!(r.Work)), card.Count);
        }
    }

    /// <summary>2026-11-14 ユーザー希望「パンくずリストの各地点をタップして戻れるように」: 帯の一番上を押すと、グループの中から一度に戻る。</summary>
    [Fact]
    public void GroupCrumbs_ListEveryLevel_AndTheFirstGoesBackToTheMediaCards()
    {
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        Assert.Empty(shell.GroupCrumbs);
        shell.OpenItemCommand.Execute(shell.Items.Cast<GroupCard>().First(c => c.Label == "動画"));
        var group = shell.Items.Cast<GroupCard>().First();
        shell.OpenItemCommand.Execute(group);

        var crumbs = shell.GroupCrumbs;
        Assert.Equal(["メディア別", "動画", group.Title], crumbs.Select(c => c.Label));
        Assert.Equal([false, false, true], crumbs.Select(c => c.IsCurrent));

        shell.GoToGroupCrumbCommand.Execute(crumbs[1]);
        Assert.Equal(["メディア別", "動画"], shell.GroupCrumbs.Select(c => c.Label));
        Assert.Equal(group.Label, ((GroupCard)shell.SelectedItem!).Label);

        shell.OpenItemCommand.Execute(group);
        shell.GoToGroupCrumbCommand.Execute(shell.GroupCrumbs[0]);
        Assert.False(shell.IsInGroup);
        Assert.Empty(shell.GroupCrumbs);
        Assert.Equal("動画", ((GroupCard)shell.SelectedItem!).Label);
    }

    [Fact]
    public void AllMediaCard_OpensLikeTheMediaPage_ThenAGroup_AndBackspaceGoesBackOneLevelAtATime()
    {
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        var video = shell.Items.Cast<GroupCard>().First(c => c.Label == "動画");

        shell.OpenItemCommand.Execute(video);

        Assert.True(shell.IsInGroup);
        Assert.Equal("動画", shell.OpenGroupLabel);
        Assert.Equal("メディア別", shell.GroupCrumbText);
        Assert.Equal(video.Count, shell.Works.Count);
        // メディアの画面と同じ: フォルダーの階層のカード（2026-11-22。それまではおまかせでまとめたカード）
        var mediaNav = shell.NavItems.Single(n => n.IsMedia && n.Label == "動画");
        var groups = shell.Items.Cast<GroupCard>().ToList();
        Assert.All(groups, g => Assert.True(g.IsTreeFolder));
        shell.OpenItemCommand.Execute(groups[0]);
        Assert.Equal($"動画 › {groups[0].Title}", shell.OpenGroupLabel);
        Assert.Contains(shell.Items, i => i is WorkRow);
        Assert.All(shell.Items, i => Assert.True(i is WorkRow row ? mediaNav.Filter!(row.Work) : ((GroupCard)i).IsTreeFolder));

        shell.GoUpCommand.Execute(null);
        Assert.Equal("動画", shell.OpenGroupLabel);
        Assert.Equal(groups[0].Label, ((GroupCard)shell.SelectedItem!).Label);
        shell.GoUpCommand.Execute(null);
        Assert.False(shell.IsInGroup);
        Assert.Equal("動画", ((GroupCard)shell.SelectedItem!).Label);

        // 別の項目へ移ったら、カードからも出る
        shell.OpenItemCommand.Execute(shell.Items.Cast<GroupCard>().First(c => c.Label == "動画"));
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "新着の整理");
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        Assert.False(shell.IsInGroup);
        Assert.All(shell.Items, i => Assert.True(((GroupCard)i).IsMediaCard));
    }

    [Fact]
    public void AllMediaCards_WhateverTheGrouping()
    {
        // 2026-11-11 ユーザー希望「メディア画面ではまず登録したメディアでフォルダ分けしてください」: グループ・見せ方によらず、まずメディアのカード
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        shell.GroupBy = GroupBy.None;
        shell.GroupDisplay = GroupDisplay.Sections;
        Assert.All(shell.Items, i => Assert.True(((GroupCard)i).IsMediaCard));

        shell.OpenItemCommand.Execute(shell.Items.Cast<GroupCard>().First(c => c.Label == "動画"));
        // 入ると、そのメディアの表示。まだ変えていないメディアはフォルダーの階層（2026-11-22 ユーザー希望「全てのメディア別をフォルダで分け入れるように」）
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (shell.GroupBy, shell.GroupDisplay));
        Assert.All(shell.Items, i => Assert.True(i is WorkRow || ((GroupCard)i).IsTreeFolder));
        shell.SetGroupByCommand.Execute(GroupBy.None); // 中でまとめないにすれば、そのメディアの作品が並ぶ
        Assert.All(shell.Items, i => Assert.IsType<WorkRow>(i));
    }

    /// <summary>2026-11-11 ユーザー希望「現在開いている画面に表示されてるメディアを対象に」: 再走査の範囲は今の画面で決まる。</summary>
    [Fact]
    public void Rescan_FollowsTheScreen()
    {
        var demo = DemoLibrary.Create(_temp.Combine("E"));
        DemoLibrary.AddAuthorFolders(demo); // 架空作家G・H の「作者^名前」のフォルダー
        _library.AddRoot(demo);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        Assert.True(shell.ShowRescanMedia);
        Assert.StartsWith("すべての登録フォルダー", shell.RescanMediaToolTip); // メディア別の一番上
        shell.SelectedNav = shell.NavItems.Single(n => n.IsHome);
        Assert.StartsWith("すべての登録フォルダー", shell.RescanMediaToolTip);
        shell.OpenAuthorByName("架空作家G");
        Assert.StartsWith("作者「架空作家G」のフォルダーだけ", shell.RescanMediaToolTip);
        Assert.Contains("作者^架空作家G", shell.RescanMediaToolTip);
        Assert.DoesNotContain("架空作家H", shell.RescanMediaToolTip);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        Assert.StartsWith("すべての作者のフォルダーだけ", shell.RescanMediaToolTip);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        Assert.False(shell.ShowRescanMedia); // タグの一覧は作品のフォルダーと結びつかない
    }

    /// <summary>2026-11-21 ユーザー希望「新着の整理で走査できるようにしてほしい」: 新着の整理の画面では、新着の整理のフォルダーだけを走査し直す。</summary>
    [Fact]
    public void Rescan_OnTheInbox_ReadsOnlyTheInboxFolders() => UiThread.Run(async () =>
    {
        var demo = DemoLibrary.Create(_temp.Combine("E"));
        _library.AddRoot(demo);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        var before = _library.ListWorks().Count;

        // まだ作品のない @tmp（ルートのすぐ下）に新しい動画。ほかの場所にも足すが、そちらは読まない
        Directory.CreateDirectory(Path.Combine(demo, "@tmp"));
        File.WriteAllBytes(Path.Combine(demo, "@tmp", "新しく入った架空の動画.mp4"), new byte[64]);
        File.WriteAllBytes(Path.Combine(demo, "10_video", "あとで足した架空の動画.mp4"), new byte[64]);

        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        Assert.True(shell.ShowRescanMedia);
        Assert.StartsWith("新着の整理のフォルダー", shell.RescanMediaToolTip);
        await shell.RescanMediaCommand.ExecuteAsync(null);

        var works = _library.ListWorks();
        Assert.Equal(before + 1, works.Count);
        var added = Assert.Single(works, w => w.SourcePath.EndsWith("新しく入った架空の動画.mp4", StringComparison.Ordinal));
        Assert.Equal(FolderHandling.Inbox, added.Policy.Handling);
        Assert.DoesNotContain(works, w => w.SourcePath.EndsWith("あとで足した架空の動画.mp4", StringComparison.Ordinal));
        Assert.Contains(shell.Works, r => r.Work.Id == added.Id); // 新着の整理の一覧に出る
    });

    /// <summary>2026-11-11 ユーザー希望「サイズは各画面で別々にしてほしい」。</summary>
    [Fact]
    public void CardSize_IsRememberedPerScreen()
    {
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        var first = shell.CardSize;
        Assert.NotEqual(CardSize.Small, first);
        shell.SetCardSizeCommand.Execute(CardSize.Small);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        Assert.Equal(first, shell.CardSize); // まだ変えていない画面は前の既定のまま
        shell.SetCardSizeCommand.Execute(CardSize.Large);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        Assert.Equal(CardSize.Small, shell.CardSize);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        Assert.Equal(CardSize.Large, shell.CardSize);
    }

    [Fact]
    public void MediaCardMenu_ChangesEveryWorkInThatMedia() => UiThread.Run(async () =>
    {
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        shell.Reload();
        var video = shell.Items.Cast<GroupCard>().First(c => c.Label == "動画");
        shell.ContextSelectCommand.Execute(video);
        Assert.Equal($"このグループの {video.Count} 件をまとめて変更", shell.GroupSelectionText);

        await shell.ToggleFavoriteCommand.ExecuteAsync(null);

        var mediaNav = shell.NavItems.Single(n => n.IsMedia && n.Label == "動画");
        var all = _library.ListWorks();
        Assert.All(all.Where(mediaNav.Filter!), w => Assert.True(w.IsFavorite));
        Assert.All(all.Where(w => !mediaNav.Filter!(w)), w => Assert.False(w.IsFavorite));
        Assert.Equal("動画", Assert.IsType<GroupCard>(shell.SelectedItem).Label); // 同じメディアのカードを選び直す
    });

    [Fact]
    public void OldSettings_AreSetToAutoAndFolders_Once_ThenAChoiceIsKept()
    {
        var path = _temp.WriteFile(@"data\settings.json",
            """{ "GroupingVersion": 1, "GroupBy": "Kind", "GroupDisplay": "Sections", "MediaViews": { "m1": { "GroupBy": "Folder", "GroupDisplay": "Collapsed", "CardSize": "Large" } } }""");
        var store = new ViewSettingsStore(path);

        var loaded = store.Load();

        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders), (loaded.GroupBy, loaded.GroupDisplay)); // 2026-11-22: おまかせはフォルダーの階層
        Assert.Equal((GroupBy.Tree, GroupDisplay.Folders, CardSize.Large), (loaded.MediaViews!["m1"].GroupBy, loaded.MediaViews["m1"].GroupDisplay, loaded.MediaViews["m1"].CardSize));
        store.Save(loaded with { GroupDisplay = GroupDisplay.Sections });
        Assert.Equal(GroupDisplay.Sections, store.Load().GroupDisplay); // 一度そろえたあとの変更は覚える
    }

    [Fact]
    public void TagPage_ShowsCardsWithACoverWork_AndPagesThem()
    {
        Demo();
        var shell = Shell();
        var works = _library.ListWorks();
        _library.SetWorkTags(works[0], ["表紙のタグ"]);
        _library.SetWorkTags(works[1], ["表紙のタグ"]);
        shell.Reload();

        var tag = shell.TagItems.Single(t => t.Name == "表紙のタグ");
        Assert.NotNull(tag.Cover);
        Assert.Contains(tag.Cover!.Work.Id, new[] { works[0].Id, works[1].Id });
        Assert.Equal("2 件", tag.CardSubtitle);
        Assert.False(shell.HasMoreTags);

        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        var page = xaml[xaml.IndexOf("ItemsSource=\"{Binding VisibleTagItems}\"", StringComparison.Ordinal)..];
        page = page[..page.IndexOf("</ScrollViewer>", StringComparison.Ordinal)];
        Assert.Contains("<WrapPanel />", page); // 横長の行ではなくカード
        Assert.Contains("Cover.Thumbnail", page);
        Assert.Contains("ShowTagWorksCommand", page);
    }

    // ---- v0.72.0（2026-11-05 ユーザー希望）: 「すべて」に隠したメディアを出さない、グループの表紙は 4 件まで並べる ----

    [Fact]
    public void All_LeavesOutWorksOnlyInHiddenMedia_AndOtherIsOnlyWorksInNoMedia()
    {
        Demo();
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs()); // 既定（画像・ゲームは隠す）
        shell.Reload();
        Assert.Contains(shell.MediaRows, r => r.Media.Hidden);

        Assert.DoesNotContain(shell.Works, w => w.Kind is MediaKind.Game or MediaKind.Image);
        var mediaNavs = shell.NavItems.Where(n => n.IsMedia).ToList(); // 隠したメディアも
        var inNoMedia = shell.Works.Count(w => !mediaNavs.Any(n => n.Filter!(w.Work)));
        var other = shell.Items.Cast<GroupCard>().SingleOrDefault(c => c.Label == ShellViewModel.OtherMediaLabel);
        Assert.Equal(inNoMedia, other?.Count ?? 0);
        var shown = shell.Works.Count;

        TestShell.ShowAllMedia(shell); // 出すと「すべて」にも並ぶ
        Assert.True(shell.Works.Count > shown);
        Assert.Contains(shell.Works, w => w.Kind == MediaKind.Game);
    }

    [Fact]
    public void NavItems_KeepTheirIcons()
    {
        var shell = Shell();
        Assert.Equal("", shell.NavItems.Single(n => n.Label == "メディア別").Glyph); // v0.72.0 で一度消した
        Assert.All(shell.NavItems.Where(n => n.Host is null), n => Assert.NotEqual("", n.Glyph));
    }

    [Fact]
    public void GroupCards_ShowUpToFourCovers()
    {
        Videos(15); // 3 つのフォルダー × 5 本
        var shell = Shell();
        shell.GroupBy = GroupBy.Folder;
        shell.GroupDisplay = GroupDisplay.Folders;

        var card = shell.Items.Cast<GroupCard>().First();
        Assert.Equal(4, card.Covers.Count);
        Assert.True(card.IsMosaic);
        Assert.Same(card.Cover, card.Covers[0]);
        Assert.False(new GroupCard("1 件", 1, 0, null, card.Cover).IsMosaic); // 1 件なら今までどおり 1 枚の表紙
    }
}
