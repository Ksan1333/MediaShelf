using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// P2-4: ゲームの起動（§5.8）。プロセスは起動しない（偽の起動部品で、渡した内容だけを確かめる）。
/// 架空ライブラリの EXE はダミーのバイト列。
/// </summary>
public sealed class GameLaunchTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // ---- 主 EXE の候補 ----

    [Fact]
    public void Candidates_ExcludeInstallersAndRuntimes_ShallowFirst()
    {
        var candidates = GameCandidates.From([
            @"data\tools\Editor.exe", "Game.exe", "unins000.exe", "setup.exe", "UnityCrashHandler64.exe",
            @"_CommonRedist\vcredist\vc_redist.x64.exe", @"DirectX\DXSETUP.exe", "readme.txt", "notification_helper.exe", "Game.msi",
        ]);

        Assert.Equal(["Game.exe", @"data\tools\Editor.exe"], candidates);
        Assert.Equal("Game.exe", GameCandidates.Automatic(candidates)); // 一番浅い階層に 1 つだけ
    }

    [Fact]
    public void Automatic_IsNull_WhenSeveralAreAtTheTop()
    {
        Assert.Null(GameCandidates.Automatic(GameCandidates.From(["RPG.exe", "RPG_設定.exe"])));
        Assert.Null(GameCandidates.Automatic([]));
    }

    [Fact]
    public void Resolve_UsesTheExeFolderAsWorkingDirectory_AndRejectsPathsOutsideTheWork()
    {
        var folder = _temp.Combine("ゲーム");
        string[] candidates = [@"bin\Game.exe"];

        var launch = GameCandidates.Resolve(folder, new GameSettings(@"bin\Game.exe", ["-windowed", "a b"]), candidates)!;
        Assert.Equal((Path.Combine(folder, "bin", "Game.exe"), Path.Combine(folder, "bin")), (launch.ExePath, launch.WorkingDirectory));
        Assert.Equal(["-windowed", "a b"], launch.Arguments);

        // 作品の外・候補にない EXE は起動しない（DB の値がおかしくても）
        Assert.Null(GameCandidates.Resolve(folder, new GameSettings(@"..\other\evil.exe", []), [@"..\other\evil.exe"]));
        Assert.Null(GameCandidates.Resolve(folder, new GameSettings(@"bin\Other.exe", []), candidates));
        Assert.Null(GameCandidates.Resolve(folder, new GameSettings(@"bin\Game.exe", [], @"..\.."), candidates));
    }

    // ---- プロセスの起動（偽物） ----

    [Fact]
    public void ProcessLauncher_PassesArgumentsAsAnArray_WithoutTheShell()
    {
        var exe = _temp.Combine("ゲーム", "Game.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "NOT-A-REAL-EXE");
        ProcessStartInfo? started = null;
        var launcher = new ProcessGameLauncher(info => { started = info; return null; });

        var result = launcher.Launch(new GameLaunch(exe, Path.GetDirectoryName(exe)!, ["--name", "a \"b\" c", "&& del *"]));

        Assert.Equal(LaunchResult.Started, result);
        Assert.False(started!.UseShellExecute); // シェルを通さない
        Assert.Equal(exe, started.FileName);
        Assert.Equal(Path.GetDirectoryName(exe), started.WorkingDirectory);
        Assert.Equal(["--name", "a \"b\" c", "&& del *"], started.ArgumentList); // 1 つずつの引数のまま
        Assert.Equal("", started.Arguments);
        Assert.False(started.Verb is "runas"); // 昇格しない
    }

    [Fact]
    public void ProcessLauncher_ReportsElevationAndMissingFiles_WithoutElevating()
    {
        var exe = _temp.Combine("Admin.exe");
        File.WriteAllText(exe, "NOT-A-REAL-EXE");
        var elevated = new ProcessGameLauncher(_ => throw new Win32Exception(740));
        var failing = new ProcessGameLauncher(_ => throw new Win32Exception(193));
        var never = new ProcessGameLauncher(_ => throw new InvalidOperationException("呼ばれない"));

        Assert.Equal(LaunchResult.ElevationRequired, elevated.Launch(new GameLaunch(exe, _temp.Path, [])));
        Assert.Equal(LaunchResult.Failed, failing.Launch(new GameLaunch(exe, _temp.Path, [])));
        Assert.Equal(LaunchResult.NotFound, never.Launch(new GameLaunch(_temp.Combine("ない.exe"), _temp.Path, [])));
    }

    // ---- 一覧から起動する ----

    private string _ruffle = "";

    private (LibraryService Library, ShellViewModel Shell, FakeLauncher Launcher, ChoosingDialogs Dialogs) DemoShell(bool ruffle = true)
    {
        // Ruffle の代わりのダミー（偽の起動部品に渡すだけで、実行しない）
        _ruffle = _temp.Combine("app", "ruffle", "ruffle.exe");
        if (ruffle)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_ruffle)!);
            File.WriteAllText(_ruffle, "NOT-A-REAL-EXE");
        }
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        var launcher = new FakeLauncher();
        var dialogs = new ChoosingDialogs();
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), dialogs,
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), games: launcher, flashPlayer: _ruffle));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return (library, shell, launcher, dialogs);
    }

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal));

    [Fact]
    public async Task OneCandidate_LaunchesItDirectly_AndRecordsTheTime()
    {
        var (library, shell, launcher, dialogs) = DemoShell();
        var row = Row(shell, "架空のゲーム");
        Assert.Equal("起動", row.OpenMenuText);
        Assert.Equal("v1.0", row.EditionText);
        Assert.Null(library.GetProgress(row.Work));

        await shell.OpenCommand.ExecuteAsync(row);

        var launch = Assert.Single(launcher.Launched);
        Assert.EndsWith(@"架空のゲーム\Game.exe", launch.ExePath); // unins000.exe は候補にしない
        Assert.EndsWith(@"v1.0\架空のゲーム", launch.WorkingDirectory);
        Assert.Empty(launch.Arguments);
        Assert.Equal(0, dialogs.Asked); // 候補が 1 つなら尋ねない
        Assert.Contains("起動しました", shell.StatusText);
        await shell.WhenProgressSaved();
        Assert.NotNull(library.GetProgress(row.Work)); // 最後に起動した日時
        Assert.Equal(@"架空のゲーム\Game.exe", library.GetGameSettings(row.Work)!.ExePath);
    }

    [Fact]
    public async Task SeveralCandidates_AskOnce_ThenRememberTheChoice()
    {
        var (library, shell, launcher, dialogs) = DemoShell();
        var row = Row(shell, "架空のRPG");
        Assert.Equal("体験版", row.EditionText);
        dialogs.Answer = "RPG.exe";

        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal(["RPG.exe", "RPG_設定.exe"], dialogs.LastOptions);
        launcher.Exit(0, TimeSpan.FromMinutes(1));
        await shell.WhenPlayTimeSaved();
        await shell.OpenCommand.ExecuteAsync(row);

        Assert.Equal(1, dialogs.Asked); // 2 回目は保存した EXE（1 回目のプロセスが終わってから）
        Assert.Equal(2, launcher.Launched.Count);
        Assert.All(launcher.Launched, l => Assert.EndsWith(@"架空のRPG 体験版\RPG.exe", l.ExePath));
    }

    // ---- 起動の設定（v0.37.0） ----

    [Fact]
    public async Task GameSettingsDialog_SavesExeArgumentsAndWorkingFolder_WithoutLaunching()
    {
        var (library, shell, launcher, dialogs) = DemoShell();
        var row = Row(shell, "架空のRPG");
        Directory.CreateDirectory(Path.Combine(LibraryService.ResolveWorkPath(row.Work, library.GetRoots())!, "save"));
        dialogs.Settings = current => current with { ExePath = "RPG_設定.exe", Arguments = ["-window", "名前 に 空白"], WorkingDirectory = "save" };

        await shell.EditGameSettingsCommand.ExecuteAsync(row);

        Assert.Empty(launcher.Launched); // 保存するだけ
        Assert.Equal(["RPG.exe", "RPG_設定.exe"], dialogs.LastOptions);
        Assert.Equal("RPG.exe", dialogs.LastCurrent!.ExePath); // 決めていなければ最初の候補
        var saved = library.GetGameSettings(row.Work)!;
        Assert.Equal(("RPG_設定.exe", "save"), (saved.ExePath, saved.WorkingDirectory));
        Assert.Equal(["-window", "名前 に 空白"], saved.Arguments);

        await shell.OpenCommand.ExecuteAsync(row);
        var launch = Assert.Single(launcher.Launched);
        Assert.EndsWith(@"架空のRPG 体験版\RPG_設定.exe", launch.ExePath);
        Assert.EndsWith(@"架空のRPG 体験版\save", launch.WorkingDirectory);
        Assert.Equal(["-window", "名前 に 空白"], launch.Arguments);
        Assert.Equal(0, dialogs.Asked); // 設定してあれば EXE を尋ねない

        // 次に開くと、今の設定が入っている
        dialogs.Settings = null;
        await shell.EditGameSettingsCommand.ExecuteAsync(row);
        Assert.Equal(saved.Arguments, dialogs.LastCurrent!.Arguments);
        Assert.Equal("save", dialogs.LastCurrent.WorkingDirectory);
    }

    [Fact]
    public void Check_ExplainsWhatIsWrong()
    {
        var folder = _temp.Combine("ゲーム");
        Directory.CreateDirectory(Path.Combine(folder, "data"));
        string[] candidates = ["Game.exe"];

        Assert.Null(GameCandidates.Check(folder, new GameSettings("Game.exe", []), candidates));
        Assert.Null(GameCandidates.Check(folder, new GameSettings("Game.exe", [], "data"), candidates));
        Assert.Null(GameCandidates.Check(folder, new GameSettings("Game.exe", [], "."), candidates)); // 作品フォルダー自身
        Assert.Contains("候補", GameCandidates.Check(folder, new GameSettings("Other.exe", []), candidates));
        Assert.Contains("相対パス", GameCandidates.Check(folder, new GameSettings("Game.exe", [], @"..\外"), candidates));
        Assert.Contains("相対パス", GameCandidates.Check(folder, new GameSettings("Game.exe", [], @"C:\Windows"), candidates));
        Assert.Contains("見つかりません", GameCandidates.Check(folder, new GameSettings("Game.exe", [], "ない"), candidates));
        Assert.Contains("使えない文字", GameCandidates.Check(folder, new GameSettings("Game.exe", ["a\0b"]), candidates));

        // 引数の欄: 1 行に 1 つ、空の行は除く、行の中の空白・引用符はそのまま
        Assert.Equal(["-a", "b c", "\"d\""], GameCandidates.ArgumentsFromLines("-a\r\nb c\n\n\"d\"\n"));
        Assert.Empty(GameCandidates.ArgumentsFromLines(""));
    }

    // ---- 遊んだ時間（v0.37.0） ----

    [Fact]
    public async Task PlayTime_IsAddedWhenTheGameExits_AndShownOnTheCard()
    {
        var (library, shell, launcher, _) = DemoShell();
        var row = Row(shell, "架空のゲーム");
        Assert.Equal("", row.PlayTimeText);

        await shell.OpenCommand.ExecuteAsync(row);
        // 動いている間は重ねて起動しない
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のゲーム"));
        Assert.Single(launcher.Launched);
        Assert.Contains("起動中", shell.StatusText);

        launcher.Exit(0, TimeSpan.FromMinutes(90));
        await shell.WhenPlayTimeSaved();
        row = Row(shell, "架空のゲーム");
        Assert.Equal(TimeSpan.FromMinutes(90), row.Work.PlayTime);
        Assert.Equal("遊んだ時間 1 時間 30 分", row.PlayTimeText);
        Assert.Equal("プレイ 1時間30分", row.Subtitle); // カードでは短く（版数・容量の代わり）
        Assert.Contains("今回 1 時間 30 分、合計 1 時間 30 分", shell.StatusText);

        // 2 回目は足していく
        await shell.OpenCommand.ExecuteAsync(row);
        launcher.Exit(1, TimeSpan.FromMinutes(15));
        await shell.WhenPlayTimeSaved();
        Assert.Equal(TimeSpan.FromMinutes(105), Row(shell, "架空のゲーム").Work.PlayTime);
        Assert.Equal(TimeSpan.FromMinutes(105), library.ListWorks().Single(w => w.Id == row.Work.Id).PlayTime);
    }

    [Fact]
    public async Task ClosingMediaShelf_RecordsTheTimeSoFar_Once()
    {
        var (library, shell, launcher, _) = DemoShell();
        var row = Row(shell, "架空のゲーム");
        await shell.OpenCommand.ExecuteAsync(row);

        shell.StopPlaybackForExit();
        launcher.Exit(0, TimeSpan.FromHours(5)); // 閉じたあとに終わっても、もう足さない
        await shell.WhenPlayTimeSaved();

        Assert.True(library.ListWorks().Single(w => w.Id == row.Work.Id).PlayTime < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task FailedLaunch_IsNotCountedAsRunning()
    {
        var (_, shell, launcher, _) = DemoShell();
        launcher.Result = LaunchResult.Failed;
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のゲーム"));
        launcher.Result = LaunchResult.Started;

        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のゲーム"));

        Assert.Equal(2, launcher.Launched.Count);
        Assert.Contains("起動しました", shell.StatusText);
    }

    [Fact]
    public void PlayTimeText_Formats()
    {
        Assert.Equal("", PlayTimeText.Format(TimeSpan.Zero));
        Assert.Equal("1 分未満", PlayTimeText.Format(TimeSpan.FromSeconds(30)));
        Assert.Equal("45 分", PlayTimeText.Format(TimeSpan.FromMinutes(45.9)));
        Assert.Equal("26 時間 5 分", PlayTimeText.Format(TimeSpan.FromMinutes(26 * 60 + 5)));
    }

    [Fact]
    public void ProcessLauncher_ReportsHowLongTheProcessRan()
    {
        // 画面を出さない小さなプロセス（cmd の exit）で、終わったときに 1 回だけ時間が渡ることを確かめる
        var exe = _temp.Combine("Game.exe");
        File.WriteAllText(exe, "NOT-A-REAL-EXE");
        var launcher = new ProcessGameLauncher(_ => Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        }));
        var reported = new List<TimeSpan>();
        using var done = new ManualResetEventSlim();

        var result = launcher.Launch(new GameLaunch(exe, _temp.Path, []), played =>
        {
            lock (reported)
                reported.Add(played);
            done.Set();
        });

        Assert.Equal(LaunchResult.Started, result);
        Assert.True(done.Wait(TimeSpan.FromSeconds(30)));
        Thread.Sleep(200);
        Assert.Single(reported);
        Assert.True(reported[0] >= TimeSpan.Zero);
    }

    [Fact]
    public async Task CancellingTheChoice_DoesNotLaunch()
    {
        var (library, shell, launcher, dialogs) = DemoShell();
        var row = Row(shell, "架空のRPG");
        dialogs.Answer = null;

        await shell.OpenCommand.ExecuteAsync(row);

        Assert.Empty(launcher.Launched);
        Assert.Null(library.GetGameSettings(row.Work));
    }

    [Fact]
    public async Task ZipGame_IsNotLaunched_AndShownAsNotExtracted()
    {
        var (_, shell, launcher, _) = DemoShell();
        var row = Row(shell, "架空の体験版"); // EXE を含む ZIP

        Assert.Equal("未展開", row.StateLabel);
        Assert.False(row.IsGameFolder);
        await shell.OpenCommand.ExecuteAsync(row);

        Assert.Empty(launcher.Launched);
        Assert.Contains("ZIP のまま", shell.StatusText); // 展開を確かめる画面で取り消した（v0.38.0）
    }

    [Fact]
    public async Task ElevationRequired_IsReported_NotElevated()
    {
        var (_, shell, launcher, _) = DemoShell();
        launcher.Result = LaunchResult.ElevationRequired;

        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のゲーム"));

        Assert.Contains("管理者権限が必要", shell.StatusText);
    }

    // ---- Flash（SWF。Ruffle で起動する） ----

    [Fact]
    public void Candidates_UseSwf_OnlyWhenThereIsNoExe()
    {
        Assert.Equal(["game.swf", @"data\sub.swf"], GameCandidates.From([@"data\sub.swf", "game.swf", "config.xml"]));
        Assert.Equal(["Projector.exe"], GameCandidates.From(["game.swf", "Projector.exe"])); // Flash のプロジェクター（EXE）があればそちら
        Assert.Equal(["--scale", "show-all", @"C:\g\game.swf"],
            GameCandidates.ForFlash(new GameLaunch(@"C:\g\game.swf", @"C:\g", ["--scale", "show-all"]), @"C:\app\ruffle\ruffle.exe").Arguments);
        Assert.True(FileClassifier.IsLaunchBlocked("game.swf")); // 「既定のアプリで開く」では開かない
    }

    [Fact]
    public async Task SwfFile_IsAGame_LaunchedWithRuffle()
    {
        var (_, shell, launcher, dialogs) = DemoShell();
        var row = Row(shell, "架空のパズル");
        Assert.Equal((MediaKind.Game, WorkUnit.File), (row.Work.Kind, row.Work.Unit));
        Assert.Equal("起動", row.OpenMenuText);
        Assert.Equal("", row.StateLabel); // ZIP のゲームと違い「未展開」ではない

        await shell.OpenCommand.ExecuteAsync(row);

        var launch = Assert.Single(launcher.Launched);
        Assert.Equal(_ruffle, launch.ExePath);
        Assert.EndsWith(@"50_game\架空のパズル.swf", Assert.Single(launch.Arguments));
        Assert.EndsWith("50_game", launch.WorkingDirectory);
        Assert.Equal(0, dialogs.Asked);
        Assert.Contains("起動しました", shell.StatusText);
    }

    [Fact]
    public async Task SwfFolder_IsOneGame_LaunchedWithRuffle()
    {
        var (library, shell, launcher, _) = DemoShell();
        var row = Row(shell, "架空のシューティング");
        Assert.Equal((MediaKind.Game, WorkUnit.Folder), (row.Work.Kind, row.Work.Unit));
        Assert.Equal(WorkDetector.FlashFolderReason, row.Work.Reason);

        await shell.OpenCommand.ExecuteAsync(row);

        var launch = Assert.Single(launcher.Launched);
        Assert.Equal(_ruffle, launch.ExePath);
        Assert.EndsWith(@"架空のシューティング\shooting.swf", Assert.Single(launch.Arguments));
        Assert.EndsWith("架空のシューティング", launch.WorkingDirectory);
        Assert.Equal("shooting.swf", library.GetGameSettings(row.Work)!.ExePath);
    }

    [Fact]
    public async Task Swf_WithoutRuffle_ExplainsInsteadOfLaunching()
    {
        var (_, shell, launcher, _) = DemoShell(ruffle: false);

        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のパズル"));

        Assert.Empty(launcher.Launched);
        Assert.Contains("ruffle", shell.StatusText);
    }

    [Fact]
    public void GameSettings_RoundTripInTheDatabase()
    {
        var database = new CatalogDatabase(_temp.Combine("db", "library.db"));
        database.Migrate();
        var store = new CatalogStore(database);
        var rootId = store.AddRoot(new VolumeInfo("vol-1", 1, "TEST", @"X:\"), "lib", "lib").Id;
        store.ApplyScan(rootId, [new WorkCandidate("ゲーム", WorkUnit.Folder, Core.Model.MediaKind.Game, "ゲーム", "EXE", false,
            [new CandidateAsset(@"ゲーム\Game.exe", 1, DateTime.UtcNow, AssetRole.Executable, 0)])], [], DateTime.UtcNow);
        var id = store.ListWorks().Single().Id;

        store.SaveGameSettings(id, new GameSettings("Game.exe", ["-a", "b c"], "data"));

        var settings = store.GetGameSettings(id)!;
        Assert.Equal(("Game.exe", "data"), (settings.ExePath, settings.WorkingDirectory));
        Assert.Equal(["-a", "b c"], settings.Arguments);
        Assert.Null(store.GetGameSettings("ない作品"));
    }

    // ---- 偽物 ----

    private sealed class FakeLauncher : IGameLauncher
    {
        public List<GameLaunch> Launched { get; } = [];
        public LaunchResult Result { get; set; } = LaunchResult.Started;
        private readonly List<Action<TimeSpan>?> _exits = [];

        public LaunchResult Launch(GameLaunch launch, Action<TimeSpan>? exited = null)
        {
            Launched.Add(launch);
            _exits.Add(Result == LaunchResult.Started ? exited : null);
            return Result;
        }

        /// <summary>index 番目に起動したプロセスが played だけ動いて終わったことにする。</summary>
        public void Exit(int index, TimeSpan played) => _exits[index]!(played);
    }

    private sealed class ChoosingDialogs : IDialogService
    {
        public string? Answer { get; set; }
        public int Asked { get; private set; }
        public IReadOnlyList<string>? LastOptions { get; private set; }
        public string? LastSelected { get; private set; }

        /// <summary>起動の設定の画面の答え（null ならキャンセル）。</summary>
        public Func<GameSettings, GameSettings>? Settings { get; set; }
        public GameSettings? LastCurrent { get; private set; }

        public GameSettings? EditGameSettings(string heading, IReadOnlyList<string> candidates, GameSettings current,
            Func<GameSettings, string?> validate)
        {
            (LastOptions, LastCurrent) = (candidates, current);
            if (Settings?.Invoke(current) is not { } edited)
                return null;
            Assert.Null(validate(edited));
            return edited;
        }

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Asked++;
            (LastOptions, LastSelected) = (options, selected);
            return Answer;
        }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }
}
