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

/// <summary>
/// 移動の計画の実行（§5.11 ③〜⑥。P4-1）。架空ライブラリを一時フォルダーに作って実際に移す。
/// 別ドライブは、同じドライブのまま「別のボリューム」とみなす部品で、コピー → 照合 → 確定 → 元を消す の手順を通す。
/// 障害（容量不足・使用中・取り消し・照合の失敗・実行直前の衝突・DB の失敗・再生中）と、中断した操作の復旧も再現する。
/// </summary>
public sealed class MoveExecutionTests : IDisposable
{
    private const string VideoPath = @"10_video\星見サークル; 夜明けの記録.mp4";
    private const string SubtitlePath = @"10_video\星見サークル; 夜明けの記録.ja.srt";
    private const string AudioFolder = @"40_voice\[RJ00000001] 架空の音声作品";

    private readonly TempDirectory _temp = new();
    private readonly FakeMoveEnvironment _environment = new();
    private readonly OperationJournal _journal;
    private readonly CatalogDatabase _database;
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly string _rootId;
    private readonly string _rootPath;
    private LibraryService _library;

    public MoveExecutionTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = CreateLibrary();
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        Rescan();
    }

    public void Dispose() => _temp.Dispose();

    private LibraryService CreateLibrary(Action<string>? afterFileCopied = null) =>
        new(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), _journal)
        {
            MoveEnvironment = _environment,
            AfterFileCopied = afterFileCopied,
        };

    private void Rescan() => _library.ScanRoot(_library.GetRoots().Single());

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    private WorkSummary Work(string sourcePath) => _library.ListWorks().Single(w => w.SourcePath == sourcePath);

    private (string Folder, string? NewFolder) _target = ("", null);

    /// <summary>移す作品と入れる先を決める（v0.81.0 から計画はないので、次の Execute で使う入れる先を覚えるだけ）。</summary>
    private (WorkSummary Work, string Folder) Plan(string sourcePath, string folder, string? newFolder = null)
    {
        _target = (folder, newFolder);
        return (Work(sourcePath), folder);
    }

    private MoveResult Execute(WorkSummary work, bool busy = false, CancellationToken cancellationToken = default) =>
        _library.MoveWorkTo(work, _rootId, _target.Folder, _library.GetRoots(), busy, null, cancellationToken, _target.NewFolder);

    private string[] PartialFiles() =>
        Directory.GetFileSystemEntries(_rootPath, "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories);

    private string[] States(string operation) => [.. _journal.ReadAll().Where(e => e.Operation == operation).Select(e => e.State)];

    /// <summary>メディア「アニメ」に 20_anime を登録して、受信箱（10_video）の画面を出す。</summary>
    private ShellViewModel InboxShell(Dialogs dialogs, ViewSettingsStore? settings = null)
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        if (!_library.GetMediaDefinitions().Any(m => m.Name == "アニメ"))
            _library.AddMediaDefinition("アニメ", "tv", MediaKind.Video, ["mp4", "mkv"], [new MediaFolder(_rootId, "20_anime")], null);
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs, settings: settings));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        return shell;
    }

    private static MoveDestination Anime(ShellViewModel shell) => shell.Destinations.Single(d => d.Header == "アニメ: 20_anime");

    [Fact]
    public async Task InboxDestination_MovesAtOnce_WithoutConfirmation_KeepingTheIdTagsAndNoDuplicates()
    {
        var work = Work(VideoPath);
        _library.SetWorkTags(work, ["ジャンル:SF"]);
        var before = _library.ListWorks().Count;
        var dialogs = new Dialogs { ConfirmResult = false };
        var shell = InboxShell(dialogs);
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.Equal(0, dialogs.Confirmed); // 確認なしですぐ移す（2026-11-06 ユーザー決定）
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == work.Id); // 受信箱から外れた

        Assert.False(File.Exists(Full(VideoPath)));
        Assert.False(File.Exists(Full(SubtitlePath)));
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.ja.srt")));
        var moved = _library.ListWorks().Single(w => w.Id == work.Id);
        Assert.Equal(@"20_anime\星見サークル; 夜明けの記録.mp4", moved.SourcePath);
        Assert.Equal(["ジャンル:SF"], moved.Tags);
        Assert.Equal(["planned", "done"], States("move"));
        Assert.Contains("へ移しました", shell.StatusText);

        Rescan();
        Assert.Equal(before, _library.ListWorks().Count); // 再走査で重複しない
        Assert.Equal(work.Id, Work(@"20_anime\星見サークル; 夜明けの記録.mp4").Id);
    }

    [Fact]
    public void Execute_MakesTheNewFolder()
    {
        var (work, _) = Plan(@"10_video\ABC-123 架空の品番作品 (1).mp4", "30_manga", "新しい作者 (新しいサークル)");

        var result = Execute(work);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(File.Exists(Full(@"30_manga\新しい作者 (新しいサークル)\ABC-123 架空の品番作品 (1).mp4")));
    }

    [Fact]
    public void Execute_CrossVolume_CopiesVerifiesThenRemovesTheOriginal()
    {
        _environment.Same = false;
        var (work, _) = Plan(VideoPath, "20_anime");
        var hash = MoveExecutor.Hash(Full(VideoPath));

        var result = Execute(work);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(File.Exists(Full(VideoPath)));
        Assert.False(File.Exists(Full(SubtitlePath)));
        Assert.Equal(hash, MoveExecutor.Hash(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Empty(PartialFiles());
        Assert.Equal(["planned", "copied", "done"], States("copy-move"));
    }

    [Fact]
    public void Execute_CrossVolume_MovesAWholeFolderWork()
    {
        _environment.Same = false;
        var (work, _) = Plan(AudioFolder, "90_other");
        var files = Directory.GetFiles(Full(AudioFolder), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Full(AudioFolder), f)).Order().ToList();

        var result = Execute(work);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(Directory.Exists(Full(AudioFolder)));
        var target = Full(@"90_other\[RJ00000001] 架空の音声作品");
        Assert.Equal(files, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(target, f)).Order().ToList());
        Assert.Equal(@"90_other\[RJ00000001] 架空の音声作品", _library.ListWorks().Single(w => w.Id == work.Id).SourcePath);
    }

    [Fact]
    public void Execute_CrossVolume_KeepsTheOriginal_WhenTheCopyDoesNotMatch()
    {
        _environment.Same = false;
        _library = CreateLibrary(partial => File.AppendAllText(partial, "壊れた"));
        var (work, _) = Plan(VideoPath, "20_anime");

        var result = Execute(work);

        Assert.False(result.Succeeded);
        Assert.Contains("照合に失敗", result.Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.True(File.Exists(Full(SubtitlePath)));
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Empty(PartialFiles());
        Assert.Equal(["planned", "failed"], States("copy-move"));
    }

    [Fact]
    public void Execute_CrossVolume_Cancelled_RemovesTheCopyAndKeepsTheOriginal()
    {
        _environment.Same = false;
        using var cancel = new CancellationTokenSource();
        _library = CreateLibrary(_ => cancel.Cancel());
        var (work, _) = Plan(VideoPath, "20_anime");

        var result = Execute(work, cancellationToken: cancel.Token);

        Assert.Contains("取り消しました", result.Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(PartialFiles());
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(["planned", "cancelled"], States("copy-move"));
    }

    [Fact]
    public void Execute_CrossVolume_RefusesWhenTheDriveIsFull()
    {
        _environment.Same = false;
        _environment.Free = 1_000;
        var (work, _) = Plan(VideoPath, "20_anime");

        var result = Execute(work);

        Assert.Contains("空き容量が足りません", result.Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(PartialFiles());
    }

    [Fact]
    public void Execute_SameVolume_FileInUse_RollsBackWhatWasMoved()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        using (new FileStream(Full(SubtitlePath), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = Execute(work);

            Assert.False(result.Succeeded);
            Assert.Contains("使用中", result.Error);
        }
        Assert.True(File.Exists(Full(VideoPath))); // 先に移した本体も元に戻っている
        Assert.True(File.Exists(Full(SubtitlePath)));
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(["planned", "failed"], States("move"));
    }

    [Fact]
    public void Execute_RechecksJustBefore_AndNeverOverwrites()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        File.WriteAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4"), "あとから作られたファイル");

        var result = Execute(work);

        Assert.Contains("同じ名前", result.Error);
        Assert.Equal("あとから作られたファイル", File.ReadAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public void Execute_RefusesKeptFolders_AndDefersBusyWorks()
    {
        var (work, _) = Plan(VideoPath, "20_anime");

        Assert.Contains("延期", Execute(work, busy: true).Error);
        Assert.True(File.Exists(Full(VideoPath)));

        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Keep, null));
        Assert.Contains("保管", Execute(Work(VideoPath)).Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public void Execute_ReportsADatabaseFailure_AfterTheFilesMoved()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        _library.ExcludeWorks([work]); // DB から作品の記録を消して、反映を失敗させる

        var result = Execute(work);

        Assert.True(result.Succeeded);
        Assert.Contains("DB の更新に失敗", result.Leftover);
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
    }

    [Fact]
    public void Recovery_FindsAnInterruptedCopy_AndCleansUpOnlyThePartialCopy()
    {
        // 別ドライブへのコピーの途中で止まった状態（ジャーナルは planned のまま、途中のコピーが残っている）
        var to = Full(@"20_anime\星見サークル; 夜明けの記録.mp4");
        File.WriteAllText(to + MoveExecutor.PartialSuffix, "途中まで");
        _journal.Append(new JournalEntry("op-1", DateTime.UtcNow, "copy-move", "planned", [new PlannedMove(Full(VideoPath), to)]));

        var found = Assert.Single(_library.FindInterrupted());
        Assert.True(found.CanCleanUp);
        Assert.Contains("コピーの途中", found.Advice);

        // 途中のコピーがあるうちは、同じ移動先へ移さない
        var (work, _) = Plan(VideoPath, "20_anime");
        Assert.Contains("中断した操作", Execute(work).Error);

        Assert.Null(_library.CleanUpInterrupted(found));
        Assert.Empty(PartialFiles());
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_library.FindInterrupted());
        Assert.True(Execute(Work(VideoPath)).Succeeded);
    }

    [Fact]
    public void Recovery_ClassifiesWhatHappened()
    {
        var to = Full(@"20_anime\new.mp4");
        _journal.Append(new JournalEntry("not-started", DateTime.UtcNow, "move", "planned", [new PlannedMove(Full(VideoPath), to)]));
        File.Copy(Full(SubtitlePath), Full(@"20_anime\copied.srt"));
        _journal.Append(new JournalEntry("copied", DateTime.UtcNow, "copy-move", "copied", [new PlannedMove(Full(SubtitlePath), Full(@"20_anime\copied.srt"))]));
        _journal.Append(new JournalEntry("rename", DateTime.UtcNow, "rename", "planned", [new PlannedMove(@"a\b.mp4", @"a\c.mp4")]));
        _journal.Append(new JournalEntry("finished", DateTime.UtcNow, "move", "planned", [new PlannedMove(Full("x.mp4"), Full("y.mp4"))]));
        _journal.Append(new JournalEntry("finished", DateTime.UtcNow, "move", "done", [new PlannedMove(Full("x.mp4"), Full("y.mp4"))]));

        var found = _library.FindInterrupted().ToDictionary(o => o.Id);

        Assert.Equal(3, found.Count);
        Assert.Contains("始まる前", found["not-started"].Advice);
        Assert.Contains("どちらを残すか", found["copied"].Advice);
        Assert.False(found["copied"].CanCleanUp);
        Assert.Contains("再走査", found["rename"].Advice);

        _library.ResolveInterrupted(found["rename"]);
        Assert.Equal(2, _library.FindInterrupted().Count);
    }


    [Fact]
    public async Task InboxDestination_SubfolderMenu_ListsFolders_AndMovesIntoTheChosenOne()
    {
        Directory.CreateDirectory(Full(@"20_anime\作品A"));
        Directory.CreateDirectory(Full(@"20_anime\.hidden"));
        File.SetAttributes(Full(@"20_anime\.hidden"), FileAttributes.Directory | FileAttributes.Hidden);
        var existing = Directory.GetDirectories(Full("20_anime")).Select(d => Path.GetFileName(d)).Where(n => n is not ("作品A" or ".hidden")).ToList();
        var shell = InboxShell(new Dialogs());
        var anime = Anime(shell);
        Assert.True(anime.Children[0].IsHere);
        Assert.True(anime.Children[1].IsNewFolder); // v0.81.0
        Assert.True(anime.Children[2].IsPlaceholder); // 開くまで読まない

        await anime.EnsureLoadedAsync();

        Assert.Equal("ここに入れる", anime.Children[0].Header);
        // 隠しフォルダーは出さない。名前は自然な順
        Assert.Equal([.. existing.Append("作品A").Order(NaturalStringComparer.Instance)], anime.Children.Where(c => !c.IsHere && !c.IsNewFolder).Select(c => c.Header));
        var sub = anime.Children.Single(c => c.Header == "作品A");
        Assert.EndsWith(@"20_anime\作品A", sub.FolderText);
        await sub.EnsureLoadedAsync();
        var here = sub.Children.Single(c => c.IsHere);
        Assert.Equal(@"20_anime\作品A", here.RelativePath);

        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        await shell.MoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Full(@"20_anime\作品A\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\作品A\星見サークル; 夜明けの記録.ja.srt")));
    }

    [Fact]
    public async Task InboxDestination_NeverOverwrites_AndKeepsTheWorkInTheInbox()
    {
        Directory.CreateDirectory(Full("20_anime"));
        File.WriteAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4"), "先にある");
        var shell = InboxShell(new Dialogs());
        var video = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = video;

        await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Equal("先にある", File.ReadAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Contains(shell.Works, w => w.Work.Id == video.Work.Id);
        Assert.Contains("移せませんでした", shell.StatusText);
    }

    [Fact]
    public void Destinations_SkipInboxFolders_HiddenMedia_AndDuplicates()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        _library.AddMediaDefinition("受信", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "10_video")], null);
        _library.AddMediaDefinition("アニメ", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "20_anime")], null);
        _library.AddMediaDefinition("アニメ2", "tv", MediaKind.Video, ["mkv"], [new MediaFolder(_rootId, "20_anime")], null);
        var hidden = _library.AddMediaDefinition("隠す", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "30_manga")], null);
        _library.UpdateMediaDefinition(hidden.Id, hidden.Name, hidden.Icon, true);
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs()));
        shell.Reload();

        Assert.Contains(shell.Destinations, d => d.Header == "アニメ: 20_anime");
        Assert.DoesNotContain(shell.Destinations, d => d.Header.StartsWith("アニメ2", StringComparison.Ordinal)); // 同じフォルダーは 1 つ
        Assert.DoesNotContain(shell.Destinations, d => d.Header.StartsWith("受信", StringComparison.Ordinal)); // 受信箱のフォルダーは入れる先にしない
        Assert.DoesNotContain(shell.Destinations, d => d.Header.StartsWith("隠す", StringComparison.Ordinal));
    }

    /// <summary>v0.81.0（2026-11-06 ユーザー回答「メディアごとに▾」）: 帯はメディアごとのまとまり。中はそのメディアのフォルダー。</summary>
    [Fact]
    public void DestinationGroups_AreOnePerMedia_WithTheirFolders()
    {
        _library.AddMediaDefinition("まんが", "book", MediaKind.Manga, ["zip"], [new MediaFolder(_rootId, "30_manga"), new MediaFolder(_rootId, "90_other")], null);
        var shell = InboxShell(new Dialogs());

        var manga = shell.DestinationGroups.Single(g => g.Header == "まんが");
        Assert.Equal(DestinationKind.Group, manga.Kind);
        Assert.Equal(["まんが: 30_manga", "まんが: 90_other"], manga.Children.Select(c => c.Header));
        Assert.Contains(shell.DestinationGroups, g => g.Header == "アニメ" && g.Children.Single().Header == "アニメ: 20_anime");
        Assert.False(manga.CanMoveHere); // まとまりは押しても移さない
        Assert.Equal(shell.DestinationGroups, shell.DestinationMenu); // 最近使った先がまだないとき
    }

    /// <summary>v0.81.0（「最近使った先を帯に出す」）: 移した先（中のフォルダーも）を新しい順に 5 つまで覚え、次の起動でも出す。押すとすぐ移す。</summary>
    [Fact]
    public async Task RecentDestinations_RememberTheFoldersUsed_AndMoveAtOnce()
    {
        Directory.CreateDirectory(Full(@"20_anime\作品A"));
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var shell = InboxShell(new Dialogs(), settings);
        Assert.Empty(shell.RecentDestinations);
        var anime = Anime(shell);
        await anime.EnsureLoadedAsync();
        var sub = anime.Children.Single(c => c.Header == "作品A");
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        await shell.MoveToCommand.ExecuteAsync(sub.Children.First(c => c.IsHere));

        var recent = Assert.Single(shell.RecentDestinations);
        Assert.Equal("アニメ: 20_anime › 作品A", recent.Header);
        Assert.Equal("最近: アニメ: 20__anime › 作品A", recent.MenuHeader);
        Assert.Equal(DestinationKind.Recent, shell.DestinationMenu[0].Kind);

        // 次の起動でも出る。押すとすぐ移す
        var again = InboxShell(new Dialogs(), settings);
        var next = again.Works.First(w => w.Work.SourcePath.StartsWith(@"10_video\", StringComparison.Ordinal) && w.Work.Kind == MediaKind.Video);
        again.SelectedItem = next;
        await again.MoveToCommand.ExecuteAsync(Assert.Single(again.RecentDestinations));
        Assert.True(File.Exists(Full(Path.Combine(@"20_anime\作品A", Path.GetFileName(next.Work.SourcePath)))));

        // 6 つ目を入れると古いものから消える
        for (var i = 0; i < 6; i++)
        {
            Directory.CreateDirectory(Full($@"20_anime\f{i}"));
            File.WriteAllText(Full($@"10_video\追加{i}.mp4"), "x");
        }
        Rescan();
        var many = InboxShell(new Dialogs(), settings);
        for (var i = 0; i < 6; i++)
        {
            await Anime(many).EnsureLoadedAsync(); // 移すたびに入れる先を作り直す（中は開いたときに読む）
            var folder = Anime(many).Children.Single(c => c.Header == $"f{i}");
            many.SelectedItem = many.Works.Single(w => w.Work.SourcePath == $@"10_video\追加{i}.mp4");
            await many.MoveToCommand.ExecuteAsync(folder);
        }
        Assert.Equal(ShellViewModel.RecentDestinationLimit, many.RecentDestinations.Count);
        Assert.Equal(["アニメ: 20_anime › f5", "アニメ: 20_anime › f4", "アニメ: 20_anime › f3", "アニメ: 20_anime › f2", "アニメ: 20_anime › f1"],
            many.RecentDestinations.Select(r => r.Header));
    }

    /// <summary>v0.81.0（「名前で検索して選ぶ」）: 入れる先の中のフォルダーまで名前で探せ、Enter でいちばん上の先へ移す。移したら欄を消す。</summary>
    [Fact]
    public async Task DestinationSearch_FindsNestedFolders_AndEnterMovesToTheFirst()
    {
        Directory.CreateDirectory(Full(@"20_anime\架空の監督\秋の架空作品"));
        Directory.CreateDirectory(Full(@"20_anime\別の作品"));
        var shell = InboxShell(new Dialogs());
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        shell.DestinationQuery = "秋の";
        await shell.SearchDestinationsAsync();

        var found = Assert.Single(shell.DestinationResults);
        Assert.Equal("アニメ: 20_anime › 架空の監督 › 秋の架空作品", found.Header);
        Assert.Equal(DestinationKind.Found, found.Kind);

        shell.DestinationQuery = "架空 秋"; // 空白で区切るとすべてを含むもの
        await shell.SearchDestinationsAsync();
        Assert.Single(shell.DestinationResults);

        shell.DestinationQuery = "見つからない名前";
        await shell.SearchDestinationsAsync();
        Assert.True(shell.ShowNoDestinationResults);

        shell.DestinationQuery = "秋の";
        await shell.SearchDestinationsAsync();
        await shell.MoveToFirstResultCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Full(@"20_anime\架空の監督\秋の架空作品\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal("", shell.DestinationQuery);
        Assert.Empty(shell.DestinationResults);
    }

    /// <summary>v0.81.0（「新しいフォルダーを作って入れる」）: 名前を聞いて、入れる先の中に作って移す。使えない名前は止め、キャンセルなら移さない。</summary>
    [Fact]
    public async Task NewFolder_AsksForAName_CreatesItInsideTheDestination_AndMoves()
    {
        var dialogs = new Dialogs { NewFolderName = null };
        var shell = InboxShell(dialogs);
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        var newFolder = Anime(shell).Children.Single(c => c.IsNewFolder);

        await shell.MoveToCommand.ExecuteAsync(newFolder); // キャンセル
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.NotNull(dialogs.LastValidation); // 「a:b」は使えない名前として止める

        dialogs.NewFolderName = " 架空の新しい監督 ";
        await shell.MoveToCommand.ExecuteAsync(newFolder);
        Assert.True(File.Exists(Full(@"20_anime\架空の新しい監督\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\架空の新しい監督\星見サークル; 夜明けの記録.ja.srt")));
        Assert.Equal("アニメ: 20_anime › 架空の新しい監督", Assert.Single(shell.RecentDestinations).Header);
        Assert.Contains(@"20_anime\架空の新しい監督」へ移しました", shell.StatusText);
    }

    [Fact]
    public async Task InboxDelete_GoesToTheRecycleBinWithoutConfirmation()
    {
        var dialogs = new Dialogs { ConfirmResult = false };
        var shell = InboxShell(dialogs);
        var video = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = video;

        await shell.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(0, dialogs.Confirmed);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == video.Work.Id);
    }

    [Fact]
    public void DestinationMenu_PassesItsStyleToTheNextLevel_AndOnlyHereCanBePressed() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Full(@"20_anime\作品A"));
        var shell = InboxShell(new Dialogs());
        var theme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        var style = (System.Windows.Style)theme["DestinationMenuItem"];
        var item = new System.Windows.Controls.MenuItem { Style = style, DataContext = Anime(shell) };

        ShellViewModel.OpenDestinationSubmenu(item);
        await Anime(shell).EnsureLoadedAsync();

        Assert.Same(style, item.ItemContainerStyle); // 中の階層も同じ書式（「ここに入れる」だけ押せる）
        Assert.Null(item.Command); // フォルダーの行は押しても移さない（中を開くだけ）
        var here = new System.Windows.Controls.MenuItem { Style = style, DataContext = Anime(shell).Children[0] };
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Same(shell.MoveToCommand, here.Command);
        Assert.Equal("アニメ: 20__anime", item.Header); // _ をアクセスキーにしない
    });

    /// <summary>
    /// v1.4.0（2026-11-07 ユーザー指摘「移動先のとこが画面外に出るとその画面外のものが選べない」）:
    /// 右クリックメニューとその下の段は、高さが足りないと中がスクロールし、最後の項目までたどれる。
    /// </summary>
    [Fact]
    public void LongMenus_ScrollInsteadOfRunningOffTheScreen() => UiThread.Run(async () =>
    {
        _ = new System.Windows.Controls.ContextMenu(); // WPF の部品を先に作る（pack:// の読み込みを使えるようにする）
        var theme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        System.Windows.Controls.ScrollViewer Measure(System.Windows.Controls.Control control)
        {
            control.Measure(new System.Windows.Size(400, 300));
            control.Arrange(new System.Windows.Rect(0, 0, 400, 300));
            control.UpdateLayout();
            return FindScroller(control) ?? throw new Xunit.Sdk.XunitException("ScrollViewer がありません");
        }

        var menu = new System.Windows.Controls.ContextMenu { Style = (System.Windows.Style)theme["DarkContextMenu"] };
        for (var i = 0; i < 80; i++)
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = $"フォルダー {i}" });
        menu.MaxHeight = 300; // 画面の高さの代わり
        var scroller = Measure(menu);
        Assert.True(scroller.ScrollableHeight > 0);
        scroller.ScrollToEnd();
        scroller.UpdateLayout();
        Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset);

        var item = new System.Windows.Controls.MenuItem { Style = (System.Windows.Style)theme["DarkMenuItem"] };
        item.ApplyTemplate();
        var popup = (System.Windows.Controls.Primitives.Popup)item.Template.FindName("PART_Popup", item);
        var sub = Assert.IsType<System.Windows.Controls.ScrollViewer>(((System.Windows.Controls.Border)popup.Child).Child);
        Assert.Equal(System.Windows.SystemParameters.WorkArea.Height, sub.MaxHeight);
        Assert.Equal(System.Windows.Controls.ScrollBarVisibility.Auto, sub.VerticalScrollBarVisibility);
        await Task.CompletedTask;
    });

    private static System.Windows.Controls.ScrollViewer? FindScroller(System.Windows.DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.ScrollViewer found)
                return found;
            if (FindScroller(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    /// <summary>
    /// v1.4.0（2026-11-07 ユーザー希望）: 受信箱でフォルダーにまとめたグループに入ってビューアを開くと、一覧はそのグループの作品だけ。
    /// ビューアの入れる先で移すと、開いたまま同じ位置の次の作品を出す。
    /// </summary>
    [Fact]
    public async Task InboxViewer_ListsOnlyTheOpenGroup_AndMovingShowsTheNext()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "60_picture", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Full("80_sorted"));
        _library.AddMediaDefinition("保存先", "image", MediaKind.Image, ["jpg", "png"], [new MediaFolder(_rootId, "80_sorted")], null);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.GroupBy = GroupBy.Folder;
        shell.GroupDisplay = GroupDisplay.Folders;
        var cards = shell.Items.Cast<GroupCard>().ToList();
        Assert.True(cards.Count >= 2, string.Join(" / ", shell.Works.Select(w => w.Work.SourcePath)));
        var camera = cards.FirstOrDefault(c => c.Label.Contains("camera", StringComparison.Ordinal)) ?? throw new Xunit.Sdk.XunitException(string.Join(" / ", cards.Select(c => c.Label)));
        shell.OpenItemCommand.Execute(camera);
        var inGroup = shell.Items.Cast<WorkRow>().ToList();
        Assert.Equal(2, inGroup.Count);

        await shell.OpenItemCommand.ExecuteAsync(inGroup[0]);

        Assert.True(shell.IsViewerOpen);
        Assert.Equal(inGroup.Select(r => r.Work.Id), shell.ViewerItems.Select(r => r.Work.Id)); // ほかのグループ（CG 集）は出さない
        Assert.Equal(2, shell.Viewer!.PageCount);

        MoveDestination Here() => shell.ActionDestinationGroups.Single(g => g.Header == "保存先").Children.Single().Children.Single(c => c.IsHere);
        var here = Here();
        Assert.Same(shell.ActionMoveToCommand, here.Command);
        await shell.ActionMoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Full(@"80_sorted\" + Path.GetFileName(inGroup[0].Work.SourcePath))));
        Assert.True(shell.IsViewerOpen); // 開いたまま
        Assert.Equal(inGroup[1].Work.Id, shell.ViewerCurrent!.Work.Id); // 同じ位置の次の作品
        Assert.Equal([inGroup[1].Work.Id], shell.ViewerItems.Select(r => r.Work.Id));
        Assert.Contains("移しました", shell.StatusText); // 結果の文は開き直しで消さない

        // v1.4.1（2026-11-07 ユーザー指摘「入れる先に入れたらビュワーから出てしまう」）:
        // グループの最後の 1 件を移したら、一覧の次の作品（CG 集）を、そのグループに入り直して開く
        await shell.ActionMoveToCommand.ExecuteAsync(Here());
        Assert.True(shell.IsViewerOpen);
        Assert.Contains("CG集", shell.ViewerCurrent!.Work.SourcePath, StringComparison.Ordinal);
        Assert.True(shell.IsInGroup);
        Assert.Equal(shell.ViewerCurrent.GroupLabel, shell.OpenGroupLabel);

        // 開ける作品が受信箱に 1 つもなくなったら一覧に戻る
        while (shell.IsViewerOpen)
            await shell.ActionMoveToCommand.ExecuteAsync(Here());
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath.StartsWith("60_picture", StringComparison.Ordinal));
    }

    /// <summary>
    /// v1.4.1: おまかせのシリーズ（2 つ以上の同じ名前）は、1 つ移すとグループの名前が変わる（残りは親フォルダーのグループへ）。
    /// それでもビューアは閉じず、残りの巻をそのグループに入り直して開く。
    /// </summary>
    [Fact]
    public async Task InboxViewer_AutoSeriesGroupChangesItsName_StillOpensTheNextVolume()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "30_manga", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Full("80_sorted"));
        _library.AddMediaDefinition("保存先", "book", MediaKind.Manga, ["zip", "cbz"], [new MediaFolder(_rootId, "80_sorted")], null);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.GroupBy = GroupBy.Auto;
        shell.GroupDisplay = GroupDisplay.Folders;
        var series = shell.Items.Cast<GroupCard>().FirstOrDefault(c => c.Label == "架空のまんが")
            ?? throw new Xunit.Sdk.XunitException(string.Join(" / ", shell.Items.OfType<GroupCard>().Select(c => c.Label)));
        shell.OpenItemCommand.Execute(series);
        var volumes = shell.Items.Cast<WorkRow>().ToList();
        Assert.Equal(2, volumes.Count);
        await shell.OpenItemCommand.ExecuteAsync(volumes[0]);
        Assert.True(shell.IsViewerOpen);

        var here = shell.ActionDestinationGroups.Single(g => g.Header == "保存先").Children.Single().Children.Single(c => c.IsHere);
        await shell.ActionMoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Full(@"80_sorted\" + Path.GetFileName(volumes[0].Work.SourcePath))));
        Assert.True(shell.IsViewerOpen); // ビューアから出ない
        Assert.Equal(volumes[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.True(shell.IsInGroup);
        Assert.NotEqual("架空のまんが", shell.OpenGroupLabel); // シリーズでなくなった
        Assert.Contains(shell.ViewerItems, r => r.Work.Id == volumes[1].Work.Id);
    }

    private sealed class FakeMoveEnvironment : IMoveEnvironment
    {
        public bool Same { get; set; } = true;

        public long? Free { get; set; }

        public bool SameVolume(string a, string b) => Same;

        public long? FreeSpace(string path) => Free;
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public bool ConfirmResult { get; init; }

        public int Confirmed { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            return ConfirmResult;
        }

        /// <summary>「新しいフォルダーを作って入れる」で入れる名前（null はキャンセル）。</summary>
        public string? NewFolderName { get; set; }

        public string? LastValidation { get; private set; }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate)
        {
            LastValidation = validate("a:b");
            return NewFolderName;
        }
    }
}
