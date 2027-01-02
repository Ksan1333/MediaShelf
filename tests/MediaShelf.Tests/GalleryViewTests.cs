using System.IO;
using System.Windows.Data;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>右クリックメニューの「表示」「グループで表示」と、その設定の保存。</summary>
public sealed class GalleryViewTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public GalleryViewTests()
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

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs(), settings: settings);
        if (settings is null)
            TestShell.Flat(shell); // 設定を保存するテストは、既定のまま（Flat は設定を書くため）
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    /// <summary>まとめずに並べる（既定は「おまかせ」でまとめる）。</summary>
    private ShellViewModel Ungrouped()
    {
        var shell = Shell();
        shell.GroupBy = GroupBy.None;
        return shell;
    }

    [Fact]
    public void GroupByKind_AddsHeadersInNavigationOrder()
    {
        var shell = Shell();
        shell.ColumnCount = 4;

        shell.GroupBy = GroupBy.Kind;

        var headers = shell.Rows.OfType<GroupHeaderRow>().ToList();
        Assert.Equal(["動画", "ドキュメント", "音声", "ゲーム", "画像", "混在"], headers.Select(h => h.Label));
        Assert.Equal(shell.Works.Count, headers.Sum(h => h.Count));
        Assert.All(headers, h => Assert.NotNull(h.Kind));
        // 各グループのカードは見出しの直後に、そのグループの作品だけが並ぶ
        string? current = null;
        foreach (var row in shell.Rows)
        {
            if (row is GroupHeaderRow header)
                current = header.Label;
            else
                Assert.All(((CardRow)row).Items, w => Assert.Equal(current, w.KindLabel));
        }
    }

    [Fact]
    public void GroupHeader_TogglesCollapse()
    {
        var shell = Shell();
        shell.GroupBy = GroupBy.Kind;
        var before = shell.Rows.Count;
        var video = shell.Rows.OfType<GroupHeaderRow>().First();

        shell.ToggleGroupCommand.Execute(video);

        Assert.True(shell.Rows.OfType<GroupHeaderRow>().First().IsCollapsed);
        Assert.True(shell.Rows.Count < before);
        Assert.IsType<GroupHeaderRow>(shell.Rows[1]);

        shell.ToggleGroupCommand.Execute(shell.Rows.OfType<GroupHeaderRow>().First());
        Assert.Equal(before, shell.Rows.Count);
    }

    [Fact]
    public void GroupByFolder_UsesRootAndParentFolder()
    {
        var shell = Shell();
        shell.GroupBy = GroupBy.Folder;

        var labels = shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Label).ToList();
        Assert.Contains($"{DemoLibrary.RootName} › 40_voice", labels);
        Assert.All(labels, l => Assert.StartsWith(DemoLibrary.RootName, l));
        Assert.Equal(labels.Count, labels.Distinct().Count());
    }

    // ---- おまかせ（既定）----

    private static List<(string Label, List<string> Titles)> Groups(ShellViewModel shell)
    {
        var groups = new List<(string, List<string>)>();
        foreach (var row in shell.Rows)
        {
            if (row is GroupHeaderRow header)
                groups.Add((header.Label, []));
            else
                groups[^1].Item2.AddRange(((CardRow)row).Items.OfType<WorkRow>().Select(w => w.Title));
        }
        return groups;
    }

    /// <summary>メディアの画面を出し、おまかせの見出しで分ける（2026-11-22 からメディアの既定はフォルダーの階層なので、メディアの画面で選ぶ）。</summary>
    private static void Show(ShellViewModel shell, string nav)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == nav);
        shell.GroupBy = GroupBy.Auto;
        shell.GroupDisplay = GroupDisplay.Sections;
    }

    [Fact]
    public void Auto_IsTheDefault_AndGroupsMixedKindsByKind()
    {
        var shell = Shell();
        Assert.Equal(GroupBy.Auto, shell.GroupBy);
        Assert.Equal("おまかせ", shell.GroupByLabel);

        Assert.Equal(["動画", "ドキュメント", "音声", "ゲーム", "画像", "混在"], Groups(shell).Select(g => g.Label));
    }

    [Fact]
    public void Auto_GroupsGamesIntoExeFlashAndZip()
    {
        var shell = Shell();
        Show(shell, "ゲーム");

        var groups = Groups(shell).ToDictionary(g => g.Label, g => g.Titles);
        Assert.Equal(
            new[] { AutoGrouping.ExeGames, AutoGrouping.FlashGames, AutoGrouping.ZipGames }.Order(StringComparer.Ordinal),
            groups.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(2, groups[AutoGrouping.ExeGames].Count);
        Assert.Equal(2, groups[AutoGrouping.FlashGames].Count);
        Assert.Single(groups[AutoGrouping.ZipGames]);
    }

    [Fact]
    public void Auto_GroupsSeriesByName_AndTheRestByParentFolder()
    {
        var shell = Shell();
        Show(shell, "ドキュメント");
        var manga = Groups(shell).ToDictionary(g => g.Label, g => g.Titles);
        Assert.Equal(2, manga["架空のまんが"].Count); // 202401 … 第1巻 / 202402 … 第2巻
        Assert.Contains(manga, g => g.Key == "架空作者 (架空サークル)"); // シリーズでない画集は親フォルダー

        Show(shell, "動画");
        Assert.Equal(["架空アニメ - 01", "架空アニメ - 02"], Groups(shell).Single(g => g.Label == "架空アニメ").Titles);

        Show(shell, "画像");
        var photos = Groups(shell).ToDictionary(g => g.Label, g => g.Titles);
        Assert.Contains("@camera", photos.Keys); // 画像は連番ではまとめず親フォルダー
    }

    [Theory]
    [InlineData("架空アニメ - 01", "架空アニメ")]
    [InlineData("架空アニメ 第12話", "架空アニメ")]
    [InlineData("架空のまんが 第2巻", "架空のまんが")]
    [InlineData("202401 架空のまんが 第1巻", "架空のまんが")]
    [InlineData("Fictional Show Vol.3", "Fictional Show")]
    [InlineData("Fictional Show S1 Ep 05", "Fictional Show S1")]
    [InlineData("架空の物語 #4", "架空の物語")]
    [InlineData("架空の物語 (2)", "架空の物語")]
    [InlineData("架空の物語 後編", "架空の物語")]
    [InlineData("架空の物語_03", "架空の物語")]
    [InlineData("RJ01234567", "RJ01234567")] // 番号は話数ではない
    [InlineData("架空の作品 20240105", "架空の作品 20240105")] // 4 桁を超える数字は日付・品番
    [InlineData("A 1", "A 1")] // 残りが短すぎる
    [InlineData("架空の物語 1A", "架空の物語")] // 話数＋前半・後半（1A・1B で分けない）
    [InlineData("架空の物語 2b", "架空の物語")]
    [InlineData("架空の物語 1B - 02", "架空の物語")]
    [InlineData("架空の物語_12A", "架空の物語")]
    [InlineData("RJ01234567A", "RJ01234567A")]
    public void SeriesKey_StripsEpisodeAndVolumeMarkers(string title, string expected) =>
        Assert.Equal(expected, AutoGrouping.SeriesKey(title));

    [Theory]
    [InlineData(@"20_anime\架空の物語\1A\本編.mkv", "架空の物語")] // 話数だけのフォルダーは 1 つ上
    [InlineData(@"20_anime\架空の物語\第2話\本編.mkv", "架空の物語")]
    [InlineData(@"20_anime\架空の物語\Disc 1\01\本編.mkv", "架空の物語")]
    [InlineData(@"20_anime\架空の物語\本編.mkv", "架空の物語")]
    [InlineData(@"20_anime\架空の物語 2期\本編.mkv", "架空の物語 2期")]
    [InlineData(@"01\本編.mkv", "01")] // それより上がなければそのまま
    [InlineData(@"本編.mkv", "ルート")]
    public void FolderLabel_SkipsEpisodeOnlyFolders(string path, string expected) =>
        Assert.Equal(expected, AutoGrouping.FolderLabel(path, "ルート"));

    [Theory]
    [InlineData(@"30_manga\架空作者\fan\2023\2023-01-05 架空の投稿", "fan")] // v0.73.0: 年・月だけのフォルダーは 1 つ上
    [InlineData(@"30_manga\架空作者\fan\2019, 2020\20191010 架空の投稿", "fan")]
    [InlineData(@"30_manga\架空作者\patreon\2022年8月分\架空の投稿", "patreon")]
    [InlineData(@"30_manga\架空作者\fan\2023-01\架空の投稿", "fan")]
    [InlineData(@"30_manga\架空作者\架空の本 2023.zip", "架空作者")]
    [InlineData(@"30_manga\架空の年鑑 2023\本.zip", "架空の年鑑 2023")] // 年だけでない名前はそのまま
    public void FolderLabel_SkipsYearAndMonthFolders(string path, string expected) =>
        Assert.Equal(expected, AutoGrouping.FolderLabel(path, "ルート"));

    /// <summary>v0.74.0（2026-11-05 ユーザー希望「ジャンルや作家フォルダごとにグループ化したい」）: メディアの対象フォルダーのすぐ下のフォルダーでまとめる。</summary>
    [Theory]
    [InlineData(@"30_manga\架空作者 (架空サークル)\架空の本.zip", "架空作者 (架空サークル)")]
    [InlineData(@"30_manga\架空作者\fan\2023\2023-01-05 架空の投稿", "架空作者")] // 中の深さは問わない
    [InlineData(@"30_manga\@ジャンル^架空\架空の本.zip", "@ジャンル^架空")]
    [InlineData(@"30_manga\直下の本.zip", "30_manga")] // 対象フォルダーの直下は対象フォルダーの名前
    [InlineData(@"30_MANGA\架空作者\本.zip", "架空作者")] // 大文字小文字は区別しない
    [InlineData(@"10_video\架空の動画.mp4", "10_video")] // 対象フォルダーの外（ルートから数える）
    public void TopFolder_IsTheFolderRightUnderTheMediaFolder(string path, string expected) =>
        Assert.Equal(expected, AutoGrouping.TopFolderLabel(path, ["30_manga", "30_manga\\架空作者\\fan\\x"], "ルート"));

    [Fact]
    public void TopFolder_WithoutMediaFolders_CountsFromTheRoot()
    {
        Assert.Equal("架空作者", AutoGrouping.TopFolderLabel(@"30_manga\架空作者\本.zip", [], "ルート")); // 番号の分類フォルダーは飛ばす
        Assert.Equal("30_manga", AutoGrouping.TopFolderLabel(@"30_manga\本.zip", [], "ルート"));
        Assert.Equal("@ジャンル^架空", AutoGrouping.TopFolderLabel(@"2_manga\@ジャンル^架空\本.zip", [], "ルート"));
        Assert.Equal("ルート", AutoGrouping.TopFolderLabel("本.zip", [], "ルート"));
        Assert.Equal("いちばん上のフォルダー", ShellViewModel.GroupByLabelOf(GroupBy.TopFolder));
    }

    [Fact]
    public void Auto_SeparatesSameNamedFoldersOfDifferentAuthors()
    {
        // v0.73.0（2026-11-05 ユーザー相談「マンガをうまくグループ分けできない」）: 作者ごとの「fan」を 1 つの見出しに混ぜない
        static WorkRow Row(string path, MediaKind kind = MediaKind.Manga) => new(new WorkSummary("w" + path, "r1", path, WorkUnit.Group, kind,
            Path.GetFileName(path), AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow), "ルート", RootState.Online);
        var rows = new[]
        {
            Row(@"30_manga\架空作者A\fan\2023\2023-01-05 架空の投稿"),
            Row(@"30_manga\架空作者A\fan\2024\2024-02-01 別の架空の投稿"),
            Row(@"30_manga\架空作者B\fan\20230301 架空の絵"),
            Row(@"30_manga\架空作者B\a1b2c3.jpg", MediaKind.Image),
            Row(@"30_manga\架空作者C\架空の本.zip"),
        };
        Assert.False(AutoGrouping.IsMixed(rows)); // 画像とマンガは混ざっていない
        AutoGrouping.Assign(rows);
        Assert.Equal(["架空作者A › fan", "架空作者A › fan", "架空作者B › fan", "架空作者B", "架空作者C"], rows.Select(r => r.GroupLabel));
    }

    /// <summary>要確認でマウスを乗せて見るのは、はじめは入。切にしたら覚える。</summary>
    [Fact]
    public void HoverToPreview_IsOnByDefault_AndTurningItOffIsRemembered()
    {
        Assert.True(new ViewSettings().HoverToPreview);
        var path = _temp.Combine("data", "hover.json");
        var shell = Shell(new ViewSettingsStore(path));
        Assert.True(shell.HoverToPreview);
        shell.HoverToPreview = false;
        Assert.False(new ViewSettingsStore(path).Load().HoverToPreview);
        Assert.False(Shell(new ViewSettingsStore(path)).HoverToPreview);
    }

    /// <summary>v1.15.0（2026-11-11 ユーザー「情報は標準で閉じてほしい」）: 情報の欄は既定で出さない。前の版の「出す」は 1 回だけ出さないにし、そのあと出すにしたら覚える。</summary>
    [Fact]
    public void WorkInfo_IsClosedByDefault_OldSettingsCloseOnce_AndOpeningItIsRemembered()
    {
        Assert.False(new ViewSettings().ShowWorkInfo);

        var path = _temp.Combine("data", "info.json");
        File.WriteAllText(path, """{ "ShowWorkInfo": true, "GroupingVersion": 1, "ViewDefaultsVersion": 2 }""");
        var shell = Shell(new ViewSettingsStore(path));
        Assert.False(shell.ShowWorkInfoOnOpen);
        shell.ShowWorkInfoOnOpen = true;
        Assert.True(new ViewSettingsStore(path).Load().ShowWorkInfo);
        Assert.True(Shell(new ViewSettingsStore(path)).ShowWorkInfoOnOpen);
    }

    /// <summary>2026-11-23 ユーザー指摘「情報を出したのに次回開いたときは消える。開いてるかの値を記憶してほしい」: 「情報」・I で出し入れした状態を覚える。</summary>
    [Fact]
    public void WorkInfo_ToggledInTheViewer_IsRemembered()
    {
        var path = _temp.Combine("data", "info-toggle.json");
        var shell = Shell(new ViewSettingsStore(path));
        Assert.False(shell.ShowWorkInfoOnOpen);
        shell.ToggleWorkInfoCommand.Execute(null);
        Assert.True(shell.ShowWorkInfoOnOpen);
        Assert.True(Shell(new ViewSettingsStore(path)).ShowWorkInfoOnOpen);
        shell.ToggleWorkInfoCommand.Execute(null);
        Assert.False(Shell(new ViewSettingsStore(path)).ShowWorkInfoOnOpen);
    }

    [Fact]
    public void Settings_WithoutGroupingVersion_TurnTheOldDefaultNoneIntoAuto_ButKeepAnExplicitChoice()
    {
        var old = _temp.WriteFile(@"data\old.json", """{ "GroupBy": "None" }""");
        Assert.Equal(GroupBy.Tree, new ViewSettingsStore(old).Load().GroupBy); // おまかせ（2026-11-22 でなくした）はフォルダーの階層
        var oldKind = _temp.WriteFile(@"data\old-kind.json", """{ "GroupBy": "Kind", "ViewDefaultsVersion": 2 }""");
        Assert.Equal(GroupBy.Tree, new ViewSettingsStore(oldKind).Load().GroupBy); // 種類も 2026-11-22 でなくした

        var path = _temp.Combine("data", "settings.json");
        Shell(new ViewSettingsStore(path)).GroupBy = GroupBy.None;
        Assert.Equal(GroupBy.None, new ViewSettingsStore(path).Load().GroupBy); // 選び直した「なし」はそのまま
    }

    [Fact]
    public void ListView_IsGroupedOnlyWhenGrouping()
    {
        var shell = Ungrouped();
        Assert.Null(shell.ListItems); // カード表示のときは作らない
        shell.ShowListCommand.Execute(null);
        Assert.Empty(((ListCollectionView)shell.ListItems!).GroupDescriptions);

        shell.GroupBy = GroupBy.Kind;

        var list = (ListCollectionView)shell.ListItems!;
        Assert.Equal(shell.Works.Count, list.Count);
        Assert.Equal(shell.Works.Select(w => w.KindLabel).Distinct().Count(), list.Groups!.Count);
    }

    [Fact]
    public void GroupingNone_RestoresTitleOrder()
    {
        var shell = Ungrouped();
        var original = shell.Works.Select(w => w.Work.Id).ToList();

        shell.GroupBy = GroupBy.Kind;
        shell.GroupBy = GroupBy.None;

        Assert.Equal(original, shell.Works.Select(w => w.Work.Id));
        Assert.All(shell.Rows, r => Assert.IsType<CardRow>(r));
    }

    [Fact]
    public void ChoosingCardSize_ReturnsToGridView()
    {
        var shell = Shell();
        shell.ShowListCommand.Execute(null);
        Assert.Equal("Details", shell.ViewMode);

        shell.SetCardSizeCommand.Execute(CardSize.Small);

        Assert.Equal((true, "Small"), (shell.IsGridView, shell.ViewMode));
    }

    [Fact]
    public void ViewSettings_AreRememberedAcrossRestarts()
    {
        var store = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var first = Shell(store);
        first.SetCardSizeCommand.Execute(CardSize.Large);
        first.SetGroupByCommand.Execute(GroupBy.Month);

        var second = Shell(store);

        Assert.Equal((CardSize.Large, GroupBy.Month, true), (second.CardSize, second.GroupBy, second.IsGridView));
    }

    [Fact]
    public void LoadingSettings_DoesNotWriteTheFile()
    {
        var path = _temp.Combine("data", "settings.json");
        Shell(new ViewSettingsStore(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void BrokenSettingsFile_FallsBackToDefaults()
    {
        var path = _temp.WriteFile(@"data\settings.json", "{ not json");
        Assert.Equal(new ViewSettings(), new ViewSettingsStore(path).Load());
    }

    private string RootPath => _library.GetRoots().Single().CurrentPath!;

    /// <summary>フォルダー画面で PC のフォルダーを開き、読み終わるまで待つ。</summary>
    private static async Task OpenOnDisk(ShellViewModel shell, string path)
    {
        shell.NavigateTo(FolderLocation.OnDisk(path));
        await shell.FolderLoading;
    }

    /// <summary>
    /// 2026-11-13 ユーザー希望「フォルダではPCのすべてのフォルダを閲覧できる形にしてください。メディア形式で自動で整理することもなくフラットにしてほしいです」:
    /// 一番上はドライブの一覧。中ではサブフォルダーとファイルをそのまま並べる（作品にまとめない）。
    /// </summary>
    [Fact]
    public async Task FolderMode_BrowsesThePcLikeExplorer()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);

        // 一番上はドライブ（フォルダーの設定は出さない）
        Assert.All(shell.Items, i => Assert.IsType<FolderItem>(i));
        var drive = Path.GetPathRoot(RootPath)!.TrimEnd('\\');
        var driveItem = shell.Items.OfType<FolderItem>().Single(f => f.Title.EndsWith($"({drive})", StringComparison.Ordinal));
        Assert.False(driveItem.HasSettings);
        Assert.Equal(["PC"], shell.Breadcrumbs.Select(b => b.Label));
        Assert.False(shell.CanGoUp);

        // 中はディスクのとおり（作品のフォルダーも 1 つのフォルダー、ZIP も 1 つのファイル）
        var voice = Path.Combine(RootPath, "40_voice");
        await OpenOnDisk(shell, voice);
        Assert.Equal(Directory.GetDirectories(voice).Select(Path.GetFileName).Order(), shell.Items.OfType<FolderItem>().Select(f => f.Title).Order());
        Assert.Equal(Directory.GetFiles(voice).Select(Path.GetFileName).Order(), shell.Works.Select(w => w.Title).Order());
        Assert.Contains(shell.Works, w => w.Title == "RJ00000004.zip"); // ZIP の作品も 1 つのファイル
        Assert.IsType<FolderItem>(shell.Items[0]); // フォルダーが先
        Assert.Equal($"{Directory.GetDirectories(voice).Length} フォルダー・{Directory.GetFiles(voice).Length} ファイル", shell.CountText);
        Assert.Equal("PC", shell.Breadcrumbs[0].Label);
        Assert.Equal([DemoLibrary.RootName, "40_voice"], shell.Breadcrumbs.TakeLast(2).Select(b => b.Label));

        // 登録したフォルダーの中のフォルダーには、フォルダーの設定を付けられる
        var single = shell.Items.OfType<FolderItem>().Single(f => f.Title == "単体");
        Assert.True(single.HasSettings);
        Assert.Equal(@"40_voice\単体", single.LibraryLocation!.Path);

        shell.GoUpCommand.Execute(null);
        await shell.FolderLoading;
        Assert.Equal(RootPath.TrimEnd('\\'), shell.CurrentLocation.Path.TrimEnd('\\'));
        shell.GoBackCommand.Execute(null);
        await shell.FolderLoading;
        Assert.Equal(voice, shell.CurrentLocation.Path);
        shell.GoForwardCommand.Execute(null);
        await shell.FolderLoading;
        Assert.False(shell.CanGoForward);

        shell.GoToBreadcrumbCommand.Execute(shell.Breadcrumbs[0]);
        Assert.Equal(FolderLocation.Top, shell.CurrentLocation);
        Assert.False(shell.CanGoUp);
    }

    /// <summary>
    /// 2026-11-13 ユーザー希望「そのフォルダを開いたら ls した結果を最新にするってだけでもできないんだろうか」:
    /// あとから足したファイルも、そのフォルダーを開けば並び、登録したフォルダーの中ならライブラリにも入る。
    /// </summary>
    [Fact]
    public async Task FolderMode_OpeningAFolder_PicksUpFilesAddedSinceTheScan()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs(), dataDirectory: _temp.Combine("data"))
        {
            RefreshFoldersOnOpen = true,
        };
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var added = Path.Combine(RootPath, "40_voice", "架空の新しい朗読.mp3");
        File.Copy(Path.Combine(RootPath, @"40_voice\[RJ00000001] 架空の音声作品\mp3\01 はじまり.mp3"), added);
        File.SetLastWriteTimeUtc(added, DateTime.UtcNow.AddYears(-1)); // 写してきたファイル（更新日時は古いまま）

        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        await OpenOnDisk(shell, Path.Combine(RootPath, "40_voice"));
        Assert.Contains(shell.Works, w => w.Title == "架空の新しい朗読.mp3");

        for (var i = 0; i < 200 && (shell.IsScanning || !_library.ListWorks().Any(w => w.Title == "架空の新しい朗読")); i++)
            await Task.Delay(50);
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空の新しい朗読");
        Assert.True(File.Exists(_temp.Combine("data", "folder-checks.json"))); // 見た一覧を覚える（次は変わったときだけ読む）

        // 開いたままでも、最新の状態にすれば消えたファイルは並ばない
        File.Delete(added);
        shell.ReloadFolderCommand.Execute(null);
        await shell.FolderLoading;
        Assert.DoesNotContain(shell.Works, w => w.Title == "架空の新しい朗読.mp3");
    }

    [Fact]
    public async Task FolderMode_SearchFiltersTheNamesInThisFolder()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        await OpenOnDisk(shell, RootPath);

        shell.SearchText = "VOICE";

        Assert.Equal(["40_voice"], shell.Items.OfType<FolderItem>().Select(f => f.Title));
        Assert.Empty(shell.Works);
    }

    [Fact]
    public void SwitchingScreens_ReusesRowsAndTheirThumbnails()
    {
        var shell = Shell();
        var video = shell.Works.First(w => w.Kind == MediaKind.Video);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別");

        Assert.Same(video, shell.Works.Single(w => w.Work.Id == video.Work.Id));
    }

    [Fact]
    public void SelectingAFolder_ClearsSelectedWork()
    {
        var shell = Shell();
        shell.SelectedWork = shell.Works[0];
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);

        shell.SelectCommand.Execute(shell.Items[0]);

        Assert.Null(shell.SelectedWork);
        Assert.True(shell.Items[0].IsSelected);
    }

    [Fact]
    public void EveryNavItem_SwitchesToItsOwnPage()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        Assert.True(shell.IsGalleryPage);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "設定");
        Assert.Equal((false, true, false, false), (shell.IsGalleryPage, shell.IsSettingsPage, shell.IsPlaceholderPage, shell.ShowEmpty));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsBackup);
        Assert.Equal((false, true, false), (shell.IsGalleryPage, shell.IsBackupPage, shell.IsPlaceholderPage));

        // 2026-11-30: スマホから見るはアプリの中のページ（前はサーバーの窓）。2027-01-02: お手入れの中
        shell.OpenRemotePage();
        Assert.Equal((ShellViewModel.CareLabel, false, true, false, false), (shell.SelectedNav!.Host, shell.IsGalleryPage, shell.IsRemotePage, shell.IsBackupPage, shell.IsPlaceholderPage));

        // 2026-12-15: コミケモード。検索の段を自分で持つ
        shell.SelectedNav = shell.NavItems.Single(n => n.IsComike);
        Assert.Equal(("イベント", false, true, false, false), (shell.SelectedNav.Section, shell.IsGalleryPage, shell.IsComikePage, shell.IsPlaceholderPage, shell.ShowPlaceholderSearch));
        Assert.False(shell.IsShootPage);
        Assert.False(shell.ShowInnerTree); // 2026-12-17: サークルの一覧は出さない（カード・配置図から選ぶ）

        shell.SelectedNav = shell.NavItems.Single(n => n.IsShoot); // 2026-12-23: 撮影会
        Assert.Equal(("イベント", false, true, false, false, false), (shell.SelectedNav.Section, shell.IsGalleryPage, shell.IsShootPage, shell.IsComikePage, shell.IsPlaceholderPage, shell.ShowPlaceholderSearch));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsEventGuide); // 2026-12-23: お役立ち情報
        Assert.Equal(("イベント", false, true, false, false, true), (shell.SelectedNav.Section, shell.IsGalleryPage, shell.IsEventGuidePage, shell.IsShootPage, shell.IsPlaceholderPage, shell.ShowPlaceholderSearch)); // 2027-01-02: リンクだけなので、検索欄は淡色

        Assert.DoesNotContain(shell.NavItems, n => n.Label == "ガイド"); // 2026-11-11 ユーザー指示「ガイド機能は削除してください」

        shell.SelectedNav = shell.NavItems.Single(n => n.IsHome); // v0.57.0
        Assert.Equal((false, true, false), (shell.IsGalleryPage, shell.IsHomePage, shell.IsPlaceholderPage));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors); // v1.15.0
        Assert.Equal((false, true, false), (shell.IsGalleryPage, shell.IsAuthorsPage, shell.IsPlaceholderPage));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsDuplicates); // v1.12.0
        Assert.Equal((false, true, false), (shell.IsGalleryPage, shell.IsDuplicatesPage, shell.IsPlaceholderPage));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsRecovery); // 2026-12-19: データの救出
        Assert.Equal(("ツール", false, true, false, true), (shell.SelectedNav.Section, shell.IsGalleryPage, shell.IsRecoveryPage, shell.IsPlaceholderPage, shell.ShowInnerTree));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsLibrarySetup); // 2026-12-25: はじめの準備（試し）
        Assert.Equal(("ツール", false, true, false), (shell.SelectedNav.Section, shell.IsGalleryPage, shell.IsLibrarySetupPage, shell.IsPlaceholderPage));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsCare); // 2026-12-16
        Assert.Equal((false, true, false), (shell.IsGalleryPage, shell.IsCarePage, shell.IsPlaceholderPage));
        shell.SelectedNav = shell.NavItems.Single(n => n.IsCleanup);
        Assert.Equal((false, true, false), (shell.IsGalleryPage, shell.IsCleanupPage, shell.IsPlaceholderPage));

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "サイト"); // MediaPick の統合の段階3
        Assert.Equal((false, true, "サイト", false), (shell.IsGalleryPage, shell.IsCollectPage, shell.CollectPageName, shell.IsPlaceholderPage));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.CreateSitesLabel);
        Assert.Equal((true, ShellViewModel.CreateSitesLabel), (shell.IsCollectPage, shell.CollectPageName));

        foreach (var nav in shell.NavItems.Where(n => n.IsCreate).ToList()) // 2026-12-16: 作る（Kiln の統合）
        {
            shell.SelectedNav = nav;
            Assert.Equal((false, true, nav.Label, false), (shell.IsGalleryPage, shell.IsCreatePage, shell.CreatePageName, shell.IsPlaceholderPage));
        }

        foreach (var nav in shell.NavItems.Where(n => !n.IsLibrarySetup && !n.IsGallery && !n.IsSettings && !n.IsTags && !n.IsAuthors && !n.IsBackup && !n.IsDuplicates && !n.IsCare && !n.IsCleanup && !n.IsWatch && !n.IsShrink && !n.IsRecommend && !n.IsCollections && !n.IsStats && !n.IsHome && !n.IsCollect && !n.IsCreate && !n.IsRemote && !n.IsComike && !n.IsShoot && !n.IsEventGuide && !n.IsRecovery))
        {
            shell.SelectedNav = nav;
            Assert.True(shell.IsPlaceholderPage, nav.Label);
            Assert.False(string.IsNullOrEmpty(nav.Description), nav.Label);
        }
    }

    /// <summary>
    /// 2026-11-20 ユーザー指摘「ギャラリーの名前での並び順などがエクスプローラーの並び方と一致しない」: フォルダー画面は、読んだ順（NTFS の順。「10」が「2」より先）
    /// ではなく、エクスプローラーと同じ名前の順（記号 → 数字は数として → 英字は大文字小文字を区別しない → かな → 漢字）。フォルダーが先で、降順はそっくり逆。
    /// </summary>
    [Fact]
    public async Task FolderMode_NamesAreInExplorerOrder()
    {
        var dir = _temp.Combine("架空の並び");
        Directory.CreateDirectory(dir);
        string[] folders = ["_共有", "2巻", "10巻", "架空"];
        string[] files = ["[サークル] 作品.jpg", "_下書き.jpg", "2.jpg", "10.jpg", "abc.jpg", "ABD.jpg", "あ.jpg", "カ.jpg", "漢字.jpg"];
        foreach (var name in folders.Reverse())
            Directory.CreateDirectory(Path.Combine(dir, name));
        foreach (var name in files.Reverse())
            File.WriteAllText(Path.Combine(dir, name), "x");
        var shell = Shell();
        shell.SetSortByCommand.Execute(SortBy.Name);
        shell.SortDescending = false;
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        await OpenOnDisk(shell, dir);
        List<string> Names() => [.. shell.Items.Select(i => i is FolderItem folder ? folder.Title : ((WorkRow)i).Title)];

        Assert.Equal([.. folders, .. files], Names());
        shell.SortDescending = true;
        Assert.Equal([.. files.Reverse(), .. folders.Reverse()], Names());
    }

    [Fact]
    public void SortBySize_Descending_AndBackToName()
    {
        var shell = Ungrouped();
        var byName = shell.Works.Select(w => w.Work.Id).ToList();

        // 名前の昇順はフォルダーの作品が先（2026-11-20 エクスプローラーと同じ）
        Assert.Equal(WorkUnit.Folder, shell.Works.First().Work.Unit);
        Assert.All(shell.Works.SkipWhile(w => w.Work.Unit == WorkUnit.Folder), w => Assert.NotEqual(WorkUnit.Folder, w.Work.Unit));

        shell.SetSortByCommand.Execute(SortBy.Size);
        shell.SortDescendingOrderCommand.Execute(null);

        // 降順は昇順（フォルダーの作品が先）をそっくり逆にする: ファイルの大きい順 → フォルダーの作品の大きい順（エクスプローラーと同じ）
        var works = shell.Works.Select(w => w.Work).ToList();
        Assert.Contains(works, w => w.Unit == WorkUnit.Folder);
        Assert.Contains(works, w => w.Unit != WorkUnit.Folder);
        Assert.Equal(works.OrderBy(w => w.Unit == WorkUnit.Folder).ThenByDescending(w => w.SizeBytes).Select(w => w.SizeBytes), works.Select(w => w.SizeBytes));
        Assert.Equal("容量（降順）", shell.SortLabel);

        shell.SetSortByCommand.Execute(SortBy.Name);
        Assert.Equal(byName.AsEnumerable().Reverse(), shell.Works.Select(w => w.Work.Id));
        shell.SortAscendingCommand.Execute(null);
        Assert.Equal(byName, shell.Works.Select(w => w.Work.Id));
    }

    [Fact]
    public void SortByDate_PutsUndatedLast_InBothDirections()
    {
        var shell = Ungrouped();
        foreach (var descending in new[] { false, true })
        {
            shell.SortDescending = descending;
            shell.SortBy = SortBy.Date;
            var dates = shell.Works.Select(w => w.DateText).ToList();
            var dated = dates.TakeWhile(d => d.Length > 0).ToList();
            Assert.All(dates.Skip(dated.Count), d => Assert.Equal("", d));
            Assert.Equal(descending ? dated.OrderDescending(StringComparer.Ordinal) : dated.Order(StringComparer.Ordinal), dated);
            Assert.NotEmpty(dated);
        }
    }

    [Fact]
    public async Task SortApplies_WithinGroups_AndToFolderFiles()
    {
        var shell = Shell();
        shell.SortBy = SortBy.Size;
        shell.SortDescending = true;
        shell.GroupBy = GroupBy.Kind;
        // グループの中も、降順はファイルの大きい順 → フォルダーの作品の大きい順（2026-11-20 エクスプローラーと同じ）
        foreach (var group in shell.Works.GroupBy(w => w.GroupLabel))
            Assert.Equal(group.OrderBy(w => w.Work.Unit == WorkUnit.Folder).ThenByDescending(w => w.Work.SizeBytes).Select(w => w.Work.SizeBytes), group.Select(w => w.Work.SizeBytes));

        // フォルダー画面のファイルも大きさの順（降順なのでフォルダーは後ろ。昇順ならフォルダーが先）
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        await OpenOnDisk(shell, Path.Combine(RootPath, "10_video"));
        Assert.NotEmpty(shell.Works);
        Assert.Equal(shell.Works.Select(w => w.Work.SizeBytes).OrderDescending(), shell.Works.Select(w => w.Work.SizeBytes));
        Assert.IsNotType<FolderItem>(shell.Items.First());
        Assert.IsType<FolderItem>(shell.Items.Last());
        shell.SortDescending = false;
        Assert.Equal(shell.Works.Select(w => w.Work.SizeBytes).Order(), shell.Works.Select(w => w.Work.SizeBytes));
        Assert.IsType<FolderItem>(shell.Items.First());
        Assert.IsNotType<FolderItem>(shell.Items.Last());
    }

    /// <summary>
    /// 2026-11-23 ユーザー指摘「フォルダー画面でグループ化してもグループ化されない」: フォルダー画面も日時・年齢区分の見出しで分ける。
    /// フォルダーはいちばん上の「フォルダー」の見出し。フォルダーの階層・なしは今までどおり平らに並べる。
    /// </summary>
    [Fact]
    public async Task FolderBrowser_GroupsByDateAndAge()
    {
        var shell = Shell();
        shell.ColumnCount = 4;
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        await OpenOnDisk(shell, Path.Combine(RootPath, "10_video")); // ファイルとフォルダーがある
        Assert.NotEmpty(shell.Items.OfType<FolderItem>());
        Assert.NotEmpty(shell.Works);

        shell.SetGroupByCommand.Execute(GroupBy.Year);
        var headers = shell.Rows.OfType<GroupHeaderRow>().ToList();
        Assert.NotEmpty(headers);
        Assert.Equal(ShellViewModel.FolderGroupLabel, headers[0].Label);
        Assert.Equal(shell.Items.OfType<FolderItem>().Count(), headers[0].Count);
        Assert.True(headers.Count > 1);
        Assert.All(headers.Skip(1), h => Assert.EndsWith("年", h.Label));
        Assert.Equal(shell.Works.Count, headers.Skip(1).Sum(h => h.Count));
        Assert.IsType<FolderItem>(shell.Items.First());

        shell.SetGroupByCommand.Execute(GroupBy.Age);
        Assert.Contains(shell.Rows.OfType<GroupHeaderRow>(), h => h.Label != ShellViewModel.FolderGroupLabel);

        foreach (var flat in new[] { GroupBy.None, GroupBy.Tree })
        {
            shell.SetGroupByCommand.Execute(flat);
            Assert.Empty(shell.Rows.OfType<GroupHeaderRow>());
            Assert.All(shell.Items, i => Assert.Equal("", i.GroupLabel));
        }
    }

    [Fact]
    public void SortSettings_AreRemembered()
    {
        var store = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var first = Shell(store);
        first.SetSortByCommand.Execute(SortBy.Added);
        first.SortDescendingOrderCommand.Execute(null);

        var second = Shell(store);
        Assert.Equal((SortBy.Added, true), (second.SortBy, second.SortDescending));
        Assert.All(_library.ListWorks(), w => Assert.NotEqual(default, w.CreatedAt));
        Assert.All(_library.ListWorks(), w => Assert.NotNull(w.ModifiedAt));
    }

    private sealed class NullOpener : IFileOpener    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
