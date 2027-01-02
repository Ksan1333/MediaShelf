using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>タグとお気に入り、絞り込みバー（§5.3）。</summary>
public sealed class TagTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly CatalogStore _store;

    public TagTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title.Contains(title, StringComparison.Ordinal));

    private ShellViewModel Shell(IDialogService? dialogs = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs ?? new TagDialogs(null)));
        shell.Reload();
        return shell;
    }

    [Theory]
    [InlineData("原作：東方", "原作:東方")]
    [InlineData("  ジャンル :  甘々 ", "ジャンル:甘々")]
    [InlineData("ＡＢＣ　ｄｅｆ", "ABC def")]
    public void Clean_NormalizesWidthSpacesAndColon(string input, string expected) =>
        Assert.Equal(expected, TagNames.Clean(input));

    [Fact]
    public void Key_TreatsCaseAndWidthAsSame()
    {
        Assert.Equal(TagNames.Key("Touhou"), TagNames.Key("ＴＯＵＨＯＵ"));
        Assert.Equal(TagNames.Key("原作:東方"), TagNames.Key("原作 ： 東方"));
        Assert.NotEqual(TagNames.Key("原作:東方"), TagNames.Key("東方"));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData(":東方", true)]
    [InlineData("原作:", true)]
    [InlineData("a\u0001b", true)]
    [InlineData("原作:東方", false)]
    [InlineData("お気に入りの声", false)]
    public void Validate_RejectsEmptyHalfAxisAndControlChars(string name, bool invalid) =>
        Assert.Equal(invalid, TagNames.Validate(name) is not null);

    [Fact]
    public void Validate_RejectsTooLong() =>
        Assert.NotNull(TagNames.Validate(new string('あ', TagNames.MaxLength + 1)));

    [Fact]
    public void Split_UsesCommasAndJapaneseCommas() =>
        Assert.Equal(["原作:東方", "甘々", "SF"], TagNames.Split("原作:東方、甘々, ,ＳＦ"));

    [Fact]
    public void Axis_IsTheTextBeforeTheColon()
    {
        Assert.Equal("原作", TagNames.Axis("原作:東方"));
        Assert.Null(TagNames.Axis("甘々"));
    }

    [Fact]
    public void Tags_AreSaved_MergedBySpelling_AndUnusedTagsRemoved()
    {
        var a = Work("夜明けの記録");
        var b = Work("架空の旅行記");

        Assert.Null(_library.SetWorkTags(a, ["原作:東方", "ＳＦ"]));
        Assert.Null(_library.SetWorkTags(b, ["原作 ： 東方", "sf", "旅行"]));

        // 表記の揺れは最初の表記の 1 つのタグになる
        Assert.Equal(["SF", "原作:東方"], Work("夜明けの記録").Tags.Order(StringComparer.Ordinal));
        Assert.Equal(["SF", "原作:東方", "旅行"], Work("架空の旅行記").Tags.Order(StringComparer.Ordinal));
        Assert.Equal([("SF", 2), ("原作:東方", 2), ("旅行", 1)], _library.GetTags().OrderBy(t => t.Name, StringComparer.Ordinal));

        Assert.Null(_library.SetWorkTags(b, []));
        Assert.Empty(Work("架空の旅行記").Tags);
        Assert.DoesNotContain(_library.GetTags(), t => t.Name == "旅行");
        Assert.Equal(2, _library.GetTags().Count);
    }

    [Fact]
    public void InvalidTag_IsRejected_AndNothingChanges()
    {
        var a = Work("夜明けの記録");
        _library.SetWorkTags(a, ["SF"]);

        Assert.NotNull(_library.SetWorkTags(a, ["SF", "原作:"]));
        Assert.Equal(["SF"], Work("夜明けの記録").Tags);
    }

    [Fact]
    public void Favorite_IsSavedAndCleared()
    {
        _library.SetFavorite([Work("夜明けの記録"), Work("架空の旅行記")], true);
        Assert.True(Work("夜明けの記録").IsFavorite);
        Assert.True(Work("架空の旅行記").IsFavorite);
        Assert.False(Work("架空の朗読").IsFavorite);

        _library.SetFavorite([Work("夜明けの記録")], false);
        Assert.False(Work("夜明けの記録").IsFavorite);
        Assert.True(Work("架空の旅行記").IsFavorite);
    }

    [Fact]
    public void TagCandidates_ComeFromTheName_AndDisappearOnceAdded()
    {
        // 「@ジャンル^ほのぼの」フォルダーの作品は、名前からタグ候補を読み取る（P21 ではない一般のタグ）
        var work = Work("架空の弾幕");
        var candidates = work.TagCandidates.ToList();
        Assert.NotEmpty(candidates);

        _library.SetWorkTags(work, [candidates[0]]);
        Assert.DoesNotContain(Work("架空の弾幕").TagCandidates, c => TagNames.Key(c) == TagNames.Key(candidates[0]));
    }

    [Fact]
    public async Task WorkMenu_TogglesFavorite_AndFiltersByFavorites()
    {
        var shell = Shell();
        var row = shell.Works.Single(w => w.Title.Contains("夜明けの記録", StringComparison.Ordinal));

        await shell.ToggleFavoriteCommand.ExecuteAsync(row);
        Assert.True(Work("夜明けの記録").IsFavorite);
        Assert.Equal("★", shell.Works.Single(w => w.Title.Contains("夜明けの記録", StringComparison.Ordinal)).FavoriteMark);

        shell.ToggleFavoritesOnlyCommand.Execute(null);
        Assert.Single(shell.Works);
        Assert.True(shell.HasActiveFilter);

        shell.ClearFiltersCommand.Execute(null);
        Assert.True(shell.Works.Count > 1);
        Assert.False(shell.HasActiveFilter);

        await shell.ToggleFavoriteCommand.ExecuteAsync(shell.Works.Single(w => w.Title.Contains("夜明けの記録", StringComparison.Ordinal)));
        Assert.False(Work("夜明けの記録").IsFavorite);
    }

    [Fact]
    public async Task WorkMenu_EditsTags_WithCandidatesAndExistingTags()
    {
        _library.SetWorkTags(Work("架空の旅行記"), ["旅行"]);
        var dialogs = new TagDialogs(["原作:東方", "旅行"]);
        var shell = Shell(dialogs);
        var row = shell.Works.Single(w => w.Title.Contains("架空の弾幕", StringComparison.Ordinal));

        await shell.EditTagsCommand.ExecuteAsync(row);

        Assert.Equal(row.Work.TagCandidates, dialogs.Request!.Candidates);
        Assert.Equal([new TagCount("旅行", 1)], dialogs.Request.Existing);
        Assert.Empty(dialogs.Request.Partial);
        Assert.Equal(["原作:東方", "旅行"], Work("架空の弾幕").Tags.Order(StringComparer.Ordinal));
        Assert.Contains(shell.TagFilters, t => t.Name == "旅行" && t.Count == 2);
    }

    [Fact]
    public void Search_FindsTags()
    {
        _library.SetWorkTags(Work("架空の旅行記"), ["お気に入りの声"]);
        var shell = Shell();

        shell.SearchText = "気に入りの";

        Assert.Equal("架空の旅行記", Assert.Single(shell.Works).Title);
    }

    [Fact]
    public void Search_IgnoresWidthAndCase()
    {
        var shell = Shell();
        shell.SearchText = "ＡＢＣｄｅｆ１２３"; // 名前の ID は abcDEF12345
        Assert.Equal("架空の旅行記", Assert.Single(shell.Works).Title);
        shell.SearchText = "ｱﾆﾒ -"; // 半角カナは全角にそろえる（「架空アニメ - 01」「- 02」）
        Assert.Equal(2, shell.Works.Count);
    }
    [Fact]
    public void TagFilter_IncludeAndOr_AndExclude()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF", "声"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["SF"]);
        _library.SetWorkTags(Work("架空の朗読"), ["声"]);
        var shell = Shell();
        string[] Titles() => shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal).ToArray();
        TagFilterRow Tag(string name) => shell.TagFilters.Single(t => t.Name == name);

        shell.CycleTagFilterCommand.Execute(Tag("SF"));
        Assert.Equal(["夜明けの記録", "架空の旅行記"], Titles());
        Assert.False(shell.ShowTagMatch);

        // すべて含む（AND）
        shell.CycleTagFilterCommand.Execute(Tag("声"));
        Assert.True(shell.ShowTagMatch);
        Assert.Equal(["夜明けの記録"], Titles());

        // どれかを含む（OR）
        shell.ToggleTagMatchCommand.Execute(null);
        Assert.Equal(["夜明けの記録", "架空の旅行記", "架空の朗読"], Titles());

        // 「声」を除く
        shell.CycleTagFilterCommand.Execute(Tag("声"));
        Assert.Equal(TagFilterState.Exclude, Tag("声").State);
        Assert.Equal(["架空の旅行記"], Titles());
        Assert.Equal(["＋ SF", "－ 声"], shell.ActiveTagFilters.Select(t => t.ChipText));

        // × で外す
        shell.RemoveTagFilterCommand.Execute(Tag("SF"));
        Assert.DoesNotContain(Titles(), t => t == "夜明けの記録" || t == "架空の朗読");
        Assert.Contains("架空のまんが 第1巻", Titles());
    }

    /// <summary>
    /// 2026-11-13 ユーザー希望「タグボタンは消して検索できるようにしよう。検索するときは予測変換でタグ一覧を出してみてほしい。２文字以上入力で出す」:
    /// 検索欄に 2 文字以上でタグの候補（前方一致が先）。選ぶと「含む」の札にして検索欄を空にし、「除く」も選べる。札を押すと含む ⇔ 除く。
    /// </summary>
    [Fact]
    public void Search_SuggestsTags_FromTwoCharacters()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF", "宇宙SF"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["SF", "旅行"]);
        var shell = Shell();
        Assert.True(shell.ShowGalleryFilterBar);

        shell.SearchText = "s";
        Assert.False(shell.HasTagSuggestions); // 1 文字では出さない

        shell.SearchText = "ｓｆ";
        Assert.Equal(["SF", "宇宙SF"], shell.TagSuggestions.Select(t => t.Name)); // 前方一致が先

        shell.PickTagSuggestionCommand.Execute(shell.TagSuggestions[0]);
        Assert.Equal("", shell.SearchText);
        Assert.False(shell.HasTagSuggestions);
        Assert.Equal(["＋ SF"], shell.ActiveTagFilters.Select(t => t.ChipText));
        Assert.Equal(["夜明けの記録", "架空の旅行記"], shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal));

        shell.SearchText = "旅行";
        Assert.Equal(["旅行"], shell.TagSuggestions.Select(t => t.Name));
        shell.ExcludeTagSuggestionCommand.Execute(shell.TagSuggestions[0]);
        Assert.Equal(["夜明けの記録"], shell.Works.Select(w => w.Title));

        shell.SearchText = "sf";
        Assert.Equal(["宇宙SF"], shell.TagSuggestions.Select(t => t.Name)); // 指定済みのタグは出さない
        shell.SearchText = "";

        shell.ToggleTagFilterStateCommand.Execute(shell.ActiveTagFilters[0]); // 札を押すと 含む → 除く
        Assert.Equal(["－ SF", "－ 旅行"], shell.ActiveTagFilters.Select(t => t.ChipText));
    }

    /// <summary>2026-11-13 ユーザー希望「整理画面では検索お気に入りのみ年齢区分タグメディアいらないです」で外していたが、
    /// 2026-12-23「ギャラリー画面はすべて似た操作をしたい。新着の整理もね」で、ほかの一覧と同じ検索と絞り込みに戻した（条件の段は、絞り込むまで出さない）。</summary>
    [Fact]
    public void InboxScreen_FiltersAndSearches_LikeTheOtherGalleries()
    {
        var shell = Shell();
        shell.SearchText = "存在しない作品名";
        Assert.Empty(shell.Works);

        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        Assert.True(shell.ShowGalleryFilterBar);
        Assert.True(shell.CanFilterView);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "要確認");
        Assert.True(shell.ShowGalleryFilterBar);
        Assert.Empty(shell.Works); // 検索は、移った先でも効く
        shell.SearchText = "";
        var waiting = Assert.Single(shell.Works).Title;
        shell.SearchText = waiting;
        Assert.Equal(waiting, Assert.Single(shell.Works).Title);
        shell.SearchText = "存在しない作品名";
        Assert.Empty(shell.Works);
    }

    /// <summary>2026-11-13 ユーザー希望「タグ別でもお気に入りのみ、年齢区分、メディアを出してほしい」: 合う作品のあるタグだけ、合う作品の数で出す。</summary>
    [Fact]
    public async Task TagsPage_FavoritesOnly_CountsOnlyFavoriteWorks()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF", "声"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["SF"]);
        _library.SetFavorite([Work("夜明けの記録")], true);
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        int CountOf(string name) => shell.VisibleTagItems.Single(t => t.Name == name).Info.Count;
        Assert.Equal(2, CountOf("SF"));

        shell.ToggleFavoritesOnlyCommand.Execute(null);
        await shell.WhenTagsFiltered();
        Assert.True(shell.HasWorkFilter);
        Assert.Equal(1, CountOf("SF"));
        Assert.Equal(1, CountOf("声"));
        Assert.All(shell.VisibleTagItems, t => Assert.True(t.Info.Count > 0));

        shell.ClearFiltersCommand.Execute(null);
        Assert.Equal(2, CountOf("SF"));
    }

    [Fact]
    public void TagFilter_IsKeptAcrossReload()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        var shell = Shell();
        shell.IncludeTag("ｓｆ");
        Assert.Single(shell.Works);

        shell.Reload();

        Assert.Equal(TagFilterState.Include, shell.TagFilters.Single().State);
        Assert.Single(shell.Works);
    }

    [Fact]
    public void AgeFilter_HidesRatings()
    {
        _library.SetWorkAgeRating(Work("夜明けの記録"), AgeRating.R18);
        var shell = Shell();
        var all = shell.Works.Count;

        shell.ShowR18 = false;
        Assert.Equal(all - 1, shell.Works.Count);
        Assert.Equal("年齢区分: 未分類・一般・R15", shell.AgeFilterLabel);
        Assert.True(shell.IsAgeFiltered);

        shell.ShowR18 = true;
        shell.ShowUnrated = false;
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);
    }

    // ---- タグの管理（名前の変更・統合と別名・削除） ----

    private TagInfo Info(string name) => _library.GetTagInfos().Single(t => t.Name == name);

    [Fact]
    public void Merge_MovesWorks_AndKeepsTheOldNameAsAlias()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["ジャンル:SF", "SF"]);

        Assert.Null(_library.MergeTag(Info("SF"), "ジャンル：ＳＦ"));

        Assert.Equal(["ジャンル:SF"], Work("夜明けの記録").Tags);
        Assert.Equal(["ジャンル:SF"], Work("架空の旅行記").Tags);
        var merged = Assert.Single(_library.GetTagInfos());
        Assert.Equal(("ジャンル:SF", 2), (merged.Name, merged.Count));
        Assert.Equal(["SF"], merged.Aliases);

        // 別名で付けても統合先のタグになる（表記の揺れも同じ）
        _library.SetWorkTags(Work("架空の朗読"), ["ｓｆ"]);
        Assert.Equal(["ジャンル:SF"], Work("架空の朗読").Tags);
    }

    [Fact]
    public void Merge_CarriesAliasesOfTheSource_AndRejectsUnknownTarget()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["A", "B", "C"]);
        _library.MergeTag(Info("A"), "B");
        Assert.NotNull(_library.MergeTag(Info("B"), "存在しないタグ"));
        Assert.NotNull(_library.MergeTag(Info("B"), "b"));

        _library.MergeTag(Info("B"), "C");

        Assert.Equal(["A", "B"], Info("C").Aliases.Order(StringComparer.Ordinal));
        Assert.Equal(["C"], Work("夜明けの記録").Tags);
    }

    [Fact]
    public void Rename_ChangesTheTag_ButNotIntoAnotherTagOrAlias()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["東方", "SF", "旧名"]);
        _library.MergeTag(Info("旧名"), "SF");

        Assert.Null(_library.RenameTag(Info("東方"), "原作 : 東方"));
        Assert.Contains("原作:東方", Work("夜明けの記録").Tags);
        Assert.NotNull(_library.RenameTag(Info("原作:東方"), "sf"));
        Assert.NotNull(_library.RenameTag(Info("原作:東方"), "旧名"));
        Assert.NotNull(_library.RenameTag(Info("原作:東方"), "原作:"));

        // 自分の別名への変更は、その別名を外して名前にする
        Assert.Null(_library.RenameTag(Info("SF"), "旧名"));
        Assert.Empty(Info("旧名").Aliases);
    }

    [Fact]
    public void Delete_RemovesTagFromAllWorks_AndRemovingAliasesDropsUnusedTag()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF", "旅行"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["SF"]);
        _library.DeleteTag(Info("SF"));
        Assert.Equal(["旅行"], Work("夜明けの記録").Tags);
        Assert.Empty(Work("架空の旅行記").Tags);

        // 別名だけが残ったタグは 0 件で出し、別名を外すと消える
        _library.SetWorkTags(Work("架空の朗読"), ["声"]);
        _library.MergeTag(Info("声"), "旅行");
        _library.SetWorkTags(Work("夜明けの記録"), []);
        _library.SetWorkTags(Work("架空の朗読"), []);
        Assert.Equal(0, Info("旅行").Count);
        _library.RemoveTagAliases(Info("旅行"));
        Assert.Empty(_library.GetTagInfos());
    }

    [Fact]
    public void BulkTags_AddToAll_KeepOrRemovePartial()
    {
        var a = Work("夜明けの記録");
        var b = Work("架空の旅行記");
        _library.SetWorkTags(a, ["共通", "Aだけ"]);
        _library.SetWorkTags(b, ["共通", "Bだけ"]);

        // 「共通」を外して「新規」を全部に付け、「Aだけ」は残し「Bだけ」は外す
        Assert.Null(_library.SetTagsForWorks([Work("夜明けの記録"), Work("架空の旅行記")], ["新規"], ["Aだけ"]));

        Assert.Equal(["Aだけ", "新規"], Work("夜明けの記録").Tags.Order(StringComparer.Ordinal));
        Assert.Equal(["新規"], Work("架空の旅行記").Tags);
        Assert.NotNull(_library.SetTagsForWorks([Work("夜明けの記録")], [":だめ"], []));
    }

    // ---- 複数選択とまとめた編集 ----

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.Single(w => w.Title.Contains(title, StringComparison.Ordinal));

    [Fact]
    public void CtrlAndShiftClick_SelectSeveral_AndPlainClickResets()
    {
        var shell = Shell();
        shell.SelectCommand.Execute(shell.Works[0]);
        shell.ToggleSelectCommand.Execute(shell.Works[2]);
        Assert.Equal(2, shell.SelectionCount);
        Assert.Contains("2 件を選択中", shell.CountText);

        shell.ToggleSelectCommand.Execute(shell.Works[2]);
        Assert.Equal(1, shell.SelectionCount);

        // Shift: 起点（Works[0]）から 4 件目まで
        shell.SelectRangeCommand.Execute(shell.Works[3]);
        Assert.Equal(4, shell.SelectionCount);
        Assert.Same(shell.Works[0], shell.SelectedItem);

        // 選択中の項目を右クリックしても選択は残る。選択外を右クリックするとその 1 件だけ
        shell.ContextSelectCommand.Execute(shell.Works[1]);
        Assert.Equal(4, shell.SelectionCount);
        shell.ContextSelectCommand.Execute(shell.Works[6]);
        Assert.Equal(1, shell.SelectionCount);

        shell.SelectAllCommand.Execute(null);
        Assert.Equal(shell.Items.Count, shell.SelectionCount);
        shell.SelectCommand.Execute(shell.Works[5]);
        Assert.Equal(1, shell.SelectionCount);
    }

    [Fact]
    public void MultiSelection_DisablesRename_ButNotDelete()
    {
        var shell = Shell();
        var a = Row(shell, "夜明けの記録");
        shell.SelectCommand.Execute(a);
        Assert.True(shell.RenameCommand.CanExecute(a));
        shell.ToggleSelectCommand.Execute(Row(shell, "架空の旅行記"));
        Assert.False(shell.RenameCommand.CanExecute(a));
        Assert.True(shell.DeleteCommand.CanExecute(a)); // 削除はまとめてごみ箱へ移せる
    }

    [Fact]
    public async Task MultiSelection_FavoritesAgeAndTagsChangeTogether()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["共通", "Aだけ"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["共通"]);
        _library.SetFavorite([Work("夜明けの記録")], true);
        var dialogs = new TagDialogs(["共通", "追加"], keepPartial: []);
        var shell = Shell(dialogs);
        shell.SelectCommand.Execute(Row(shell, "夜明けの記録"));
        shell.ToggleSelectCommand.Execute(Row(shell, "架空の旅行記"));

        Assert.Equal("お気に入りに追加（2 件）", shell.FavoriteMenuText);
        await shell.ToggleFavoriteCommand.ExecuteAsync(Row(shell, "架空の旅行記"));
        Assert.True(Work("夜明けの記録").IsFavorite && Work("架空の旅行記").IsFavorite);
        Assert.Equal(2, shell.SelectionCount); // 再読み込みのあとも選択を保つ
        Assert.Equal("お気に入りから外す（2 件）", shell.FavoriteMenuText);

        await shell.SetWorkAgeRatingCommand.ExecuteAsync("r15");
        Assert.Equal(AgeRating.R15, Work("夜明けの記録").AgeRating);
        Assert.Equal(AgeRating.R15, Work("架空の旅行記").AgeRating);

        await shell.EditTagsCommand.ExecuteAsync(Row(shell, "夜明けの記録"));
        Assert.Equal(["共通"], dialogs.Request!.Common);
        Assert.Equal(["Aだけ"], dialogs.Request.Partial);
        Assert.Equal(["共通", "追加"], Work("夜明けの記録").Tags.Order(StringComparer.Ordinal));
        Assert.Equal(["共通", "追加"], Work("架空の旅行記").Tags.Order(StringComparer.Ordinal));
        Assert.False(Work("架空の朗読").IsFavorite);
    }

    // ---- タグの管理画面 ----

    /// <summary>名前を変えた・まとめたタグの画面を開いていたタブと「戻る」は、新しい名前の画面になる（残すと空の画面になる）。</summary>
    [Fact]
    public async Task ARenamedTag_IsFollowedByOpenTabs()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF", "東方"]);
        var dialogs = new TagDialogs(null) { PromptAnswer = "原作:東方" };
        var shell = Shell(dialogs);
        var tags = shell.NavItems.Single(n => n.IsTags);
        TagItem Tag(string name) => shell.TagItems.Single(t => t.Name == name);
        shell.OpenTagInNewTabCommand.Execute(Tag("東方"));
        var tab = shell.ActiveTab;
        shell.NewTabCommand.Execute(null);
        shell.OpenTagView("東方");
        shell.SelectedNav = tags;

        await shell.RenameTagCommand.ExecuteAsync(Tag("東方"));
        Assert.Equal("原作:東方", tab.Title);
        shell.PageBackCommand.Execute(null);
        Assert.True(shell.IsTagView);
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);
        shell.ActiveTab = tab;
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);

        dialogs.PromptAnswer = "SF";
        await shell.MergeTagCommand.ExecuteAsync(Tag("原作:東方")); // 今出している画面も
        Assert.Equal("SF", tab.Title);
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);
    }

    [Fact]
    public async Task TagsPage_RenamesMergesAndDeletes()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF", "東方"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["ジャンル:SF"]);
        var dialogs = new TagDialogs(null);
        var shell = Shell(dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        Assert.True(shell.IsTagsPage);
        Assert.False(shell.IsPlaceholderPage);
        TagItem Tag(string name) => shell.TagItems.Single(t => t.Name == name);

        // ほかのタグと同じ名前には変えられない（統合を案内する）
        dialogs.PromptAnswer = "ジャンル：SF";
        await shell.RenameTagCommand.ExecuteAsync(Tag("SF"));
        Assert.Contains("統合", dialogs.LastPromptError);

        dialogs.PromptAnswer = "原作:東方";
        await shell.RenameTagCommand.ExecuteAsync(Tag("東方"));
        Assert.Contains(shell.TagItems, t => t.Name == "原作:東方");

        dialogs.PromptAnswer = "ジャンル:SF";
        await shell.MergeTagCommand.ExecuteAsync(Tag("SF"));
        Assert.Equal("別名: SF", Tag("ジャンル:SF").AliasText);
        Assert.Equal(2, Tag("ジャンル:SF").Info.Count);

        shell.TagSearchText = "sf";
        Assert.Equal("ジャンル:SF", Assert.Single(shell.VisibleTagItems).Name);

        var (gone, kept) = (shell.PlaceOf(Tag("原作:東方"))!, shell.PlaceOf(Tag("ジャンル:SF"))!);
        shell.TogglePlace(gone);
        shell.TogglePlace(kept);
        await shell.DeleteTagCommand.ExecuteAsync(Tag("原作:東方"));
        Assert.DoesNotContain(shell.TagItems, t => t.Name == "原作:東方");
        Assert.False(shell.IsPinned(gone)); // なくなったタグのピン留めも外れる
        Assert.True(shell.IsPinned(kept));
    }

    [Fact]
    public void TagsPage_ShowWorks_FiltersAllWorksByTheTag()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["旅行"]);
        var shell = Shell();
        shell.IncludeTag("旅行");
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);

        shell.ShowTagWorksCommand.Execute(shell.TagItems.Single(t => t.Name == "SF"));

        // 2026-11-12 ユーザー指摘「タグ別で開いてタグで開いてるのにメディア別とか表記が変」: メディア別ではなく、タグの一覧の中のタグの画面
        Assert.True(shell.IsTagView);
        Assert.Equal("タグの一覧", shell.SelectedNav.Host);
        Assert.Equal("SF", shell.SelectedNav.TabLabel);
        Assert.Null(shell.SidebarNav); // タグの一覧は、サイドバーにない
        Assert.Equal("タグの一覧", shell.PageTitleNav.Label);
        Assert.True(shell.ShowGroupBar);
        Assert.Equal("タグの一覧", shell.GroupCrumbText);
        Assert.Equal("SF", shell.OpenGroupLabel);
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);
        Assert.Empty(shell.ActiveTagFilters); // ほかのタグの絞り込みは外す

        // 戻る（← ・Backspace）はタグのカードへ
        shell.CloseGroupCommand.Execute(null);
        Assert.True(shell.IsTagsPage);
        Assert.False(shell.IsTagView);
    }

    /// <summary>
    /// 2026-12-16 ユーザー「タグ別の画面がいらないかもしれん。使ったことないから」「タグ自体はあっていいと思う」: サイドバーには出さず、設定の「タグ」から開く。
    /// 上へ・サイドバーの「設定」で、設定の「タグ」へ戻る。
    /// </summary>
    [Fact]
    public void TagList_IsOpenedFromTheSettings_AndGoesBackThere()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        var shell = Shell();
        var settings = shell.NavItems.Single(n => n.IsSettings);
        Assert.DoesNotContain(shell.NavView.Cast<NavItem>(), n => n.IsTags);
        shell.SelectedNav = settings;

        shell.OpenTagListCommand.Execute(null);
        Assert.True(shell.IsTagsPage);
        Assert.Contains(shell.VisibleTagItems, t => t.Name == "SF");
        Assert.Null(shell.SidebarNav);
        Assert.Same(settings, shell.FooterNav); // 設定の中の画面として見せる

        // 上へ: まとまり → すべて → 設定の「タグ」
        shell.TagGroup = ShellViewModel.ManualTagsGroup;
        shell.PageUpCommand.Execute(null);
        Assert.Equal((true, ShellViewModel.AllTagsGroup, true), (shell.IsTagsPage, shell.TagGroup, shell.CanPageUp));
        string? requested = null;
        shell.SettingsSectionRequested += section => requested = section;
        shell.PageUpCommand.Execute(null);
        Assert.Equal((true, "ライブラリ", "タグ"), (shell.IsSettingsPage, shell.SettingsSection, requested));

        shell.OpenTagListCommand.Execute(null);
        shell.ReturnToSidebarItem(settings); // 選ばれて見えている「設定」を押した
        Assert.True(shell.IsSettingsPage);

        // タグの作品の画面では、サイドバーのどれも選ばない
        shell.OpenTagView("SF");
        Assert.Equal((null, null), (shell.SidebarNav, shell.FooterNav));
        Assert.Equal("タグ「SF」の作品を検索（Ctrl+F）", shell.SearchHint);
    }

    /// <summary>2026-11-14: タグの画面の帯は「タグの一覧 › まとまり › タグ」。まとまりを押すと、そのまとまりのタグのカードへ戻る。</summary>
    [Fact]
    public void TagView_GroupCrumbs_GoBackToTheTagGroup()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        shell.ShowTagWorksCommand.Execute(shell.TagItems.Single(t => t.Name == "SF"));

        Assert.Equal(["タグの一覧", "すべて", "SF"], shell.GroupCrumbs.Select(c => c.Label));
        shell.TagGroup = ShellViewModel.ManualTagsGroup;
        shell.GoToGroupCrumbCommand.Execute(shell.GroupCrumbs[0]);
        Assert.True(shell.IsTagsPage);
        Assert.Equal(ShellViewModel.AllTagsGroup, shell.TagGroup);
    }

    /// <summary>タグの画面は、新しいタブでも開ける（タブは「タグ^名前」で覚え、開き直してもタグの画面）。</summary>
    [Fact]
    public void TagsPage_OpenInNewTab_OpensTheTagView()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);

        shell.OpenTagInNewTabCommand.Execute(shell.TagItems.Single(t => t.Name == "SF"));

        Assert.True(shell.IsTagView);
        Assert.Equal("タグ^SF", shell.SelectedNav.Label);
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);
    }

    /// <summary>
    /// タグ別は、左のツリーで付け方ごとのまとまり（すべて・AI タグ・自分で付けたタグ）に分けて出す（2026-11-13 ユーザー希望）。
    /// 自動で付けたタグでも、ほかの作品に自分で付けていれば「自分で付けたタグ」にも入る。
    /// 「フォルダータグ」は 2026-11-24 になくした（ユーザー希望「タグ別でフォルダー別のは画面に出さないでほしい」）。
    /// </summary>
    [Fact]
    public async Task TagsPage_GroupsTagsByOrigin()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["手で付けた", "両方"]);
        _store.ApplyAutoTags(new Dictionary<string, IReadOnlyList<string>>
        {
            [Work("架空の旅行記").Id] = ["自動だけ", "両方"],
        });
        _store.ApplyAiTags(new Dictionary<string, IReadOnlyList<(string Name, double Score)>>
        {
            [Work("架空の旅行記").Id] = [("AIが付けた", 0.9)],
        });
        var shell = Shell();
        await shell.WaitTagOriginsAsync();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);

        HashSet<string> Shown(string group)
        {
            shell.OpenSideNode(shell.TagTree.Single(n => n.Key == group));
            return shell.VisibleTagItems.Select(t => t.Name).ToHashSet();
        }

        Assert.Equal(["すべて", "AI タグ", "自分で付けたタグ"], shell.TagTree.Select(n => n.Header));
        Assert.Equal(["AIが付けた", "両方", "手で付けた", "自動だけ"], Shown(ShellViewModel.AllTagsGroup).Order(StringComparer.Ordinal));
        Assert.Equal(["AIが付けた"], Shown(ShellViewModel.AiTagsGroup));
        Assert.Equal(["両方", "手で付けた"], Shown(ShellViewModel.ManualTagsGroup).Order(StringComparer.Ordinal));
        Assert.Equal("2 個", shell.TagCountText);

        // まとまりを開くとタグが並び、タグを選ぶとそのタグの作品を見る
        var manual = shell.TagTree.Single(n => n.Key == ShellViewModel.ManualTagsGroup);
        await manual.LoadChildrenAsync();
        shell.OpenSideNode(manual.Children.Single(n => n.Header == "手で付けた"));
        Assert.True(shell.IsTagView);
        Assert.Equal("夜明けの記録", Assert.Single(shell.Works).Title);
    }

    /// <summary>
    /// 2026-11-24 ユーザー希望「タグ別で余りにも一致件数が多すぎるというか一般的過ぎるタグは外したい」「20件以上登録されているタグをランダムで表示するものも混ぜてほしい」:
    /// 設定の件数以上の作品に付いているタグは「多すぎるタグ」にだけ出す（作品からは外さない）。タグ別の一番目に、20 件以上のタグ（多すぎるタグは除く）から
    /// ランダムに選んだタグを「ランダム」の印付きで出す（検索中は出さない）。
    /// </summary>
    [Fact]
    public async Task TagsPage_HidesCommonTags_AndShowsARandomTagFirst()
    {
        var works = _library.ListWorks();
        Assert.True(works.Count > ShellViewModel.RandomTagMinimum, $"作品 {works.Count} 件");
        foreach (var (work, i) in works.Select((w, i) => (w, i)))
            _library.SetWorkTags(work, i < ShellViewModel.RandomTagMinimum ? ["どこにでも", "二十"] : i == works.Count - 1 ? ["どこにでも", "少ない"] : ["どこにでも"]);
        var shell = Shell();
        await shell.WaitTagOriginsAsync();
        shell.SetTagCommonLimit(works.Count);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);

        Assert.Equal(["すべて", "AI タグ", "自分で付けたタグ", ShellViewModel.CommonTagsGroup], shell.TagTree.Select(n => n.Header));
        var first = shell.VisibleTagItems[0];
        Assert.True(first.IsRandom);
        Assert.Equal("二十", first.Name);
        Assert.StartsWith("ランダム · 20 件", first.CardSubtitle);
        Assert.Equal(["二十", "少ない"], shell.VisibleTagItems.Skip(1).Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.Equal(first.Name, shell.VisibleTagItems[0].Name); // 出し直しても同じタグ

        shell.OpenSideNode(shell.TagTree.Single(n => n.Key == ShellViewModel.CommonTagsGroup));
        Assert.Equal(["どこにでも"], shell.VisibleTagItems.Select(t => t.Name));
        Assert.Contains("どこにでも", Work("夜明けの記録").Tags); // 作品からは外さない

        shell.OpenSideNode(shell.TagTree.Single(n => n.Key == ShellViewModel.AllTagsGroup));
        shell.TagSearchText = "少";
        Assert.Equal(["少ない"], shell.VisibleTagItems.Select(t => t.Name)); // 検索中はランダムを出さない
        shell.TagSearchText = "";

        // 隠さない: 多すぎるタグのまとまりはなくなり、ランダムの候補にもなる
        shell.SetTagCommonLimit(0);
        Assert.DoesNotContain(shell.TagTree, n => n.Key == ShellViewModel.CommonTagsGroup);
        Assert.Contains(shell.VisibleTagItems.Skip(1), t => t.Name == "どこにでも");
        Assert.Contains(shell.VisibleTagItems[0].Name, new[] { "どこにでも", "二十" });
    }

    /// <summary>
    /// 2026-11-24 ユーザー希望「フォルダーによる自動タグ付けは削除し、既存のも削除してほしい」: 自動で付けたタグを作品から外す。
    /// 自分で付けたタグ・AI のタグは残し、自動だけだったタグはタグごと消す。同じタグをほかの作品に自分で付けていれば、そちらは残す。
    /// </summary>
    [Fact]
    public void RemoveAutoTags_KeepsManualAndAiTags()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["手で付けた", "両方"]);
        _store.ApplyAutoTags(new Dictionary<string, IReadOnlyList<string>>
        {
            [Work("架空の旅行記").Id] = ["自動だけ", "両方"],
        });
        _store.ApplyAiTags(new Dictionary<string, IReadOnlyList<(string Name, double Score)>>
        {
            [Work("架空の旅行記").Id] = [("AIが付けた", 0.9)],
        });

        Assert.Equal(2, _library.RemoveAutoTags());

        Assert.Equal(["AIが付けた"], Work("架空の旅行記").Tags);
        Assert.Equal(["両方", "手で付けた"], Work("夜明けの記録").Tags.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(_library.GetTagInfos(), t => t.Name == "自動だけ");
        Assert.Empty(_store.GetTagOriginCounts().Auto);
        Assert.Equal(0, _library.RemoveAutoTags()); // 2 回目は何もしない
    }

    /// <summary>
    /// タグの作品の画面でも左のツリーを出し、そのタグを選んだ状態にする（2026-11-13 ユーザー希望「タグを推すとサイドバーのタグが消えるので残して」）。
    /// ツリーでまとまりを選ぶと、そのまとまりのタグのカードに戻る。閉じているまとまりは開かない（1 万個の行を作ると重い）。
    /// </summary>
    [Fact]
    public async Task TagView_KeepsTheTagTree_AndSelectsTheTag()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        await shell.WaitTagOriginsAsync(); // 読み終えるとツリーを作り直す（その前に取った行は、古い行になる）

        var all = shell.TagTree.Single(n => n.Key == ShellViewModel.AllTagsGroup);
        all.IsExpanded = true;
        await all.LoadChildrenAsync();
        shell.OpenTagView("SF");
        await Task.Yield();

        Assert.True(shell.ShowTagTreeInView);
        Assert.Contains(all.Children, n => n.Header == "SF" && n.IsSelected);

        shell.OpenSideNode(all);
        Assert.True(shell.IsTagsPage);
        Assert.False(shell.ShowTagTreeInView);
    }

    /// <summary>タグの絞り込みは、ほかの画面に移ると外す（2026-11-13 ユーザー希望「タグが他の画面に行っても保持されるがこれはOFFで」）。</summary>
    [Fact]
    public void TagFilter_IsClearedWhenMovingToAnotherPage()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "新着の整理");
        shell.IncludeTag("SF");
        Assert.True(shell.HasTagFilter);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "作者別");

        Assert.False(shell.HasTagFilter);
        Assert.Empty(shell.ActiveTagFilters);
    }

    /// <summary>
    /// v0.69.1（2026-11-05 ユーザー希望「タグクリックで出したメディアはフォルダ分けしないでほしい」）: 既定（おまかせ＋フォルダーにまとめる）でも、
    /// タグの画面から出した一覧はメディアのカードにせず、作品を平らに並べる。2026-11-12 からはタグの画面なので、グループを選び直しても平らなまま。
    /// </summary>
    [Fact]
    public void TagsPage_ShowWorks_ListsWorksFlat_EvenWithFolderCards()
    {
        _library.SetWorkTags(Work("夜明けの記録"), ["SF"]);
        _library.SetWorkTags(Work("架空の旅行記"), ["SF"]);
        var shell = Shell();
        shell.GroupBy = GroupBy.Auto;
        shell.GroupDisplay = GroupDisplay.Folders;
        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);

        shell.ShowTagWorksCommand.Execute(shell.TagItems.Single(t => t.Name == "SF"));

        Assert.True(shell.IsTagView);
        Assert.False(shell.IsInGroup);
        Assert.Empty(shell.Items.OfType<GroupCard>());
        Assert.Equal(["夜明けの記録", "架空の旅行記"], shell.Items.OfType<WorkRow>().Select(r => r.Title).Order(StringComparer.Ordinal));

        shell.GroupBy = GroupBy.Kind;
        Assert.True(shell.IsTagView);
        Assert.Empty(shell.Items.OfType<GroupCard>());
    }
    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class TagDialogs(IReadOnlyList<string>? result, IReadOnlyList<string>? keepPartial = null) : IDialogService
    {
        public TagEditRequest? Request { get; private set; }

        /// <summary>PromptText に入力する文字列（null ならキャンセル）。</summary>
        public string? PromptAnswer { get; set; }

        public string? LastPromptError { get; private set; }

        public bool ConfirmAnswer { get; set; } = true;

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmAnswer;

        public TagEditResult? EditTags(TagEditRequest request)
        {
            Request = request;
            return result is null ? null : new TagEditResult(result, keepPartial ?? []);
        }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate)
        {
            if (PromptAnswer is null)
                return null;
            // 実際の画面と同じく、検証を通らない入力では確定できない
            LastPromptError = validate(PromptAnswer);
            return LastPromptError is null ? PromptAnswer : null;
        }
    }
}