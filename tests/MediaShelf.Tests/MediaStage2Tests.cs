using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.55.0: メディアの定義の段階 2（docs/design/media-definitions.md §9・§10）。対象フォルダー・拡張子・まとめ方（深さを含む）と判定、
/// まとめ方の重なりの警告とタグの引き継ぎ、複数メディアへの表示（D12）、自分のメディアを足す・消す、絵文字のアイコン（D20）。
/// ファイル名はすべて架空。
/// </summary>
public sealed class MediaStage2Tests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogDatabase _database;
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public MediaStage2Tests()
    {
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _store = new CatalogStore(_database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private string RootId => _library.GetRoots().Single().Root.Id;

    private void Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    /// <summary>画像の入った ZIP（本の ZIP と判定される）。</summary>
    private void WriteBookZip(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in new[] { "001.jpg", "002.jpg" })
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write([1, 2, 3]);
        }
    }

    private void AddAndScan()
    {
        Directory.CreateDirectory(_rootPath);
        if (_library.GetRoots().Count == 0)
            _library.AddRoot(_rootPath);
        Scan();
    }

    private void Scan() => _library.ScanRoot(Assert.Single(_library.GetRoots()));

    private void SetGrouping(string folder, FolderGrouping? grouping)
    {
        var own = _library.GetFolderPolicies().Own(RootId, folder) ?? new FolderSetting(RootId, folder, null, null);
        _library.SetFolderSetting(own with { Grouping = grouping });
    }

    private IReadOnlyList<string> WorkPaths(string under) =>
        _library.ListWorks().Where(w => w.SourcePath.StartsWith(under, StringComparison.OrdinalIgnoreCase))
            .Select(w => w.SourcePath).Order(StringComparer.Ordinal).ToList();

    private WorkSummary Work(string path) => _library.ListWorks().Single(w => w.SourcePath == path);

    private ShellViewModel Shell(IDialogService? dialogs = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs ?? new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return shell;
    }

    private static IReadOnlyList<string> Titles(ShellViewModel shell, string nav)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == nav);
        return shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal).ToList();
    }

    private void CgLibrary()
    {
        Write(@"CG\作者A\作品1\001.jpg");
        Write(@"CG\作者A\作品1\002.jpg");
        Write(@"CG\作者A\作品1\おまけ\003.jpg");
        Write(@"CG\作者A\作品2\001.png");
        Write(@"CG\作者B\作品3\001.jpg");
        AddAndScan();
    }

    // ---- まとめ方の保存と受け継ぎ ----

    [Fact]
    public void Grouping_IsSavedAsText_AndReadBack()
    {
        var depth2 = new FolderGrouping(GroupingRules.Folder | GroupingRules.NumberedNames, 2);
        Assert.Equal("folder:2|numbered", depth2.ToText());
        Assert.Equal(depth2, FolderGrouping.Parse(depth2.ToText()));
        var leaf = new FolderGrouping(GroupingRules.Folder | GroupingRules.ExtensionSiblings);
        Assert.Equal("folder:leaf|siblings", leaf.ToText());
        Assert.Equal(leaf, FolderGrouping.Parse("folder:leaf|siblings"));
        Assert.Equal(("folder:self", FolderGrouping.Whole), (FolderGrouping.Whole.ToText(), FolderGrouping.Parse("folder:self")));
        Assert.Equal(FolderGrouping.Auto, FolderGrouping.Parse("auto"));
        Assert.Null(FolderGrouping.Parse(null));
        Assert.Equal("フォルダーごと（2 段目）・番号違い", depth2.Describe());
    }

    [Fact]
    public void Grouping_IsInheritedByTheFoldersBelow_AndCountsDepthFromWhereItWasSet()
    {
        var depth1 = new FolderGrouping(GroupingRules.Folder, 1);
        var resolver = new FolderPolicyResolver([
            new FolderSetting("r", "CG", null, null, Grouping: depth1),
            new FolderSetting("r", @"CG\おまかせ", null, null, Grouping: FolderGrouping.Auto),
        ]);
        var below = resolver.Resolve("r", @"CG\作者A\作品1");
        Assert.Equal((depth1, "CG"), (below.Grouping, below.GroupingFrom));
        Assert.Null(resolver.Resolve("r", @"CG\おまかせ\作品").Grouping); // おまかせは受け継ぎを止める
        Assert.Null(resolver.Resolve("r", "動画").Grouping);
    }

    // ---- まとめ方の判定（§10） ----

    [Fact]
    public void FolderDepth_1_IsPerAuthor_2_IsPerWork_AndLeafIsPerFolderWithoutSubfolders()
    {
        CgLibrary();
        SetGrouping("CG", new FolderGrouping(GroupingRules.Folder, 1));
        Scan();
        Assert.Equal([@"CG\作者A", @"CG\作者B"], WorkPaths("CG"));
        Assert.Equal(4, _store.GetWorkAssets(Work(@"CG\作者A").Id).Count); // 深さより下のフォルダーの中身も含める
        Assert.Equal(MediaKind.Image, Work(@"CG\作者A").Kind); // 画像だけのフォルダーは画像（D19）
        Assert.Equal("jpg", Work(@"CG\作者A").Extension);

        SetGrouping("CG", new FolderGrouping(GroupingRules.Folder, 2));
        Scan();
        Assert.Equal([@"CG\作者A\作品1", @"CG\作者A\作品2", @"CG\作者B\作品3"], WorkPaths("CG"));
        Assert.Equal("png", Work(@"CG\作者A\作品2").Extension);

        SetGrouping("CG", new FolderGrouping(GroupingRules.Folder));
        Scan();
        Assert.Equal([@"CG\作者A\作品1\001.jpg", @"CG\作者A\作品1\002.jpg", @"CG\作者A\作品1\おまけ", @"CG\作者A\作品2", @"CG\作者B\作品3"],
            WorkPaths("CG"));
    }

    /// <summary>
    /// 2026-12-15 ユーザー指摘「新着の整理で動画が変な感じで並んでる（作者名のフォルダに入った状態になってる）中身を全部出す形にしてほしい」:
    /// メディアのフォルダーに付けたまとめ方は、その中の @tmp（新着）には使わない。前の版で 1 作品になっていたフォルダーは、起動のあとに新着だけを走査して分ける。
    /// </summary>
    [Fact]
    public void Grouping_DoesNotApplyInsideTmp_AndOldGroupedFoldersAreSplitOnce() => OnUi(async () =>
    {
        Write(@"アニメ\作者^架空の作者\作品1\架空の動画1.mp4");
        Write(@"アニメ\作者^架空の作者\作品1\架空の動画2.mp4");
        Write(@"アニメ\@tmp\架空の作者\架空の新着A.mp4");
        Write(@"アニメ\@tmp\架空の作者\架空の新着B.mp4");
        Write(@"アニメ\@tmp\別の作者\架空の新着C.mp4");
        AddAndScan();
        string[] expected = [@"アニメ\@tmp\別の作者\架空の新着C.mp4", @"アニメ\@tmp\架空の作者\架空の新着A.mp4", @"アニメ\@tmp\架空の作者\架空の新着B.mp4"];
        SetGrouping("アニメ", new FolderGrouping(GroupingRules.Folder, 2));
        Scan();
        Assert.Equal(expected.Order(StringComparer.Ordinal), WorkPaths(@"アニメ\@tmp"));
        Assert.Equal([@"アニメ\作者^架空の作者\作品1"], WorkPaths(@"アニメ\作者^")); // 整理したあとのフォルダーには今までどおり効く

        // @tmp そのものに付けたまとめ方は、そのまま使う（前の版の、作者のフォルダーが丸ごと 1 作品の状態を作る）
        SetGrouping(@"アニメ\@tmp", new FolderGrouping(GroupingRules.Folder, 1));
        Scan();
        Assert.Equal(2, WorkPaths(@"アニメ\@tmp").Count);
        SetGrouping(@"アニメ\@tmp", null);

        var shell = Shell();
        await shell.SplitGroupedInboxFoldersAsync();
        Assert.Equal(expected.Order(StringComparer.Ordinal), WorkPaths(@"アニメ\@tmp"));
    });

    [Fact]
    public void NumberedNames_SameNamesWithDifferentExtensions_AndSingleFiles()
    {
        Write(@"投稿\架空の投稿_1.jpg");
        Write(@"投稿\架空の投稿_2.jpg");
        Write(@"投稿\架空の動画.mp4");
        Write(@"投稿\架空の動画.srt");
        Write(@"投稿\架空の本.pdf");
        AddAndScan();

        SetGrouping("投稿", new FolderGrouping(GroupingRules.NumberedNames | GroupingRules.ExtensionSiblings));
        Scan();
        Assert.Equal([@"投稿\架空の動画.mp4", @"投稿\架空の投稿", @"投稿\架空の本.pdf"], WorkPaths("投稿"));
        Assert.Equal(WorkUnit.Group, Work(@"投稿\架空の投稿").Unit);
        Assert.Equal("jpg", Work(@"投稿\架空の投稿").Extension);
        Assert.Equal(2, _store.GetWorkAssets(Work(@"投稿\架空の動画.mp4").Id).Count); // 動画と字幕で 1 作品

        // 番号・拡張子のチェックを外すと、1 つずつ（字幕は作品にしない）
        SetGrouping("投稿", new FolderGrouping(GroupingRules.Folder, 3)); // 深さ 3 のフォルダーはないので、ファイルだけ
        Scan();
        Assert.Equal([@"投稿\架空の動画.mp4", @"投稿\架空の投稿_1.jpg", @"投稿\架空の投稿_2.jpg", @"投稿\架空の本.pdf"], WorkPaths("投稿"));
        Assert.Single(_store.GetWorkAssets(Work(@"投稿\架空の動画.mp4").Id));
    }

    [Fact]
    public void ChangingTheGrouping_CarriesTagsAndFavoritesOverToTheNewWorks()
    {
        CgLibrary();
        SetGrouping("CG", new FolderGrouping(GroupingRules.Folder, 2));
        Scan();
        _library.SetTagsForWorks([Work(@"CG\作者A\作品1")], ["架空のタグ"], []);
        _library.SetFavorite([Work(@"CG\作者A\作品2")], true);

        // 作品ごと → 作者ごと: 中の作品のタグ・お気に入りを合わせる
        SetGrouping("CG", new FolderGrouping(GroupingRules.Folder, 1));
        Scan();
        Assert.Equal([@"CG\作者A", @"CG\作者B"], WorkPaths("CG"));
        var author = Work(@"CG\作者A");
        Assert.Equal(["架空のタグ"], author.Tags);
        Assert.True(author.IsFavorite);
        Assert.False(Work(@"CG\作者B").IsFavorite);

        // 作者ごと → 作品ごと: 作者のタグ・お気に入りを各作品に付ける
        SetGrouping("CG", new FolderGrouping(GroupingRules.Folder, 2));
        Scan();
        Assert.Equal([@"CG\作者A\作品1", @"CG\作者A\作品2", @"CG\作者B\作品3"], WorkPaths("CG"));
        Assert.All(new[] { @"CG\作者A\作品1", @"CG\作者A\作品2" }, p => Assert.Equal(["架空のタグ"], Work(p).Tags));
        Assert.Empty(Work(@"CG\作者B\作品3").Tags);
    }

    // ---- メディアに振り分ける（§6.3 の 3） ----

    [Fact]
    public void MediaWithoutFolders_ShowsNothing_AndWorksOutsideTheFoldersAreLeftOut()
    {
        Write(@"動画\架空の動画.mp4");
        Write(@"よそ\架空の外の動画.mp4");
        AddAndScan();
        var video = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Video);
        var works = _library.ListWorks();

        Assert.DoesNotContain(works, new MediaMatcher(video with { Folders = [] }).Contains); // D13
        var onlyVideo = new MediaMatcher(video with { Folders = [new MediaFolder(RootId, "動画")] });
        Assert.Equal(["架空の動画"], works.Where(onlyVideo.Contains).Select(w => w.Title));
        Assert.DoesNotContain(works, new MediaMatcher(video with { Extensions = ["mkv"] }).Contains); // 拡張子が合わない
    }

    [Fact]
    public void InboxWorks_InsideAMediaFolder_GoOnlyToThatMedia()
    {
        // 2026-11-15 ユーザー指摘「新着の整理で AV とエロアニメの内容が同一になってる。メディアフォルダでちゃんと分けてほしい」
        Write(@"動画A\@tmp\架空の動画1.mp4");
        Write(@"動画A\@tmp\架空の画像1.jpg");
        Write(@"動画B\@tmp\架空の動画2.mp4");
        Write(@"@tmp\架空の動画3.mp4");
        AddAndScan();
        var video = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Video);
        var a = video with { Id = "media-a", Folders = [new MediaFolder(RootId, "動画A")] };
        var b = video with { Id = "media-b", Folders = [new MediaFolder(RootId, "動画B")] };
        var whole = video with { Id = "media-whole", Folders = [new MediaFolder(RootId, "")] }; // ライブラリ全体を見るメディアは分ける手がかりにしない
        List<MediaMatcher> matchers = [new(a), new(b), new(whole)];
        string[] Owners(string title) =>
            [.. ShellViewModel.InboxMediaOwners(matchers, _library.ListWorks().Single(w => w.Title == title)).Order(StringComparer.Ordinal)];

        Assert.Equal(["media-a"], Owners("架空の動画1"));
        Assert.Equal(["media-b"], Owners("架空の動画2"));
        Assert.Equal(["media-a"], Owners("架空の画像1")); // 種類が合わなくてもフォルダーで決める
        // どのメディアのフォルダーの外（全体を見るメディアだけ）なら、前のとおり種類で合うものすべて
        Assert.Equal(["media-a", "media-b", "media-whole"], Owners("架空の動画3"));
    }

    [Fact]
    public void OwnMedia_ShowsTheSameZipAsDocuments_WithOneSetOfTags() => OnUi(async () =>
    {
        WriteBookZip(@"CG\架空のCG集.zip");
        Write(@"CG\架空の一枚.jpg");
        Write(@"動画\架空の動画.mp4");
        AddAndScan();
        var shell = Shell();

        // D7: 自分のメディアを足す（開き方は画像ビューア、対象は CG、拡張子は zip と jpg）
        var saved = await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "🎨", MediaKind.Image, ["zip", ".JPG"],
            [new MediaFolder(RootId, "CG")], null));

        Assert.True(saved);
        var cg = _library.GetMediaDefinitions().Single(m => m.Name == "CG");
        Assert.Equal((false, MediaKind.Image, "🎨"), (cg.IsBuiltin, cg.OpenAs, cg.Icon));
        Assert.Equal(["zip", "jpg"], cg.Extensions);
        Assert.Equal("CG", cg.Name);
        Assert.True(shell.NavItems.Single(n => n.Label == "CG").IsEmojiGlyph); // D20: 絵文字のアイコン
        Assert.Equal(["架空のCG集", "架空の一枚"], Titles(shell, "CG"));
        Assert.Equal(["架空のCG集"], Titles(shell, "ドキュメント")); // D12: 両方に出る
        Assert.DoesNotContain("架空の動画", Titles(shell, "CG"));

        var zip = _library.ListWorks().Single(w => w.Title == "架空のCG集");
        _library.SetTagsForWorks([zip], ["架空のタグ"], []);
        Assert.Single(_library.ListWorks(), w => w.Tags.Contains("架空のタグ")); // タグは 1 つの作品に付く
    });

    [Fact]
    public void WorksInNoMedia_AreShownInNeedsReview() => OnUi(async () =>
    {
        Write(@"動画\架空の動画.mp4");
        Write(@"架空の本.pdf");
        AddAndScan();
        var shell = Shell();
        Assert.Empty(Titles(shell, "要確認"));

        await shell.SaveMediaAsync(BuiltinMedia.Video, new MediaEditRequest("動画", "film", MediaKind.Video, ["mp4"], [], null));

        Assert.Equal(["架空の動画"], Titles(shell, "要確認")); // どのメディアにも入らない
        Assert.Empty(Titles(shell, "動画"));
        Assert.Equal(["架空の動画", "架空の本"], Titles(shell, "メディア別"));
    });

    // ---- まとめ方の編集（D16・§5） ----

    [Fact]
    public void ChoosingAGroupingInTheMedia_WritesItToTheFolders_AndRescans() => OnUi(async () =>
    {
        CgLibrary();
        var shell = Shell();
        var grouping = new FolderGrouping(GroupingRules.Folder, 2);
        await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg", "png"], [new MediaFolder(RootId, "CG")], grouping));

        Assert.Equal(grouping, _library.GetFolderPolicies().Own(RootId, "CG")!.Grouping);
        Assert.Equal(["作品1", "作品2", "作品3"], Titles(shell, "CG"));
        Assert.Equal(grouping, _library.GetMediaDefinitions().Single(m => m.Name == "CG").Grouping);
        Assert.Contains("フォルダーごと（2 段目）", shell.MediaRows.Single(r => r.Name == "CG").GroupingText);
    });

    [Fact]
    public void ADifferentGroupingOnTheSameFolder_IsWarned_AndCanFollowTheOtherMedia() => OnUi(async () =>
    {
        CgLibrary();
        var dialogs = new Dialogs { ChooseIndex = 0 };
        var shell = Shell(dialogs);
        var folder = new MediaFolder(RootId, "CG");
        await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg"], [folder], new FolderGrouping(GroupingRules.Folder, 2)));

        // 同じフォルダーに、別のメディアで違うまとめ方を付けようとすると警告が出る
        await shell.SaveMediaAsync(null, new MediaEditRequest("画集", "book", MediaKind.Image, ["jpg"], [folder], new FolderGrouping(GroupingRules.Folder, 1)));

        Assert.Equal("まとめ方が重なっています", dialogs.LastChooseHeading);
        Assert.Equal(["「CG」に合わせる", "こちらに変える（「CG」も変わります）"], dialogs.LastOptions);
        Assert.Equal(new FolderGrouping(GroupingRules.Folder, 2), _library.GetFolderPolicies().Own(RootId, "CG")!.Grouping);
        Assert.Equal(new FolderGrouping(GroupingRules.Folder, 2), _library.GetMediaDefinitions().Single(m => m.Name == "画集").Grouping);
    });

    [Fact]
    public void ADifferentGroupingOnTheSameFolder_CanAlsoChangeTheOtherMedia() => OnUi(async () =>
    {
        CgLibrary();
        var dialogs = new Dialogs { ChooseIndex = 1 };
        var shell = Shell(dialogs);
        var folder = new MediaFolder(RootId, "CG");
        await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg"], [folder], new FolderGrouping(GroupingRules.Folder, 2)));

        await shell.SaveMediaAsync(null, new MediaEditRequest("画集", "book", MediaKind.Image, ["jpg"], [folder], new FolderGrouping(GroupingRules.Folder, 1)));

        var depth1 = new FolderGrouping(GroupingRules.Folder, 1);
        Assert.Equal(depth1, _library.GetFolderPolicies().Own(RootId, "CG")!.Grouping);
        Assert.All(_library.GetMediaDefinitions().Where(m => !m.IsBuiltin), m => Assert.Equal(depth1, m.Grouping));
        Assert.Equal(["作者A", "作者B"], Titles(shell, "CG"));
    });

    [Fact]
    public void ChangingTheUnitOfTaggedWorks_IsConfirmedFirst() => OnUi(async () =>
    {
        CgLibrary();
        var dialogs = new Dialogs { ConfirmResult = false };
        var shell = Shell(dialogs);
        var folder = new MediaFolder(RootId, "CG");
        _library.SetTagsForWorks([_library.ListWorks().First(w => w.SourcePath.StartsWith(@"CG\", StringComparison.Ordinal))], ["架空のタグ"], []);
        shell.Reload();

        var saved = await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg"], [folder], new FolderGrouping(GroupingRules.Folder, 1)));

        Assert.False(saved);
        Assert.Equal("作品の単位が変わります", dialogs.LastConfirmHeading);
        Assert.Contains("タグ・お気に入りがある作品 1 件", dialogs.LastConfirmMessage);
        Assert.DoesNotContain(_library.GetMediaDefinitions(), m => m.Name == "CG"); // やめたら何も変えない
        Assert.Null(_library.GetFolderPolicies().Own(RootId, "CG"));
    });

    /// <summary>登録済みのフォルダーの中の、まだ走査していないフォルダーを対象に足したら、そこを走査して出す。</summary>
    [Fact]
    public void AddingATargetFolderInsideARegisteredFolder_ScansIt() => OnUi(async () =>
    {
        Write(@"CG\架空の一枚.jpg");
        Write(@"写真\架空の二枚.jpg");
        AddAndScan();
        var shell = Shell(new Dialogs { ConfirmResult = true });
        foreach (var media in _library.GetMediaDefinitions())
            _library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, [], null, false);
        await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg"], [new MediaFolder(RootId, "CG")], null));
        Scan();
        shell.Reload();
        Assert.Equal(["架空の一枚"], _library.ListWorks().Select(w => w.Title));

        var id = shell.MediaRows.Single(r => r.Name == "CG").Media.Id;
        await shell.SaveMediaAsync(id, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg"], [new MediaFolder(RootId, "CG"), new MediaFolder(RootId, "写真")], null));

        Assert.Equal(["架空の一枚", "架空の二枚"], Titles(shell, "CG"));
        Assert.Contains("足したフォルダーを走査しました", shell.StatusText);
    });

    // ---- 足す・消す・隠す（D7・D18） ----

    [Fact]
    public void OwnMediaCanBeDeleted_ButBuiltinMediaCannot() => OnUi(async () =>
    {
        Write(@"CG\架空の一枚.jpg");
        AddAndScan();
        var dialogs = new Dialogs { ConfirmResult = true };
        var shell = Shell(dialogs);
        await shell.SaveMediaAsync(null, new MediaEditRequest("CG", "palette", MediaKind.Image, ["jpg"], [new MediaFolder(RootId, "CG")], null));
        Assert.True(shell.MediaRows.Single(r => r.Name == "CG").CanDelete);
        Assert.All(shell.MediaRows.Where(r => r.Media.IsBuiltin), r => Assert.False(r.CanDelete));

        await shell.DeleteMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "画像"));
        await shell.DeleteMediaCommand.ExecuteAsync(shell.MediaRows.Single(r => r.Name == "CG"));

        Assert.Equal(6, _library.GetMediaDefinitions().Count); // 基本メディアは残る（隠すだけ。v1.15.0 でファンサイトを足した）
        Assert.DoesNotContain(shell.NavItems, n => n.Label == "CG");
        Assert.Single(_library.ListWorks()); // 作品はそのまま
    });

    [Fact]
    public void Emoji_IsOneGrapheme_AndTheSixteenIconsStayKnown()
    {
        Assert.True(MediaIcons.IsEmoji("🎨"));
        Assert.True(MediaIcons.IsEmoji("👩‍🎨")); // 合字も 1 文字
        Assert.True(MediaIcons.IsValid("film"));
        Assert.False(MediaIcons.IsEmoji("🎨🎨"));
        Assert.False(MediaIcons.IsEmoji("a"));
        Assert.False(MediaIcons.IsEmoji("あ"));
        Assert.False(MediaIcons.IsValid(""));
        Assert.Equal("🎨", MediaIcons.GlyphOf("🎨"));
    }

    // ---- 移行（Schema v23） ----

    [Fact]
    public void Migrating_PutsTheMediaInTheNewOrder_AndFillsTheWorkExtensions()
    {
        var path = _temp.Combine("old", "library.db");
        var old = new CatalogDatabase(path, Schema.Migrations.Take(22).ToList());
        old.Migrate();
        using (var connection = old.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO volumes (id, volume_guid, serial, label, last_mount, last_seen_at) VALUES ('v1', 'g1', 1, 'X', 'X:\', '2026-01-01');
                INSERT INTO library_roots (id, volume_id, relative_root, root_key, display_name, created_at) VALUES ('r1', 'v1', 'lib', 'LIB', 'lib', '2026-01-01');
                INSERT INTO works (id, root_id, source_path, path_key, unit, kind, title, created_at, updated_at)
                    VALUES ('w1', 'r1', '架空.作品.MP4', 'X', 'file', 'video', '架空の動画', '2026-01-01', '2026-01-01'),
                           ('w2', 'r1', 'ゲーム', 'Y', 'folder', 'game', '架空のゲーム', '2026-01-01', '2026-01-01');
                INSERT INTO assets (id, root_id, relative_path, path_key, size_bytes, modified_at, availability)
                    VALUES ('a1', 'r1', 'ゲーム\game.exe', 'A1', 1, '2026-01-01', 'online'),
                           ('a2', 'r1', 'ゲーム\絵1.png', 'A2', 1, '2026-01-01', 'online'),
                           ('a3', 'r1', 'ゲーム\絵2.png', 'A3', 1, '2026-01-01', 'online');
                INSERT INTO work_assets (work_id, asset_id, role, ordinal)
                    VALUES ('w2', 'a1', 'executable', 0), ('w2', 'a2', 'image', 1), ('w2', 'a3', 'image', 2);
                """;
            command.ExecuteNonQuery();
        }

        var migrated = new CatalogDatabase(path);
        migrated.Migrate();

        var store = new CatalogStore(migrated);
        Assert.Equal(["画像", "動画", "ドキュメント", "音声", "ゲーム", "ファンサイト"], store.GetMediaDefinitions().Select(m => m.Name)); // 2026-11-04 ユーザー指定
        var works = store.ListWorks().ToDictionary(w => w.Id);
        Assert.Equal("mp4", works["w1"].MainExtension);
        Assert.Equal("exe", works["w2"].MainExtension); // 画像が多くても、ゲームは EXE
    }

    private static void OnUi(Func<Task> body) => UiThread.Run(body);

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public int ChooseIndex { get; init; }

        public bool ConfirmResult { get; init; } = true;

        public string? LastChooseHeading { get; private set; }

        public IReadOnlyList<string> LastOptions { get; private set; } = [];

        public string? LastConfirmHeading { get; private set; }

        public string? LastConfirmMessage { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            (LastConfirmHeading, LastConfirmMessage) = (heading, message);
            return ConfirmResult;
        }

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            (LastChooseHeading, LastOptions) = (heading, options);
            return options[ChooseIndex];
        }
    }
}
