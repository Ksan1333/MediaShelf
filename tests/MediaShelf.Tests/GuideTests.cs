using System.IO;
using System.Reflection;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.42.0: ガイド・はじめての案内・初期設定の手伝い・サンプルで試す（§5.14。2026-10-30 ユーザー決定: 全部、サンプルで試せる、文面は下書き）。
/// ファイルを作るのはこのテストの一時フォルダーの中だけ。
/// </summary>
public sealed class GuideTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public GuideTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        Directory.CreateDirectory(_temp.Combine("E"));
        Directory.CreateDirectory(_temp.Combine("D"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void BuiltInGuide_HasChaptersWithTextAndExamples()
    {
        var chapters = GuideDocument.Load(null);

        Assert.True(chapters.Count >= 8);
        Assert.Equal("はじめに", chapters[0].Title);
        Assert.All(chapters, c => Assert.NotEmpty(c.Blocks));
        Assert.Contains(chapters, c => c.Blocks.Any(b => b.Kind == GuideBlockKind.Bad));
        // v0.45.0: 図を主に（2026-10-30 ユーザー希望）。図の種類はすべて使い、どの図も中身がある
        var figures = chapters.SelectMany(c => c.Blocks).Where(b => b.Kind is GuideBlockKind.Tree or GuideBlockKind.Flow or GuideBlockKind.Table or GuideBlockKind.NameParts).ToList();
        Assert.Equal([GuideBlockKind.Tree, GuideBlockKind.Flow, GuideBlockKind.Table, GuideBlockKind.NameParts], figures.Select(b => b.Kind).Distinct().Order());
        Assert.All(figures, b => Assert.True(b.Rows.Count >= 2, b.Text));
        Assert.All(chapters, c => Assert.Contains(c.Blocks, b => b.Rows.Count > 0));
        // 書き方の注釈（<!-- -->）は本文に出さない
        Assert.DoesNotContain(chapters.SelectMany(c => c.Blocks), b => b.Text.Contains("書き方", StringComparison.Ordinal) && b.Text.Contains("…", StringComparison.Ordinal));
        // 架空の例だけ（ユーザーのドライブ構成を書かない）
        Assert.DoesNotContain(chapters.SelectMany(c => c.Blocks), b => b.Text.Contains("@KX", StringComparison.Ordinal));
    }

    [Fact]
    public void Parse_ReadsTheNewFigures_CompareScreenKeysSteps()
    {
        // v0.73.0（2026-11-05 ユーザー希望「ガイドを刷新。ビジュアライズで分かりやすく」）
        var blocks = Assert.Single(GuideDocument.Parse("""
            # 図
            [図:前後] 形式なし | 投稿ごと
            架空作者
              2024-03-01_架空の投稿_0.jpg — 1 作品
            ---
            架空作者
              2024-03-01_架空の投稿 — ★ 1 作品
            [/図]
            [図:画面] マンガ
            * 架空作者A|24 件
            架空作者B › fan|3 件
            [/図]
            [図:キー]
            K|残す
            Delete|ごみ箱へ
            [/図]
            [図:手順]
            外す|おまかせに
            付ける
            [/図]
            """)).Blocks;

        Assert.Equal([GuideBlockKind.Compare, GuideBlockKind.Screen, GuideBlockKind.Keys, GuideBlockKind.Steps], blocks.Select(b => b.Kind));
        var compare = blocks[0];
        Assert.Equal([("形式なし", false), ("投稿ごと", true)], compare.Panels.Select(p => (p.Text, p.IsAfter)));
        Assert.Equal([("架空作者", "", false), ("2024-03-01_架空の投稿_0.jpg", "1 作品", false)], compare.Panels[0].Rows.Select(r => (r.Text, r.Note, r.IsMarked)));
        Assert.Equal(("2024-03-01_架空の投稿", "1 作品", true), (compare.Panels[1].Rows[1].Text, compare.Panels[1].Rows[1].Note, compare.Panels[1].Rows[1].IsMarked));
        Assert.Equal("マンガ", blocks[1].Text);
        Assert.Equal([("架空作者A", "24 件", true), ("架空作者B › fan", "3 件", false)], blocks[1].Rows.Select(r => (r.Text, r.Note, r.IsMarked)));
        Assert.Equal([("K", "残す"), ("Delete", "ごみ箱へ")], blocks[2].Rows.Select(r => (r.Text, r.Note)));
        Assert.Equal([(1, "外す", "おまかせに", false), (2, "付ける", "", true)], blocks[3].Rows.Select(r => (r.Number, r.Text, r.Note, r.IsLast)));
    }

    [Fact]
    public void BuiltInGuide_UsesTheNewFigures_AndExplainsGrouping()
    {
        var chapters = GuideDocument.Load(null);
        var blocks = chapters.SelectMany(c => c.Blocks).ToList();
        foreach (var kind in new[] { GuideBlockKind.Compare, GuideBlockKind.Screen, GuideBlockKind.Keys, GuideBlockKind.Steps })
            Assert.Contains(blocks, b => b.Kind == kind);
        Assert.All(blocks.Where(b => b.Kind == GuideBlockKind.Compare), b => Assert.All(b.Panels, p => Assert.True(p.Rows.Count >= 2, b.Text)));
        Assert.All(blocks.Where(b => b.Kind is GuideBlockKind.Screen or GuideBlockKind.Keys or GuideBlockKind.Steps), b => Assert.True(b.Rows.Count >= 2, b.Text));
        // 「作品のまとめ方」と「一覧のグループ」を別の章で説明する
        Assert.Contains(chapters, c => c.Title == "作品のまとめ方");
        Assert.Contains(chapters, c => c.Title == "一覧のグループ");
        // 練習のボタンは 5 つ（章ごとに別。v0.45.0）
        Assert.Equal(["構成", "開く", "受信箱", "整理", "保管"], blocks.Where(b => b.Kind == GuideBlockKind.Practice).Select(b => b.Target));
    }

    [Fact]
    public void Parse_ReadsKinds_AndJoinsParagraphLines()
    {
        var chapters = GuideDocument.Parse("""
            前置きは読まない
            <!--
            # 注釈の中の章も読まない
            -->
            # 一 | 説明
            1 行目
            2 行目

            ## 見出し
            - 箇条
            ○ よい.zip
            × わるい.zip
            > 補足
            # 二
            本文
            """);

        Assert.Equal(["一", "二"], chapters.Select(c => c.Title));
        Assert.Equal("説明", chapters[0].Summary);
        Assert.Equal(
            [(GuideBlockKind.Paragraph, "1 行目2 行目"), (GuideBlockKind.Heading, "見出し"), (GuideBlockKind.Bullet, "箇条"),
             (GuideBlockKind.Good, "よい.zip"), (GuideBlockKind.Bad, "わるい.zip"), (GuideBlockKind.Note, "補足")],
            chapters[0].Blocks.Select(b => (b.Kind, b.Text)));
    }

    [Fact]
    public void Parse_ReadsFigures_AndPracticeTargets()
    {
        var blocks = Assert.Single(GuideDocument.Parse("""
            # 図
            [図:木]
            ライブラリ
              30_manga — マンガ
                架空作者 (架空サークル)
                  202401 架空のまんが.zip — 作品
            [/図]
            [図:流れ] 受信箱|新しく → 計画 → 保管
            [図:表]
            | 扱い | 変更
            | 保管 | × しない
            | 整理対象 | ○ できる
            [/図]
            [図:名前] [202401|年月] [架空のまんが|タイトル] - [[abcDEF12345]|ID] .zip
            [試す:整理] 計画を積んでみる
            [図:木]
            閉じ忘れ
            """)).Blocks;

        Assert.Equal(
            [GuideBlockKind.Tree, GuideBlockKind.Flow, GuideBlockKind.Table, GuideBlockKind.NameParts, GuideBlockKind.Practice, GuideBlockKind.Tree],
            blocks.Select(b => b.Kind));
        // 木: 深さ・説明・ファイルかどうか（「(…)」で終わるフォルダーはファイルにしない）
        Assert.Equal(
            [("ライブラリ", "", 0, false), ("30_manga", "マンガ", 1, false), ("架空作者 (架空サークル)", "", 2, false), ("202401 架空のまんが.zip", "作品", 3, true)],
            blocks[0].Rows.Select(r => (r.Text, r.Note, r.Depth, r.IsFile)));
        // 流れ: 説明と、最後の段だけ矢印を出さない
        Assert.Equal([("受信箱", "新しく", false), ("計画", "", false), ("保管", "", true)], blocks[1].Rows.Select(r => (r.Text, r.Note, r.IsLast)));
        // 表: 1 行目が見出し、○ / × に色
        Assert.True(blocks[2].Rows[0].IsHeader);
        Assert.Equal(["保管", "× しない"], blocks[2].Rows[1].Cells.Select(c => c.Text));
        Assert.True(blocks[2].Rows[1].Cells[1].IsBad);
        Assert.True(blocks[2].Rows[2].Cells[1].IsGood);
        // 名前: 部分と区切り。値に角括弧を 1 組含められる
        Assert.Equal(
            [("202401", "年月"), ("架空のまんが", "タイトル"), ("-", ""), ("[abcDEF12345]", "ID"), (".zip", "")],
            blocks[3].Rows.Select(r => (r.Text, r.Note)));
        Assert.Equal(("計画を積んでみる", "整理"), (blocks[4].Text, blocks[4].Target));
        Assert.Equal("閉じ忘れ", Assert.Single(blocks[5].Rows).Text); // [/図] がなくても最後まで図にする
    }

    [Fact]
    public void GuideFileInTheDataFolder_ReplacesTheBuiltInText()
    {
        var data = _temp.Combine("custom");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, GuideDocument.FileName), "# 自分の章 | 書き換えた\n本文");

        Assert.Equal("自分の章", Assert.Single(GuideDocument.Load(data)).Title);
    }

    [Fact]
    public void PlanSetup_ChecksTheFolders_AndChangesNothing()
    {
        var library = _temp.Combine("E", "Library");
        Directory.CreateDirectory(Path.Combine(library, "30_manga"));
        File.WriteAllText(Path.Combine(library, "30_manga", "既存.zip"), "x");
        SetupRequest Request(string? backup = null, IReadOnlyList<string>? folders = null) =>
            new(library, folders ?? ["10_video", "30_manga"], true, AgeRating.Unrated, backup);

        var plan = _library.PlanSetup(Request());
        Assert.Null(plan.Error);
        Assert.Equal(["10_video", "@inbox"], plan.Create);
        Assert.Equal(["30_manga"], plan.Existing);
        Assert.False(Directory.Exists(Path.Combine(library, "10_video"))); // 検査だけでは作らない

        Assert.NotNull(_library.PlanSetup(Request() with { LibraryPath = "" }).Error);
        Assert.NotNull(_library.PlanSetup(Request() with { LibraryPath = _temp.Combine("E", "ない") }).Error);
        Assert.NotNull(_library.PlanSetup(Request() with { LibraryPath = "相対パス" }).Error);
        // 作るフォルダーと同じ名前のファイルがある
        File.WriteAllText(Path.Combine(library, "90_other"), "x");
        Assert.NotNull(_library.PlanSetup(Request(folders: ["90_other"])).Error);
        // バックアップ先がライブラリの中・見つからない
        Assert.NotNull(_library.PlanSetup(Request(Path.Combine(library, "30_manga"))).Error);
        Assert.NotNull(_library.PlanSetup(Request(_temp.Combine("D", "ない"))).Error);
        Directory.CreateDirectory(_temp.Combine("D", "Backup"));
        Assert.Null(_library.PlanSetup(Request(_temp.Combine("D", "Backup"))).Error);
    }

    [Fact]
    public void RunSetup_CreatesOnlyMissingFolders_AndRegistersInboxAgeAndBackup()
    {
        var library = _temp.Combine("E", "Library");
        Directory.CreateDirectory(Path.Combine(library, "30_manga"));
        var existing = Path.Combine(library, "30_manga", "既存.zip");
        File.WriteAllText(existing, "そのまま");
        var backup = _temp.Combine("D", "Backup");
        Directory.CreateDirectory(backup);

        var result = _library.RunSetup(new SetupRequest(library, [.. LibrarySetup.Recommended.Select(r => r.Folder)], true, AgeRating.R18, backup));

        Assert.Null(result.Error);
        Assert.Null(result.BackupError);
        Assert.Equal(LibrarySetup.Recommended.Count, result.CreatedFolders); // 30_manga はあったので作らず、@inbox を作った
        Assert.All(LibrarySetup.Recommended, r => Assert.True(Directory.Exists(Path.Combine(library, r.Folder))));
        Assert.True(Directory.Exists(Path.Combine(library, "@inbox")));
        Assert.Equal("そのまま", File.ReadAllText(existing));
        Assert.False(Directory.Exists(Path.Combine(backup, "10_video"))); // バックアップ先には作らない

        var root = Assert.Single(_library.GetRoots());
        var policies = _library.GetFolderPolicies();
        Assert.Equal(FolderHandling.Inbox, policies.Resolve(root.Root.Id, @"@inbox\新作.mp4").Handling);
        Assert.Equal(AgeRating.R18, policies.Resolve(root.Root.Id, @"30_manga\既存.zip").AgeRating);
        Assert.Single(_library.GetBackupPairs());

        // 同じフォルダーで 2 回目は、登録済みのルートと重なるので何もしない
        Assert.NotNull(_library.RunSetup(new SetupRequest(library, [], false, AgeRating.Unrated, null)).Error);
    }

    [Fact]
    public async Task FirstRun_ShowsTheGuideOnce_AndTheLastChapterOpensTheSetup()
    {
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var library = _temp.Combine("E", "Library");
        Directory.CreateDirectory(library);
        var dialogs = new SetupDialogs(new SetupRequest(library, ["10_video"], true, AgeRating.Unrated, null));
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: settings));
        shell.Reload();

        shell.ShowGuideOnFirstRun();
        Assert.True(shell.IsGuidePage);
        Assert.Equal(0, shell.SelectedGuideChapter!.Index);
        Assert.False(shell.CanGoGuideBack);

        // 「次へ」で最後の章まで進み、最後の「初期設定の手伝い…」で登録する
        while (!shell.IsLastGuideChapter)
            await shell.GuideNextCommand.ExecuteAsync(null);
        Assert.Equal("初期設定の手伝い…", shell.GuideNextText);
        await shell.GuideNextCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.SetupCalls);
        Assert.Contains("作るフォルダー: 10_video、@inbox", dialogs.ConfirmDetails!);
        Assert.Single(_library.GetRoots());
        Assert.True(Directory.Exists(Path.Combine(library, "@inbox")));

        // 次の起動では出さない（設定に残る）
        var again = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: settings));
        again.Reload();
        again.ShowGuideOnFirstRun();
        Assert.False(again.IsGuidePage);
    }

    [Fact]
    public void FirstRun_DoesNotShowTheGuide_WhenALibraryIsAlreadyRegistered()
    {
        Directory.CreateDirectory(_temp.Combine("E", "Library"));
        _library.AddRoot(_temp.Combine("E", "Library"));
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new SetupDialogs(null), settings: new ViewSettingsStore(_temp.Combine("data", "s.json"))));
        shell.Reload();

        shell.ShowGuideOnFirstRun();

        Assert.False(shell.IsGuidePage);
    }

    [Fact]
    public void TrySample_OpensAnotherApp_AndSampleModeHidesTheSetup()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new SetupDialogs(null)));
        var launched = 0;
        shell.LaunchSample = () => { launched++; return null; };

        shell.TrySampleCommand.Execute(null);
        Assert.Equal(1, launched);

        shell.IsSample = true;
        Assert.False(shell.IsNotSample);
        shell.ShowGuideOnFirstRun();
        Assert.False(shell.IsGuidePage); // サンプルでははじめての案内を出さない
    }

    [Fact]
    public void SampleLibrary_IsMadeInItsOwnTempArea_AndRemoved()
    {
        var data = SampleLibrary.Create(dir => new LibraryService(new CatalogStore(Migrated(dir)), _volumes, new DirectoryWalker(new ZipInspector())));
        try
        {
            var directory = Path.GetDirectoryName(data)!;
            Assert.StartsWith(Path.GetFullPath(SampleLibrary.BaseDirectory), directory, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(data, "library.db")));
            Assert.True(Directory.Exists(Path.Combine(directory, App.Diagnostics.DemoLibrary.RootName)));
        }
        finally
        {
            Assert.True(SampleLibrary.Remove(data));
        }
        Assert.False(Directory.Exists(Path.GetDirectoryName(data)));
        // サンプルの場所の外は消さない
        Assert.False(SampleLibrary.Remove(_temp.Combine("data")));
        Assert.True(Directory.Exists(_temp.Combine("data")));

        CatalogDatabase Migrated(string dir)
        {
            _volumes.Set("vol-sample", Path.GetDirectoryName(dir)!);
            var database = new CatalogDatabase(Path.Combine(dir, "library.db"));
            database.Migrate();
            return database;
        }
    }

    /// <summary>実際のアプリの画面の差し替え口に、書き出し用の側にしかない項目がないこと（v0.37.0 の「起動の設定…」が開かなかった）。</summary>
    [Fact]
    public void WpfDialogService_ImplementsEveryDialog()
    {
        var map = typeof(WpfDialogService).GetInterfaceMap(typeof(IDialogService));
        Assert.All(map.TargetMethods, m => Assert.Equal(typeof(WpfDialogService), m.DeclaringType));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class SetupDialogs(SetupRequest? request) : IDialogService
    {
        public int SetupCalls { get; private set; }

        public IReadOnlyList<string>? ConfirmDetails { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            ConfirmDetails = details;
            return true;
        }

        public SetupRequest? SetupLibrary(Func<SetupRequest, SetupPlan> plan)
        {
            SetupCalls++;
            Assert.True(request is null || plan(request).IsValid);
            return request;
        }
    }
}
