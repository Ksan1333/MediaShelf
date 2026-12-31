using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Remote.Desk;
using MediaShelf.Scanning;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>スマホ（MediaShelf Go）からの整理と集める（2026-12-17 ユーザー希望「MediaShelfGOでもPCと同じ操作ができるようにしたい」）。</summary>
public sealed class PhoneDeskTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeRecycleBin _recycleBin;
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _root;

    public PhoneDeskTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _recycleBin = new FakeRecycleBin { Holding = _temp.Combine("bin") };
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootId = _library.AddRoot(DemoLibrary.Create(_temp.Combine("E"))).Root!.Id;
        _root = _library.GetRoots().Single().CurrentPath!;
        Directory.CreateDirectory(Path.Combine(_root, "@tmp"));
        File.WriteAllBytes(Path.Combine(_root, "@tmp", "架空の新着動画.mp4"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(_root, "@tmp", "架空の新着音声.mp3"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    /// <summary>スマホからの操作では、PC に確認の窓を出さない（だれも押せないので止まってしまう）。</summary>
    private sealed class NoDialogs : IDialogService
    {
        public string? PickFolder(string title) => throw new InvalidOperationException("窓を出した");

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => throw new InvalidOperationException("窓を出した");

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => throw new InvalidOperationException("窓を出した");
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NoDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return shell;
    }

    private static async Task<DeskReply> AskAsync(ShellViewModel shell, string op, JsonObject? args = null, bool hideR18 = false) =>
        (await shell.AnswerPhoneAsync(new DeskRequest(op, args ?? [], hideR18)))!;

    private static string Message(DeskReply reply) => reply.Json["message"]!.GetValue<string>();

    private static JsonObject For(string id, params (string Key, JsonNode? Value)[] more)
    {
        var args = new JsonObject { ["ids"] = new JsonArray(id) };
        foreach (var (key, value) in more)
            args[key] = value;
        return args;
    }

    private static async Task<List<JsonObject>> InboxAsync(ShellViewModel shell, string media = "") =>
        [.. ((JsonArray)(await AskAsync(shell, "works", new JsonObject { ["place"] = "inbox", ["media"] = media })).Json["items"]!).Cast<JsonObject>()];

    private static string IdOf(IEnumerable<JsonObject> items, string title) => items.Single(i => i["title"]!.GetValue<string>() == title)["id"]!.GetValue<string>();

    /// <summary>整理の作品をスマホで開けるよう、サーバーに実際の場所を渡す（2026-12-17。スマホには送らない。DeskTests）。</summary>
    [Fact]
    public void Works_CarryTheirRealPlace_SoTheServerCanOpenThem() => UiThread.Run(async () =>
    {
        var items = await InboxAsync(Shell());
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.True(File.Exists(i["place"]!.GetValue<string>())));
    });

    /// <summary>同じ走査で入った曲は時刻も同じなので、新しい順でも名前の順に並べる。</summary>
    [Fact]
    public void Works_FoundInTheSameScan_AreInTheOrderOfTheirNames() => UiThread.Run(async () =>
    {
        foreach (var n in new[] { 10, 3, 1, 12, 2, 7 })
            File.WriteAllBytes(Path.Combine(_root, "@tmp", $"架空の曲 {n}.mp3"), [1, 2, 3, (byte)n]);
        _library.ScanRoot(_library.GetRoots().Single());
        var titles = (await InboxAsync(Shell())).Select(i => i["title"]!.GetValue<string>()).Where(t => t.StartsWith("架空の曲", StringComparison.Ordinal));
        Assert.Equal(["架空の曲 1", "架空の曲 2", "架空の曲 3", "架空の曲 7", "架空の曲 10", "架空の曲 12"], titles);
    });

    /// <summary>コレクション（2026-12-20）: 見る・入れる・外す。鍵付きのものは、PC で開けている間も返さない。</summary>
    [Fact]
    public void Collections_CanBeSeenAndFilled_ButLockedOnesNeverReachThePhone() => UiThread.Run(async () =>
    {
        var shell = Shell();
        shell.SetFeature(Core.Features.Feature.Collections, true);
        var inbox = await InboxAsync(shell);
        var (first, second) = (IdOf(inbox, "架空の新着動画"), IdOf(inbox, "架空の新着音声"));

        var made = await AskAsync(shell, "collect", For(first, ("name", "架空の旅")));
        Assert.Equal((200, "1 件を「架空の旅」に入れました"), (made.Status, Message(made)));
        var id = _library.ListCollections().Single().Id;
        Assert.Equal(200, (await AskAsync(shell, "collect", For(second, ("collection", id)))).Status);
        Assert.Equal("もう「架空の旅」に入っています", Message(await AskAsync(shell, "collect", For(second, ("collection", id)))));

        var inside = new JsonObject { ["place"] = "collection", ["collection"] = id, ["sort"] = "hand" };
        async Task<string[]> Inside() => [.. ((JsonArray)(await AskAsync(shell, "works", (JsonObject)inside.DeepClone())).Json["items"]!).Select(i => i!["id"]!.GetValue<string>())];
        async Task<JsonArray> List() => (JsonArray)(await AskAsync(shell, "collections")).Json["items"]!;
        Assert.Equal([first, second], await Inside());
        Assert.Equal(("架空の旅", 2), ((await List()).Single()!["name"]!.GetValue<string>(), (await List()).Single()!["count"]!.GetValue<int>()));

        var removed = await AskAsync(shell, "uncollect", For(first, ("collection", id)));
        Assert.Equal([second], await Inside());
        Assert.Equal(200, (await AskAsync(shell, "undo", new JsonObject { ["label"] = removed.Json["undo"]!.GetValue<string>() })).Status);
        Assert.Equal([first, second], await Inside());

        _library.LockCollection(id, "1234");
        Assert.True(_library.OpenLock(id, "1234"));
        Assert.Empty(await List());
        Assert.Empty(await Inside());
        Assert.Empty(await InboxAsync(shell));
        Assert.Equal(409, (await AskAsync(shell, "collect", For(first, ("name", "別のもの")))).Status);
    });

    [Fact]
    public void Inbox_IsListedByMedia_AndMovesWithUndo() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var all = (await AskAsync(shell, "works", new JsonObject { ["place"] = "inbox" })).Json;
        Assert.Equal(2, all["total"]!.GetValue<int>());
        Assert.Equal(["動画", "音声"], ((JsonArray)all["media"]!).Select(m => m!["name"]!.GetValue<string>()));
        var video = IdOf(await InboxAsync(shell, ((JsonArray)all["media"]!)[0]!["id"]!.GetValue<string>()), "架空の新着動画");

        var moved = await AskAsync(shell, "move", For(video, ("root", _rootId), ("path", "10_video")));
        Assert.Equal(200, moved.Status);
        Assert.DoesNotContain("Ctrl+Z", Message(moved));
        Assert.True(File.Exists(Path.Combine(_root, "10_video", "架空の新着動画.mp4")));
        Assert.Single(await InboxAsync(shell));
        var status = (await AskAsync(shell, "status")).Json;
        Assert.Equal(1, status["inbox"]!.GetValue<int>());

        // スマホが見ていた操作でなければ戻さない（PC であとからした操作を、知らずに戻さない）
        Assert.Equal(409, (await AskAsync(shell, "undo", new JsonObject { ["label"] = "架空の別の操作" })).Status);
        Assert.Equal(200, (await AskAsync(shell, "undo", new JsonObject { ["label"] = status["undo"]!.GetValue<string>() })).Status);
        Assert.True(File.Exists(Path.Combine(_root, "@tmp", "架空の新着動画.mp4")));
        Assert.Equal(2, (await InboxAsync(shell)).Count);
    });

    /// <summary>ゲームの起動: 候補がいくつもあれば端末に選ばせ、候補にないものは動かさない。動いている間は重ねて起動しない。</summary>
    [Fact]
    public void Game_IsLaunchedOnThePc_AndOnlyFromTheCandidates() => UiThread.Run(async () =>
    {
        var folder = _library.ListWorks().Single(w => w.Kind == MediaKind.Game && w.Title.Contains("架空のゲーム"));
        var path = _library.FullPathOf(folder, _library.GetRoots())!;
        File.WriteAllText(Directory.EnumerateFiles(path, "Game.exe", SearchOption.AllDirectories).Single().Replace("Game.exe", "Another.exe"), "NOT-A-REAL-EXE");
        _library.ScanRoot(_library.GetRoots().Single());
        var launcher = new Launcher();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NoDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), games: launcher));
        shell.Reload();
        TestShell.ShowAllMedia(shell); // ゲームのメディアは、初めは隠してある
        // 窓を見張る（本物の窓は探さない）
        var looked = new List<string>();
        var shown = false;
        shell.FindGameWindow = f => { lock (looked) looked.Add(f); return shown ? 42 : 0; };
        var woken = new List<int>(); // 起動の前に、消えている画面を点ける（そのとき、もう起動していた数）
        shell.WakeGameScreen = () => woken.Add(launcher.Launched.Count);
        shell.IsGameWindowAlive = h => shown && h == 42;
        shell.GameWindowPoll = TimeSpan.FromMilliseconds(5);
        Assert.Equal(0L, (await AskAsync(shell, "play-window", For(folder.Id))).Json["hwnd"]!.GetValue<long>()); // Go から起動していないゲームの窓は教えない
        Assert.Equal("none", (await AskAsync(shell, "play-state", For(folder.Id))).Json["state"]!.GetValue<string>());

        var asked = await AskAsync(shell, "play", For(folder.Id));
        Assert.True(asked.Json.ContainsKey("choices"), Message(asked));
        var choices = ((JsonArray)asked.Json["choices"]!).Select(c => c!.GetValue<string>()).ToList();
        Assert.Equal(2, choices.Count);
        Assert.NotNull((await AskAsync(shell, "play", For(folder.Id, ("exe", @"..\..\架空の外.exe")))).Json["choices"]);
        Assert.Empty(launcher.Launched);

        var started = await AskAsync(shell, "play", For(folder.Id, ("exe", choices.Single(c => c.EndsWith("Game.exe", StringComparison.Ordinal)))));
        Assert.Equal(200, started.Status);
        Assert.EndsWith("Game.exe", Assert.Single(launcher.Launched).ExePath);
        Assert.Equal([0], woken);
        Assert.True(shell.IsGameRunning);
        Assert.Equal("loading", (await AskAsync(shell, "play-state", For(folder.Id))).Json["state"]!.GetValue<string>());
        shown = true;
        JsonObject state;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        do
        {
            await Task.Delay(10);
            state = (await AskAsync(shell, "play-state", For(folder.Id))).Json;
        } while (state["state"]!.GetValue<string>() != "ready" && DateTime.UtcNow < deadline);
        // 窓が出たら、スマホから見るサーバーに撮る窓を教える
        Assert.Equal(42L, (await AskAsync(shell, "play-window", For(folder.Id))).Json["hwnd"]!.GetValue<long>());
        lock (looked) Assert.All(looked, f => Assert.Equal(path, f));   // ゲームのフォルダーの下の窓を探す
        // 窓がなくなったら見張りを終える
        shown = false;
        await shell.GameWatch;
        Assert.Equal("exited", (await AskAsync(shell, "play-state", For(folder.Id))).Json["state"]!.GetValue<string>());
        Assert.Equal(0L, (await AskAsync(shell, "play-window", For(folder.Id))).Json["hwnd"]!.GetValue<long>());
        Assert.Contains("もう PC で動いています", Message(await AskAsync(shell, "play", For(folder.Id))));
        Assert.Single(launcher.Launched);

        launcher.Exit!(TimeSpan.FromMinutes(3));
        await shell.WhenPlayTimeSaved();
        Assert.False(shell.IsGameRunning);
        // 窓が出ないまま終わったゲームは「exited」
        shown = false;
        shell.GameWindowWait = TimeSpan.FromMilliseconds(30);
        await AskAsync(shell, "play", For(folder.Id)); // 選んだものは覚えている
        Assert.Equal(2, launcher.Launched.Count);
        launcher.Exit!(TimeSpan.FromSeconds(5));
        await shell.WhenPlayTimeSaved();
        await shell.GameWatch;
        Assert.Equal("exited", (await AskAsync(shell, "play-state", For(folder.Id))).Json["state"]!.GetValue<string>());

        var other = IdOf(await InboxAsync(shell), "架空の新着動画");
        Assert.Equal(409, (await AskAsync(shell, "play", For(other))).Status);
    });

    /// <summary>Go の遊ぶ画面から：道具に合うボタン・作品ごとのボタン・窓が出るまでの時間・終わらせる・起動し直す（2026-12-18 ユーザー「1〜9 をやって」）。</summary>
    [Fact]
    public void Game_CanBeSetUp_Stopped_AndRestartedFromGo() => UiThread.Run(async () =>
    {
        var folder = _library.ListWorks().Single(w => w.Kind == MediaKind.Game && w.Title.Contains("架空のゲーム"));
        var path = _library.FullPathOf(folder, _library.GetRoots())!;
        var exe = Directory.EnumerateFiles(path, "Game.exe", SearchOption.AllDirectories).Single();
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(exe)!, "www", "js"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(exe)!, "www", "js", "rpg_core.js"), "// 架空");
        var launcher = new Launcher();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new NoDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")), games: launcher));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var shown = false;
        var closed = new List<nint>();
        var killed = new List<string>();
        shell.FindGameWindow = _ => shown ? 42 : 0;
        shell.WakeGameScreen = () => { };
        shell.IsGameWindowAlive = h => shown && h == 42;
        shell.GameWindowPoll = TimeSpan.FromMilliseconds(5);
        shell.CloseGameWindow = h => { closed.Add(h); return true; };
        shell.KillGameProcesses = f => { killed.Add(f); shown = false; launcher.Exit?.Invoke(TimeSpan.FromMinutes(1)); return 1; };

        var setup = (await AskAsync(shell, "play-setup", For(folder.Id))).Json;
        Assert.Equal("mv", setup["engine"]!.GetValue<string>());   // ツクール MV のフォルダー
        Assert.Null(setup["keys"]);
        Assert.Null(setup["start"]);

        var pad = new JsonObject { ["a"] = "enter", ["b"] = "esc", ["small"] = new JsonArray("shift", "q") };
        Assert.Equal(200, (await AskAsync(shell, "play-keys", For(folder.Id, ("keys", pad)))).Status);
        Assert.Equal("enter", (await AskAsync(shell, "play-setup", For(folder.Id))).Json["keys"]!["a"]!.GetValue<string>());
        var bad = new JsonObject { ["a"] = "lwin", ["b"] = "esc", ["small"] = new JsonArray() };
        Assert.Equal(409, (await AskAsync(shell, "play-keys", For(folder.Id, ("keys", bad)))).Status);   // Windows キーなどは押せない
        Assert.Equal(200, (await AskAsync(shell, "play-keys", For(folder.Id, ("keys", null)))).Status);
        Assert.Null((await AskAsync(shell, "play-setup", For(folder.Id))).Json["keys"]);

        Assert.Equal(409, (await AskAsync(shell, "play-stop", For(folder.Id))).Status);   // まだ窓がない

        await AskAsync(shell, "play", For(folder.Id, ("exe", exe.Replace(path + "\\", "", StringComparison.OrdinalIgnoreCase))));
        Assert.Single(launcher.Launched);
        await Task.Delay(30);
        shown = true;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((await AskAsync(shell, "play-state", For(folder.Id))).Json["state"]!.GetValue<string>() != "ready" && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.NotNull((await AskAsync(shell, "play-setup", For(folder.Id))).Json["start"]);   // 窓が出るまでの時間を覚えた

        Assert.Equal(200, (await AskAsync(shell, "play-stop", For(folder.Id))).Status);
        Assert.Equal([42], closed);   // まず窓に閉じてと頼む
        Assert.Empty(killed);

        var restarted = await AskAsync(shell, "play-restart", For(folder.Id));
        Assert.True(restarted.Status == 200, Message(restarted));
        Assert.Single(killed);
        Assert.Equal(2, launcher.Launched.Count);   // 終わらせてから起動し直した

        Assert.Equal(200, (await AskAsync(shell, "play-stop", For(folder.Id, ("force", true)))).Status);
        Assert.Equal(2, killed.Count);
        Assert.All(killed, f => Assert.Equal(path, f));   // ゲームのフォルダーの下だけを終わらせる
    });

    private sealed class Launcher : MediaShelf.Games.IGameLauncher
    {
        public List<MediaShelf.Games.GameLaunch> Launched { get; } = [];

        public Action<TimeSpan>? Exit { get; private set; }

        public MediaShelf.Games.LaunchResult Launch(MediaShelf.Games.GameLaunch launch, Action<TimeSpan>? exited = null)
        {
            Launched.Add(launch);
            Exit = exited;
            return MediaShelf.Games.LaunchResult.Started;
        }
    }

    [Fact]
    public void Places_AreOnlyTheMediaFolders() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var places = (await AskAsync(shell, "places")).Json;
        Assert.NotEmpty((JsonArray)places["places"]!);
        var id = IdOf(await InboxAsync(shell), "架空の新着動画");
        foreach (var path in new[] { @"..\..", @"10_video\..\..\..", @"C:\Windows", "10_video/..", @"10_video\ .. ", @"10_video\\a" })
        {
            Assert.Equal(409, (await AskAsync(shell, "move", For(id, ("root", _rootId), ("path", path)))).Status);
            Assert.Equal(409, (await AskAsync(shell, "places", new JsonObject { ["root"] = _rootId, ["path"] = path })).Status);
        }
        Assert.Equal(409, (await AskAsync(shell, "move", For(id, ("root", "架空のルート"), ("path", "10_video")))).Status);
        Assert.True(File.Exists(Path.Combine(_root, "@tmp", "架空の新着動画.mp4")));
    });

    /// <summary>作者のフォルダーは、選んだ作品の作者のものだけを出す（名前で探せば、ほかの作者のものも出る）。</summary>
    [Fact]
    public void Places_OfferOnlyTheFolderOfItsOwnAuthor() => UiThread.Run(async () =>
    {
        foreach (var folder in new[] { "作者^架空の本人", "作者^架空の別人", @"10_video\作者^架空の別人", @"10_video\シリーズ" })
            Directory.CreateDirectory(Path.Combine(_root, folder));
        Directory.CreateDirectory(Path.Combine(_root, "@tmp", "架空の本人"));
        File.WriteAllBytes(Path.Combine(_root, "@tmp", "架空の本人", "架空の作者の動画.mp4"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        var id = IdOf(await InboxAsync(shell), "架空の作者の動画");

        var first = (await AskAsync(shell, "places", new JsonObject { ["ids"] = new JsonArray(id) })).Json;
        Assert.Equal(["作者^架空の本人"], Paths(first["own"]));
        Assert.Equal("動画", (string)first["shelf"]!); // 「しまう」で入るメディア
        var inside = (await AskAsync(shell, "places", new JsonObject { ["root"] = _rootId, ["path"] = "10_video" })).Json;
        Assert.Contains(@"10_video\シリーズ", Paths(inside["places"]));
        Assert.DoesNotContain(Paths(inside["places"]), p => p.Contains("作者^", StringComparison.Ordinal));
        var found = (await AskAsync(shell, "places", new JsonObject { ["q"] = "別人" })).Json;
        Assert.Contains(@"10_video\作者^架空の別人", Paths(found["places"]));

        // しまう: 作者のフォルダーを作らずにメディアのフォルダーへ。作者は作品に付けて残す
        var moved = await AskAsync(shell, "move", For(id, ("root", "*shelf*"), ("path", "")));
        Assert.True(moved.Status == 200, Message(moved));
        Assert.True(File.Exists(Path.Combine(_root, "架空の作者の動画.mp4")));
        Assert.Contains(_library.ListWorks([id]).Single().Facts, f => f is { Field: "author", Value: "架空の本人" });
        Assert.Null((await AskAsync(shell, "places", new JsonObject { ["ids"] = new JsonArray(id) })).Json["shelf"]); // もう新着ではない

        static string[] Paths(JsonNode? list) => [.. ((JsonArray)list!).Select(p => (string)p!["path"]!)];
    });

    [Fact]
    public void Delete_GoesToTheRecycleBin_WithoutADialog() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var id = IdOf(await InboxAsync(shell), "架空の新着音声");
        var reply = await AskAsync(shell, "delete", For(id));
        Assert.True(reply.Status == 200, Message(reply));
        Assert.Single(_recycleBin.Recycled);
        Assert.Single(await InboxAsync(shell));
        Assert.Equal(409, (await AskAsync(shell, "delete", For(id))).Status); // もうない
    });

    /// <summary>
    /// 番号（ticket）を付けた頼みごと: 返事が届かずにもう一度頼まれても 2 回はせず、終わったかと「元に戻す」は番号で聞ける
    /// （2026-12-31。スマホは、押したその場で一覧から外して、裏で頼む）。
    /// </summary>
    [Fact]
    public void ATicket_RunsOnce_AndCanBeAskedAndUndone() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var id = IdOf(await InboxAsync(shell), "架空の新着音声");
        Assert.False((await AskAsync(shell, "status", new JsonObject { ["ticket"] = "t1" })).Json["known"]!.GetValue<bool>());

        var reply = await AskAsync(shell, "delete", For(id, ("ticket", "t1")));
        Assert.True(reply.Status == 200, Message(reply));
        var again = await AskAsync(shell, "delete", For(id, ("ticket", "t1")));
        Assert.Equal((200, Message(reply)), (again.Status, Message(again)));
        Assert.Single(_recycleBin.Recycled);
        var state = (await AskAsync(shell, "status", new JsonObject { ["ticket"] = "t1" })).Json;
        Assert.True(state["done"]!.GetValue<bool>() && state["ok"]!.GetValue<bool>());
        Assert.Equal(shell.UndoText, "元に戻す: " + state["undo"]!.GetValue<string>());
        Assert.Single(await InboxAsync(shell));

        var failed = await AskAsync(shell, "delete", For(id, ("ticket", "t2")));
        Assert.Equal(409, failed.Status); // もうない
        Assert.Equal("元のままです", Message(await AskAsync(shell, "undo", new JsonObject { ["of"] = "t2", ["ticket"] = "t3" })));
        Assert.Single(await InboxAsync(shell));
        Assert.Equal(409, (await AskAsync(shell, "undo", new JsonObject { ["of"] = "知らない番号", ["ticket"] = "t4" })).Status);

        Assert.Equal(200, (await AskAsync(shell, "undo", new JsonObject { ["of"] = "t1", ["ticket"] = "t5" })).Status);
        Assert.Equal(2, (await InboxAsync(shell)).Count);
        Assert.Equal(409, (await AskAsync(shell, "undo", new JsonObject { ["of"] = "t1", ["ticket"] = "t6" })).Status); // もう戻した
    });

    [Fact]
    public void Marks_Tags_AndTheName_CanBeChanged() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var id = IdOf(await InboxAsync(shell), "架空の新着動画");
        async Task<WorkSummary> AfterAsync(string op, params (string, JsonNode?)[] more)
        {
            var reply = await AskAsync(shell, op, For(id, more));
            Assert.True(reply.Status == 200, $"{op}: {Message(reply)}");
            return _library.ListWorks([id]).Single();
        }
        Assert.Equal(4, (await AfterAsync("rating", ("value", 4))).Rating);
        Assert.Equal(ColorLabel.Blue, (await AfterAsync("color", ("value", "blue"))).ColorLabel);
        Assert.True((await AfterAsync("favorite", ("on", true))).IsFavorite);
        Assert.Equal(AgeRating.R15, (await AfterAsync("age", ("value", "r15"))).EffectiveAgeRating);
        Assert.False((await AfterAsync("age", ("value", "inherit"))).AgeRatingIsManual);
        Assert.Equal(["旅", "海"], (await AfterAsync("tags", ("add", new JsonArray("旅", "海")))).Tags.OrderByDescending(t => t));
        Assert.Equal(["海"], (await AfterAsync("tags", ("remove", new JsonArray("旅")))).Tags);
        Assert.Equal(409, (await AskAsync(shell, "color", For(id, ("value", "架空の色")))).Status);
        Assert.EndsWith("架空の改名.mp4", (await AfterAsync("rename", ("name", "架空の改名"))).SourcePath);
        Assert.Equal(409, (await AskAsync(shell, "rename", For(id, ("name", "a/b")))).Status);

        // 確認済みにすると新着から消え、戻せる
        await AfterAsync("reviewed");
        Assert.Single(await InboxAsync(shell));
        await AfterAsync("unreview");
        Assert.Equal(2, (await InboxAsync(shell)).Count);
    });

    [Fact]
    public void R18_IsNeitherListedNorChanged_WhenHidden() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var id = IdOf(await InboxAsync(shell), "架空の新着動画");
        await AskAsync(shell, "age", For(id, ("value", "r18")));
        var hidden = (await AskAsync(shell, "works", new JsonObject { ["place"] = "inbox" }, hideR18: true)).Json;
        Assert.Equal(1, hidden["total"]!.GetValue<int>());
        Assert.Equal(1, (await AskAsync(shell, "status", hideR18: true)).Json["inbox"]!.GetValue<int>());
        Assert.Equal(409, (await AskAsync(shell, "delete", For(id), hideR18: true)).Status);
        Assert.Empty((JsonArray)(await AskAsync(shell, "works", For(id), hideR18: true)).Json["items"]!);
        Assert.Null(shell.PhoneThumbnail(id, hideR18: true));
    });

    [Fact]
    public void Media_IsBrowsedByFolder_AndSearched() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var first = (await AskAsync(shell, "works", new JsonObject { ["place"] = "media" })).Json;
        var media = ((JsonArray)first["media"]!).Single(m => m!["name"]!.GetValue<string>() == "音声")!["id"]!.GetValue<string>();
        async Task<JsonObject> ReadAsync(string root, string path, string q = "") =>
            (await AskAsync(shell, "works", new JsonObject { ["place"] = "media", ["media"] = media, ["root"] = root, ["path"] = path, ["q"] = q })).Json;

        // フォルダーをたどると、どの作品にも 1 回ずつ着く
        var found = new List<string>();
        async Task WalkAsync(string root, string path)
        {
            var page = await ReadAsync(root, path);
            found.AddRange(((JsonArray)page["items"]!).Select(i => i!["id"]!.GetValue<string>()));
            foreach (var folder in (JsonArray)page["folders"]!)
                await WalkAsync(folder!["root"]!.GetValue<string>(), folder["path"]!.GetValue<string>());
        }
        await WalkAsync("", "");
        var search = await ReadAsync("", "", "架空");
        Assert.NotEmpty(found);
        Assert.Equal(found.Count, found.Distinct().Count());
        Assert.Contains("架空の朗読", ((JsonArray)search["items"]!).Select(i => i!["title"]!.GetValue<string>()));
        Assert.Empty((JsonArray)search["folders"]!);

        // 全部から探すと、ほかのメディアも新着も入る
        var everywhere = (await AskAsync(shell, "works", new JsonObject { ["place"] = "all", ["q"] = "架空" })).Json;
        var titles = ((JsonArray)everywhere["items"]!).Select(i => i!["title"]!.GetValue<string>()).ToList();
        Assert.Contains("架空の朗読", titles);
        Assert.Contains("架空の新着動画", titles);
    });

    /// <summary>作者別：PC の作者別と同じ人が、件数と新しい作品の絵つきで並び、押すとその人の作品だけになる。</summary>
    [Fact]
    public void Authors_AreListed_AndTheirWorksOpen() => UiThread.Run(async () =>
    {
        foreach (var (folder, file) in new[] { ("作者^架空サークルA", "1.mp3"), ("作者^架空サークルA", "2.mp3"), ("作者^架空サークルB", "3.mp3") })
            File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "40_audio", folder)).FullName, "架空の曲 " + file), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        var all = (await AskAsync(shell, "authors", new JsonObject { ["sort"] = "count" })).Json;
        var people = ((JsonArray)all["items"]!).Cast<JsonObject>().ToList();
        Assert.Equal(people.Count, all["total"]!.GetValue<int>());
        Assert.NotEmpty(people);
        var counts = people.Select(p => p["count"]!.GetValue<int>()).ToList();
        Assert.Equal(counts.OrderDescending(), counts);

        var first = people[0];
        var name = first["name"]!.GetValue<string>();
        var works = (await AskAsync(shell, "works", new JsonObject { ["place"] = "author", ["author"] = first["key"]!.GetValue<string>() })).Json;
        Assert.Equal(counts[0], works["total"]!.GetValue<int>());
        Assert.Contains(first["cover"]!["id"]!.GetValue<string>(), ((JsonArray)works["items"]!).Select(w => w!["id"]!.GetValue<string>()));
        var found = (await AskAsync(shell, "authors", new JsonObject { ["q"] = name })).Json;
        Assert.Contains(name, ((JsonArray)found["items"]!).Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal(0, (await AskAsync(shell, "works", new JsonObject { ["place"] = "author", ["author"] = "いない架空の人" })).Json["total"]!.GetValue<int>());
    });

    /// <summary>PC で鍵を開けている間に鍵付きのコレクションへ入れた作品も、スマホの作者別からはすぐに消える。</summary>
    [Fact]
    public void Authors_DropWorksPutIntoAnOpenedLock() => UiThread.Run(async () =>
    {
        File.WriteAllBytes(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "40_audio", "作者^架空の鍵の人")).FullName, "架空の曲.mp3"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        var id = _library.CreateCollection("架空の鍵");
        _library.LockCollection(id, "1234");
        Assert.True(_library.OpenLock(id, "1234"));
        var shell = Shell();
        async Task<int> CountAsync() => (await AskAsync(shell, "authors", new JsonObject { ["q"] = "架空の鍵の人" })).Json["total"]!.GetValue<int>();
        Assert.Equal(1, await CountAsync());

        var row = shell.RowFor(_library.ListWorks().First(w => w.SourcePath.Contains("鍵の人", StringComparison.Ordinal)));
        Assert.Equal(1, await shell.AddWorksAsync(id, "架空の鍵", [row]));
        Assert.Equal(0, await CountAsync());
    });

    [Fact]
    public async Task TheChannel_CarriesRequestsAndPictures_AtTheSameTime()
    {
        var name = "MediaShelf.Desk.Test." + Guid.NewGuid().ToString("N");
        Assert.Null(await DeskChannel.SendAsync(new DeskRequest("status", [], false), default, name)); // だれも待っていない
        using var cancel = new CancellationTokenSource();
        DeskChannel.Listen(async (request, _) =>
        {
            if (request.Op == "slow")
                await Task.Delay(700);
            return request.Op == "thumb" ? new DeskReply(200, [], [1, 2, 3])
                : new DeskReply(200, new JsonObject { ["op"] = request.Op, ["hide"] = request.HideR18, ["text"] = request.Args["text"]?.DeepClone() });
        }, cancel.Token, name);
        Assert.True(SpinWait.SpinUntil(() => OpenFileChannel.PipeExists(name), TimeSpan.FromSeconds(10)));

        var slow = DeskChannel.SendAsync(new DeskRequest("slow", [], false), default, name);
        var quick = await DeskChannel.SendAsync(new DeskRequest("works", new JsonObject { ["text"] = "架空" }, true), default, name);
        Assert.False(slow.IsCompleted); // 長い頼みごとの間も、ほかに答える
        Assert.Equal("架空", quick!.Json["text"]!.GetValue<string>());
        Assert.True(quick.Json["hide"]!.GetValue<bool>());
        Assert.Equal([1, 2, 3], (await DeskChannel.SendAsync(new DeskRequest("thumb", [], false), default, name))!.Data!);
        Assert.Equal("slow", (await slow)!.Json["op"]!.GetValue<string>());
        cancel.Cancel();
    }
}

