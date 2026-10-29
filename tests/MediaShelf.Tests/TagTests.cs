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

    public TagTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title.Contains(title, StringComparison.Ordinal));

    private ShellViewModel Shell(IDialogService? dialogs = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), dialogs ?? new TagDialogs(null));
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

        Assert.Equal(row.Work.TagCandidates, dialogs.Candidates);
        Assert.Equal([new TagCount("旅行", 1)], dialogs.Existing);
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

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class TagDialogs(IReadOnlyList<string>? result) : IDialogService
    {
        public IReadOnlyList<string>? Candidates { get; private set; }
        public IReadOnlyList<TagCount>? Existing { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public IReadOnlyList<string>? EditTags(string heading, IReadOnlyList<string> current, IReadOnlyList<string> candidates, IReadOnlyList<TagCount> existing)
        {
            (Candidates, Existing) = (candidates, existing);
            return result;
        }
    }
}
