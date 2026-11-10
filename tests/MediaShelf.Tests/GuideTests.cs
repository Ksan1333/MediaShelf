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

        Assert.True(chapters.Count >= 6); // v0.76.0: まとめ方とグループを 1 章にした。v0.79.0: 整理の画面の章を新着の整理へまとめた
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
        // 「作品のまとめ方」と「一覧のグループ」を 1 章で説明する（v0.76.0。2026-11-06 ユーザー希望で 3・4 章をまとめた）
        Assert.Contains(chapters, c => c.Title == "作品のまとめ方とグループ");
        // 練習のボタン（章ごとに別。v0.45.0。v0.75.0 でまとめ方とグループの練習を足した）
        Assert.Equal(["構成", "まとめ方", "開く", "新着の整理", "入れる先", "保管"], blocks.Where(b => b.Kind == GuideBlockKind.Practice).Select(b => b.Target));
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
            [図:流れ] 新着の整理|新しく → 計画 → 保管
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
        Assert.Equal([("新着の整理", "新しく", false), ("計画", "", false), ("保管", "", true)], blocks[1].Rows.Select(r => (r.Text, r.Note, r.IsLast)));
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
    public void FirstRun_ShowsTheGuideOnce_AndTheLastChapterGoesHome()
    {
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var dialogs = new SetupDialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs, settings: settings));
        shell.Reload();

        shell.ShowGuideOnFirstRun();
        Assert.True(shell.IsGuidePage);
        Assert.Equal(0, shell.SelectedGuideChapter!.Index);
        Assert.False(shell.CanGoGuideBack);

        // v0.74.0（2026-11-05 ユーザー希望で初期設定の手伝いをなくした）: 「次へ」で最後の章まで進み、最後は「ホームへ」
        while (!shell.IsLastGuideChapter)
            shell.GuideNextCommand.Execute(null);
        Assert.Equal("ホームへ", shell.GuideNextText);
        shell.GuideNextCommand.Execute(null);
        Assert.True(shell.IsHomePage);
        Assert.Empty(_library.GetRoots()); // 何も登録しない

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
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new SetupDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "s.json"))));
        shell.Reload();

        shell.ShowGuideOnFirstRun();

        Assert.False(shell.IsGuidePage);
    }

    [Fact]
    public void TrySample_OpensAnotherApp_AndSampleModeSkipsTheFirstRunGuide()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new SetupDialogs()));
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

    /// <summary>v1.0.1: サンプルの受信箱では、ガイドのとおり「動画 ▾」「ドキュメント ▾」「音声 ▾」の入れる先を試せる（受信箱のフォルダーは入れる先に出ない）。</summary>
    [Fact]
    public void SampleLibrary_InboxHasMediaDestinations() => UiThread.Run(async () =>
    {
        LibraryService? library = null;
        var data = SampleLibrary.Create(dir => library = new LibraryService(new CatalogStore(Migrated(dir)), _volumes, new DirectoryWalker(new ZipInspector())));
        try
        {
            library!.ScanRoot(library.GetRoots().Single());
            var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new SetupDialogs(), settings: new ViewSettingsStore(Path.Combine(data, "settings.json"))));
            shell.Reload();
            shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
            Assert.NotEmpty(shell.Works);
            Assert.Equal(["動画", "ドキュメント", "音声"], shell.DestinationGroups.Select(g => g.Header));
            var video = shell.DestinationGroups[0];
            Assert.Equal(["動画: 20_anime"], video.Children.Select(c => c.Header));
            await Task.CompletedTask;
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            SampleLibrary.Remove(data);
        }

        CatalogDatabase Migrated(string dir)
        {
            _volumes.Set("vol-sample", Path.GetDirectoryName(dir)!);
            var database = new CatalogDatabase(Path.Combine(dir, "library.db"));
            database.Migrate();
            return database;
        }
    });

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

    private sealed class SetupDialogs : IDialogService
    {
        public IReadOnlyList<string>? ConfirmDetails { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            ConfirmDetails = details;
            return true;
        }
    }
}