/// <summary>スマホの「集める」（本物の集めるの画面と WebView2。ページはこの PC の中の架空のもの）。</summary>
[Collection(ViewCollection.Name)]
public sealed class PhoneCollectTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static string Folder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "FakeSites");

    [Fact]
    public void TheSiteList_IsReadInTheBackground_AndSaved() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false);
        var html = File.ReadAllText(Path.Combine(Folder(), "rule34video.html"));
        var opened = new List<string>();
        var reader = new SiteReader(() => Task.FromResult(collect.Environment), () => collect.Window.Handle)
        {
            Prepare = core =>
            {
                core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (_, a) =>
                {
                    var page = a.ResourceContext == CoreWebView2WebResourceContext.Document;
                    if (page)
                        opened.Add(a.Request.Uri);
                    a.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(page ? html : "")), page ? 200 : 404, page ? "OK" : "Not Found", "Content-Type: text/html; charset=utf-8");
                };
            },
        };
        collect.View.ReaderForTest = reader;
        async Task<DeskReply> Ask(string op, JsonObject? args = null, bool hide = false) =>
            (await collect.View.AnswerPhoneAsync(new DeskRequest(op, args ?? [], hide), default))!;
        JsonObject Site(params (string Key, JsonNode? Value)[] more)
        {
            var args = new JsonObject { ["source"] = Sources.Rule34Video };
            foreach (var (key, value) in more)
                args[key] = value;
            return args;
        }
        try
        {
            Assert.Equal(10, ((JsonArray)(await Ask("sites")).Json["sites"]!).Count);
            Assert.Empty((JsonArray)(await Ask("sites", hide: true)).Json["sites"]!); // 「R18 を出さない」
            await CollectWindow.WaitAsync(() => collect.Environment is not null, "ブラウザの準備");

            // ほかのサイトは開かない
            Assert.Equal(409, (await Ask("site-open", Site(("url", "https://example.com/")))).Status);
            Assert.Equal(409, (await Ask("site-open", Site(("url", "https://rule34video.com.example.com/")))).Status);
            Assert.Equal(409, (await Ask("site-open", Site(), hide: true)).Status);
            Assert.Empty(opened);

            var first = await Ask("site-open", Site());
            Assert.True(first.Status == 200, first.Json.ToJsonString());
            var items = ((JsonArray)first.Json["items"]!).Cast<JsonObject>().ToList();
            Assert.Equal(24, items.Count);
            Assert.Equal("架空の動画 1001", items[0]["title"]!.GetValue<string>()); // ページの並びのまま
            Assert.True(items[0]["picture"]!.GetValue<bool>());
            Assert.False(items[0]["seen"]!.GetValue<bool>());
            Assert.True(first.Json["more"]!.GetValue<bool>());

            // 次のページ（前に渡したものは渡さない）
            var second = await Ask("site-more", Site(("session", first.Json["session"]!.GetValue<int>())));
            var next = ((JsonArray)second.Json["items"]!).Cast<JsonObject>().ToList();
            Assert.Equal(24, next.Count);
            Assert.Empty(next.Select(i => i["id"]!.GetValue<string>()).Intersect(items.Select(i => i["id"]!.GetValue<string>())));
            Assert.Equal(409, (await Ask("site-more", Site(("session", 99)))).Status);

            // 見終わった（PC のサイトの画面と同じ印）
            Assert.Equal(200, (await Ask("site-seen", Site(("ids", new JsonArray("1001", "1002", "架空"))))).Status);
            Assert.True(collect.Store.GetStates(Sources.Rule34Video, ["1001"])["1001"].Reviewed);

            // 保存を頼む（止めておいて、待つところまで）。一覧で見せていないものは頼めない
            await Ask("pause", Site(("on", true)));
            Assert.Equal(409, (await Ask("save", Site(("ids", new JsonArray("999999"))))).Status);
            Assert.Equal(200, (await Ask("save", Site(("ids", new JsonArray("1003"))))).Status);
            var jobs = (await Ask("jobs")).Json;
            var job = Assert.Single((JsonArray)jobs["active"]!)!;
            Assert.Equal(("1003", "waiting", "架空の動画 1003"), (job["id"]!.GetValue<string>(), job["state"]!.GetValue<string>(), job["title"]!.GetValue<string>()));
            Assert.Single((JsonArray)jobs["paused"]!);
            Assert.Empty((JsonArray)(await Ask("jobs", hide: true)).Json["active"]!);

            // 整理でよく消す作者の作品は止めて、もう一度頼んだら保存する（2026-12-30）
            collect.Store.RecordItemAccounts(Sources.Rule34Video, [("1004", "artists/sample-artist", null, null, null)]);
            collect.Store.SetAuthorRule(Sources.Rule34Video, "artists/sample-artist", stop: true);
            var held = await Ask("save", Site(("ids", new JsonArray("1004"))));
            Assert.Equal(("stopped", true), (held.Json["job"]!.GetValue<string>(), held.Json["message"]!.GetValue<string>().Contains("止めました")));
            var problem = Assert.Single((JsonArray)(await Ask("jobs")).Json["problems"]!)!;
            Assert.Equal(("1004", "stopped"), (problem["id"]!.GetValue<string>(), problem["state"]!.GetValue<string>()));
            Assert.Contains("「sample artist」は、保存しないことにした作者です", problem["text"]!.GetValue<string>());
            Assert.Equal("1 件の保存を頼みました（整理でよく消す作者の 1 件は止めました）",
                (await Ask("save", Site(("ids", new JsonArray("1004", "1005"))))).Json["message"]!.GetValue<string>()); // まとめて頼んだときは、止めたまま
            Assert.Equal("waiting", (await Ask("save", Site(("ids", new JsonArray("1004"))))).Json["job"]!.GetValue<string>());
            await Ask("cancel", Site(("id", "1004")));
            await Ask("cancel", Site(("id", "1005")));

            // 2026-12-17 に「URL から保存」をなくした
            Assert.NotEqual(200, (await collect.View.AnswerPhoneAsync(new DeskRequest("save-url", new JsonObject { ["url"] = "https://example.com/watch/1" }, false), default))?.Status ?? 404);
            Assert.Equal(200, (await Ask("cancel", Site(("id", "1003")))).Status);
            Assert.Equal(404, (await Ask("pic", Site(("id", "../1003")))).Status);

            // Pawchive は、投稿日と作者の名前も渡す（2026-12-31）
            html = File.ReadAllText(Path.Combine(Folder(), "pawchive.html"));
            var posts = ((JsonArray)(await Ask("site-open", new JsonObject { ["source"] = Sources.Pawchive })).Json["items"]!).Cast<JsonObject>().ToList();
            Assert.Equal(50, posts.Count);
            Assert.Equal(("架空の投稿 700100", "架空の作者 100", "2019/3/1"), (posts[0]["title"]!.GetValue<string>(), posts[0]["author"]!.GetValue<string>(), posts[0]["posted"]!.GetValue<string>()));
            Assert.Equal((null, "2019/3/3"), (posts[2]["author"]?.GetValue<string>(), posts[2]["posted"]!.GetValue<string>())); // 控えに載っていない作者は、日付だけ
            Assert.Equal((true, false), (posts[0]["picture"]!.GetValue<bool>(), posts[6]["picture"]!.GetValue<bool>()));

            // nhentai も、前後の［ ］を外した題名と作者で並ぶ（2027-01-01）
            html = File.ReadAllText(Path.Combine(Folder(), "nhentai.html"));
            var books = ((JsonArray)(await Ask("site-open", new JsonObject { ["source"] = Sources.Nhentai })).Json["items"]!).Cast<JsonObject>().ToList();
            Assert.Equal((25, "100100", "架空の漫画 100100"), (books.Count, books[0]["id"]!.GetValue<string>(), books[0]["title"]!.GetValue<string>()));
            Assert.Equal(Nhentai.Home, opened[^1]);

            // e-hentai の作品は、hitomi.la の同じ番号の作品として、hitomi.la の題名で並ぶ（2027-01-01）。hitomi.la にない作品は、ページの題名のまま
            html = File.ReadAllText(Path.Combine(Folder(), "ehentai.html"));
            collect.Downloads.HitomiGetter = (url, _) => Task.FromResult(url.Contains("/100102.js") ? null : $$"""var galleryinfo = {"files":[],"japanese_title":"架空の本 {{Path.GetFileNameWithoutExtension(url)}}"}""");
            var shelf = (await Ask("site-open", new JsonObject { ["source"] = Sources.EHentai })).Json;
            var works = ((JsonArray)shelf["items"]!).Cast<JsonObject>().ToList();
            Assert.Equal((EHentai.Home, Sources.Hitomi, 25), (opened[^1], shelf["source"]!.GetValue<string>(), works.Count));
            Assert.Equal(["架空の本 100101", "Sample Book 100102", "架空の本 100103"], works.Take(3).Select(w => w["title"]!.GetValue<string>()));
            Assert.Equal(("sample artist", "2019/3/1"), (works[0]["author"]!.GetValue<string>(), works[0]["posted"]!.GetValue<string>()));
            Assert.Equal("waiting", (await Ask("save", new JsonObject { ["source"] = Sources.Hitomi, ["ids"] = new JsonArray("100101") })).Json["job"]!.GetValue<string>());
            var asked = collect.Downloads.Find(Sources.Hitomi, "100101")!;
            Assert.Equal(("https://hitomi.la/galleries/100101.html", "架空の本 100101"), (asked.Url, asked.Title));
        }
        finally
        {
            reader.Dispose();
            await collect.CloseAsync();
        }
    });
}
