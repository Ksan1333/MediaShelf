using System.IO;
using System.Text.Json.Nodes;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Remote.Desk;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-12-31 ユーザー指摘「新着の整理で削除したり移動したり、キャンセルしたときにすぐに一覧やギャラリーに反映されない」:
/// 押したらすぐ一覧から外し（戻し）、ファイルは裏で動かす（ShellViewModel.FileWork）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class FileWorkTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly SlowBin _bin;
    private readonly SlowCopy _copy = new();
    private readonly LibraryService _library;

    public FileWorkTests()
    {
        _bin = new SlowBin(new FakeRecycleBin { Holding = _temp.Combine("bin") });
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            _bin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")))
        {
            MoveEnvironment = _copy, // 別のドライブへ移すつもり（写して照合してから、元を消す）
            AfterFileCopied = _copy.Hold,
        };
        var root = _library.AddRoot(DemoLibrary.Create(_temp.Combine("E"))).Root!.Id;
        _library.SetFolderSetting(new(root, "40_voice", FolderHandling.Inbox, null));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        _bin.Open.Set();
        _copy.Open.Set();
        _temp.Dispose();
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs()));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        TestShell.EnterInboxMedia(shell, c => c.Label == "音声"); // 3 件並ぶ（動画は 1 件だけで、消すとカードごとなくなる）
        return shell;
    }

    private bool IsOnDisk(WorkRow row)
    {
        var path = LibraryService.ResolveWorkPath(row.Work, _library.GetRoots())!;
        return File.Exists(path) || Directory.Exists(path);
    }

    private static string[] Ids(ShellViewModel shell) => [.. shell.Works.Select(w => w.Work.Id)];

    [Fact]
    public void Delete_LeavesTheListAtOnce_WhileTheFileIsStillMoving() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        Assert.True(before.Count >= 3, $"見本の作品が {before.Count} 件しかない");
        shell.SelectCommand.Execute(before[0]);
        _bin.Open.Reset();

        var first = shell.DeleteCommand.ExecuteAsync(null);
        Assert.Equal([.. before.Skip(1).Select(w => w.Work.Id)], Ids(shell)); // 押したその場で、一覧から外れている
        Assert.Equal(before[1].Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id);
        Assert.True(IsOnDisk(before[0]));

        // 移している間も、続けて消せる
        Assert.True(shell.DeleteCommand.CanExecute(null));
        var second = shell.DeleteCommand.ExecuteAsync(null);
        Assert.Equal([.. before.Skip(2).Select(w => w.Work.Id)], Ids(shell));

        // 途中で全体を読み直しても、消したものは出てこない（DB ではまだ見える）
        await shell.ReloadAsync();
        Assert.Equal([.. before.Skip(2).Select(w => w.Work.Id)], Ids(shell));
        Assert.False(first.IsCompleted);

        _bin.Open.Set();
        await Task.WhenAll(first, second);
        Assert.False(IsOnDisk(before[0]) || IsOnDisk(before[1]));
        Assert.Equal([.. before.Skip(2).Select(w => w.Work.Id)], Ids(shell));
        Assert.Equal(2, shell.UndoCount);
        Assert.True(shell.FileWork.IsCompleted);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal([.. before.Skip(1).Select(w => w.Work.Id)], Ids(shell)); // 戻すと、元の位置に出る
        Assert.True(IsOnDisk(before[1]));
    });

    [Fact]
    public void WhenItCannotBeRecycled_TheWorkComesBack_AndSaysWhy() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        _bin.Error = "使用中です";

        await shell.DeleteCommand.ExecuteAsync(before[1]);

        Assert.Equal([.. before.Select(w => w.Work.Id)], Ids(shell));
        Assert.Contains("使用中です", shell.StatusText, StringComparison.Ordinal);
        Assert.Equal(before[1].Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id); // 消えなかったことが分かるように、選んでおく
        Assert.Equal(0, shell.UndoCount);
        Assert.False(_library.IsBeingRemoved(before[1].Work.Id));
    });

    /// <summary>移している途中で Ctrl+Z を押したら、その前の操作ではなく、今消したものを戻す。</summary>
    [Fact]
    public void Undo_WaitsForTheOneStillMoving() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        await shell.DeleteCommand.ExecuteAsync(before[0]);
        _bin.Open.Reset();
        var deleting = shell.DeleteCommand.ExecuteAsync(before[1]);
        await Until(() => _bin.IsWaiting);

        Assert.StartsWith("元に戻す: 「", shell.UndoText, StringComparison.Ordinal);
        var undoing = shell.UndoCommand.ExecuteAsync(null);
        _bin.Open.Set();
        await Task.WhenAll(deleting, undoing);

        Assert.False(IsOnDisk(before[0]));
        Assert.True(IsOnDisk(before[1]));
        Assert.Equal([.. before.Skip(1).Select(w => w.Work.Id)], Ids(shell));
    });

    /// <summary>ファイルを移している途中でも、Ctrl+Z を押した分だけ、すぐ一覧に戻る。ファイルも、押した順に全部戻る。</summary>
    [Fact]
    public void Undo_PutsEachBackAtOnce_WhileFilesAreStillMoving() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        string[] all = [.. before.Select(w => w.Work.Id)];
        _bin.Open.Reset();
        Task[] deleting = [.. before.Take(3).Select(r => shell.DeleteCommand.ExecuteAsync(r))];
        await Until(() => _bin.IsWaiting);
        Assert.Equal(all.Skip(3), Ids(shell));

        var undoing = new List<Task>();
        for (var left = 2; left >= 0; left--)
        {
            Assert.True(shell.CanUndo);
            undoing.Add(shell.UndoCommand.ExecuteAsync(null));
            Assert.Equal(all.Where((_, i) => i >= 3 || i >= left), Ids(shell)); // 押したその場で、元の位置に
            Assert.Equal(all[left], ((WorkRow)shell.SelectedItem!).Work.Id);
        }
        Assert.False(shell.CanUndo);

        _bin.Open.Set();
        await Task.WhenAll([.. deleting, .. undoing]);
        Assert.All(before.Take(3), r => Assert.True(IsOnDisk(r)));
        Assert.Equal(all, Ids(shell));
        Assert.Equal(0, shell.UndoCount);
        Assert.All(before, r => Assert.False(_library.IsBeingRemoved(r.Work.Id)));
        Assert.All(_library.ListWorks(), w => Assert.NotEqual(Availability.Missing, w.Availability));
    });

    /// <summary>戻している途中（ファイルがまだごみ箱にある）の作品も、続けて消せる・名前を変えられる。</summary>
    [Fact]
    public void AfterUndo_TheWorkCanBeDeletedAgain() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        _bin.Open.Reset();
        var first = shell.DeleteCommand.ExecuteAsync(before[0]);
        await Until(() => _bin.IsWaiting);
        var undoing = shell.UndoCommand.ExecuteAsync(null);
        var again = shell.DeleteCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == before[0].Work.Id));
        Assert.DoesNotContain(before[0].Work.Id, Ids(shell));

        _bin.Open.Set();
        await Task.WhenAll(first, undoing, again);
        Assert.False(IsOnDisk(before[0]));
        Assert.DoesNotContain(before[0].Work.Id, Ids(shell));
        Assert.Equal(1, shell.UndoCount);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(IsOnDisk(before[0]));
        Assert.Equal(before[0].Work.Id, Ids(shell)[0]);
    });

    /// <summary>あとからほかの操作をしていれば、「元に戻す」はそちらから（消しているものより新しい）。</summary>
    [Fact]
    public void Undo_GoesBackInTheOrderPressed() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        _bin.Open.Reset();
        var deleting = shell.DeleteCommand.ExecuteAsync(before[0]);
        await Until(() => _bin.IsWaiting);
        Assert.Contains("をごみ箱へ移した", shell.UndoText, StringComparison.Ordinal);
        shell.SeedUndo("あとの操作");
        Assert.Equal("元に戻す: あとの操作", shell.UndoText);
        _bin.Open.Set();
        await deleting;

        Assert.Equal("元に戻す: あとの操作", shell.UndoText); // 消し終わっても、順は変わらない
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Contains("をごみ箱へ移した", shell.UndoText, StringComparison.Ordinal);
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal([.. before.Select(w => w.Work.Id)], Ids(shell));
    });

    /// <summary>ごみ箱から戻せなかったら、また一覧から外し、理由を出す。</summary>
    [Fact]
    public void WhenItCannotBeRestored_ItLeavesAgain() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        await shell.DeleteCommand.ExecuteAsync(before[0]);
        _bin.RestoreError = "ごみ箱にありません";

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.DoesNotContain(before[0].Work.Id, Ids(shell));
        Assert.Contains("ごみ箱にありません", shell.StatusText, StringComparison.Ordinal);
    });

    // ---- 入れる先へ移す ----

    /// <summary>新着の整理に画像を並べて、入れる先「保存先」を用意する。</summary>
    private (ShellViewModel Shell, List<WorkRow> Rows, MoveDestination Here) MoveShell()
    {
        var root = _library.GetRoots().Single().Root.Id;
        _library.SetFolderSetting(new(root, "40_voice", FolderHandling.Organize, null));
        _library.SetFolderSetting(new(root, "60_picture", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Path.Combine(RootPath, "80_sorted", "架空の先"));
        _library.AddMediaDefinition("保存先", "image", MediaKind.Image, ["jpg", "png"], [new MediaFolder(root, "80_sorted")], null);
        var shell = TestShell.Unhurried(TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs())));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        TestShell.EnterInboxMedia(shell);
        var rows = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        Assert.True(rows.Count >= 4, $"見本の画像が {rows.Count} 件しかない");
        return (shell, rows, shell.Destinations.Single(d => d.Header == "保存先: 80_sorted"));
    }

    private string RootPath => Path.Combine(_temp.Combine("E"), DemoLibrary.RootName);

    private string Moved(WorkRow row) => Path.Combine(RootPath, "80_sorted", Path.GetFileName(row.Work.SourcePath));

    /// <summary>移した作品は、写している間でも、すぐ一覧から外れて次が選ばれる。続けて次も移せ、終わる前にやめられる。</summary>
    [Fact]
    public void Move_LeavesTheListAtOnce_AndTheNextCanBeMoved() => UiThread.Run(async () =>
    {
        var (shell, rows, here) = MoveShell();
        string[] all = Ids(shell);
        shell.SelectCommand.Execute(rows[0]);
        _copy.Open.Reset();

        var first = shell.MoveToCommand.ExecuteAsync(here);
        Assert.Equal(all.Where(id => id != rows[0].Work.Id), Ids(shell)); // 押したその場で
        Assert.Equal(rows[1].Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id);
        await Until(() => _copy.IsWaiting);
        Assert.True(IsOnDisk(rows[0]));
        Assert.StartsWith("元に戻す: 「", shell.UndoText, StringComparison.Ordinal);

        Assert.True(shell.MoveToCommand.CanExecute(here)); // 終わるのを待たずに、次を移せる
        var second = shell.MoveToCommand.ExecuteAsync(here);
        Assert.Equal(all.Where(id => id != rows[0].Work.Id && id != rows[1].Work.Id), Ids(shell));

        await shell.ReloadAsync(); // 途中で全体を読み直しても、出てこない（DB ではまだ新着にある）
        Assert.Equal(all.Where(id => id != rows[0].Work.Id && id != rows[1].Work.Id), Ids(shell));

        var undoing = shell.UndoCommand.ExecuteAsync(null); // まだ移し始めていないほうを、やめる
        Assert.Equal(all.Where(id => id != rows[0].Work.Id), Ids(shell));
        Assert.Contains("移すのをやめました", shell.StatusText, StringComparison.Ordinal);

        _copy.Open.Set();
        await Task.WhenAll(first, second, undoing);
        Assert.True(File.Exists(Moved(rows[0])));
        Assert.False(IsOnDisk(rows[0]));
        Assert.True(IsOnDisk(rows[1]));
        Assert.False(File.Exists(Moved(rows[1])));
        Assert.Equal(all.Where(id => id != rows[0].Work.Id), Ids(shell));
        Assert.Equal(1, shell.UndoCount);
        Assert.True(shell.FileWork.IsCompleted);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(IsOnDisk(rows[0]));
        Assert.Equal(all, Ids(shell)); // 元の位置に出る
    });

    /// <summary>写している途中で「元に戻す」を押したら、すぐ一覧に戻り、ファイルも戻る。</summary>
    [Fact]
    public void Move_UndoneWhileCopying_ComesBackAtOnce() => UiThread.Run(async () =>
    {
        var (shell, rows, here) = MoveShell();
        string[] all = Ids(shell);
        shell.SelectCommand.Execute(rows[1]);
        _copy.Open.Reset();
        var moving = shell.MoveToCommand.ExecuteAsync(here);
        await Until(() => _copy.IsWaiting);

        var undoing = shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(all, Ids(shell));
        Assert.Equal(rows[1].Work.Id, ((WorkRow)shell.SelectedItem!).Work.Id);
        Assert.False(shell.CanUndo);

        _copy.Open.Set();
        await Task.WhenAll(moving, undoing);
        Assert.True(IsOnDisk(rows[1]));
        Assert.False(File.Exists(Moved(rows[1])));
        Assert.Equal(all, Ids(shell));
        Assert.Equal(rows[1].Work.SourcePath, shell.Works.Single(w => w.Work.Id == rows[1].Work.Id).Work.SourcePath);
        Assert.Contains("戻しました", shell.StatusText, StringComparison.Ordinal);
    });

    /// <summary>同じ名前のファイルが先にあって移せなければ、一覧に戻して理由を出す。続けて押した分は移る。</summary>
    [Fact]
    public void Move_ThatFails_ComesBack_AndTheOthersStillMove() => UiThread.Run(async () =>
    {
        var (shell, rows, here) = MoveShell();
        string[] all = Ids(shell);
        File.WriteAllText(Moved(rows[0]), "先にある別のファイル");
        shell.SelectCommand.Execute(rows[0]);

        var first = shell.MoveToCommand.ExecuteAsync(here);
        var second = shell.MoveToCommand.ExecuteAsync(here);
        Assert.Equal(all.Skip(2), Ids(shell));
        await Task.WhenAll(first, second);

        Assert.Equal(all.Where(id => id != rows[1].Work.Id), Ids(shell));
        Assert.True(IsOnDisk(rows[0]));
        Assert.True(File.Exists(Moved(rows[1])));
        Assert.Equal("先にある別のファイル", File.ReadAllText(Moved(rows[0])));
        Assert.Equal(1, shell.UndoCount);
    });

    /// <summary>「しまう」（ADR 0026）も、写している間にすぐ一覧から外れ、続けて次をしまえる。始める前ならやめられ、戻すと、番号を付けた名前も元に戻る。</summary>
    [Fact]
    public void Shelve_LeavesTheListAtOnce_AndCanBeCalledOffOrUndone() => UiThread.Run(async () =>
    {
        var (shell, rows, _) = MoveShell();
        string[] all = Ids(shell);
        File.WriteAllText(Moved(rows[0]), "先にある別のファイル");
        var numbered = Path.Combine(RootPath, "80_sorted", Path.GetFileNameWithoutExtension(Moved(rows[0])) + " (2)" + Path.GetExtension(Moved(rows[0])));
        shell.SelectCommand.Execute(rows[0]);
        _copy.Open.Reset();

        var first = shell.MoveToCommand.ExecuteAsync(shell.ShelfDestination);
        Assert.Equal(all.Where(id => id != rows[0].Work.Id), Ids(shell));
        Assert.EndsWith("をしまった", shell.UndoText, StringComparison.Ordinal);
        await Until(() => _copy.IsWaiting);
        var second = shell.MoveToCommand.ExecuteAsync(shell.ShelfDestination);
        Assert.Equal(all.Where(id => id != rows[0].Work.Id && id != rows[1].Work.Id), Ids(shell));
        var undoing = shell.UndoCommand.ExecuteAsync(null); // まだ始めていないほうを、やめる
        Assert.Contains("しまうのをやめました", shell.StatusText, StringComparison.Ordinal);
        Assert.Equal(all.Where(id => id != rows[0].Work.Id), Ids(shell));

        _copy.Open.Set();
        await Task.WhenAll(first, second, undoing);
        Assert.True(File.Exists(numbered), shell.StatusText);
        Assert.False(IsOnDisk(rows[0]));
        Assert.True(IsOnDisk(rows[1]));
        Assert.EndsWith("をしまった", shell.UndoText, StringComparison.Ordinal);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(IsOnDisk(rows[0]));
        Assert.False(File.Exists(numbered));
        Assert.Equal("先にある別のファイル", File.ReadAllText(Moved(rows[0])));
        Assert.Equal(all, Ids(shell));
    });

    /// <summary>名前で探して移したら欄がすぐ空き、前の移動が終わっても、探している途中の候補は消えない。</summary>
    [Fact]
    public void Move_ToASearchedFolder_FreesTheBoxAtOnce() => UiThread.Run(async () =>
    {
        var (shell, rows, _) = MoveShell();
        shell.SelectCommand.Execute(rows[0]);
        shell.DestinationQuery = "架空の先";
        await shell.SearchDestinationsAsync();
        Assert.Single(shell.DestinationResults);
        _copy.Open.Reset();

        var first = shell.MoveToFirstResultCommand.ExecuteAsync(null);
        Assert.Equal("", shell.DestinationQuery);
        Assert.DoesNotContain(rows[0].Work.Id, Ids(shell));
        shell.DestinationQuery = "架空の先";
        await shell.SearchDestinationsAsync();
        _copy.Open.Set();
        await first;
        Assert.Single(shell.DestinationResults); // 前の移動が終わっても、そのまま Enter で移せる
        await shell.MoveToFirstResultCommand.ExecuteAsync(null);

        Assert.All(rows.Take(2), r => Assert.True(File.Exists(Path.Combine(RootPath, "80_sorted", "架空の先", Path.GetFileName(r.Work.SourcePath)))));
    });

    /// <summary>ビューアで移したら、左の一覧とギャラリーからすぐ外れて次の作品になる。Ctrl+Z で、元の位置にすぐ戻る。</summary>
    [Fact]
    public void Viewer_MovingUpdatesTheListsAtOnce_AndUndoToo() => UiThread.Run(async () =>
    {
        var (shell, rows, _) = MoveShell();
        await shell.OpenItemCommand.ExecuteAsync(rows[0]);
        string[] all = Listed(shell);
        var here = shell.ActionDestinationGroups.Single(g => g.Header == "保存先").Children.Single().Children.Single(c => c.IsHere);
        _copy.Open.Reset();

        var moving = shell.ActionMoveToCommand.ExecuteAsync(here);
        Assert.Equal(all.Where(id => id != rows[0].Work.Id), Listed(shell));
        Assert.Equal(rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.DoesNotContain(rows[0].Work.Id, Ids(shell));
        await Until(() => _copy.IsWaiting);
        Assert.True(IsOnDisk(rows[0]));

        var undoing = shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(all, Listed(shell));
        Assert.Contains(rows[0].Work.Id, Ids(shell));
        _copy.Open.Set();
        await Task.WhenAll(moving, undoing);

        Assert.True(IsOnDisk(rows[0]));
        Assert.Equal(all, Listed(shell));
        shell.CloseViewerCommand.Execute(null);
    });

    // ---- スマホから ----

    /// <summary>PC が動かしている間に、スマホから続けて頼める。順番が来る前なら、やめられる（動かしている途中なら、終わってから戻す）。</summary>
    [Fact]
    public void Phone_AsksOneAfterAnother_AndCanCallOff() => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        async Task<DeskReply> Ask(string op, JsonObject args) => (await shell.AnswerPhoneAsync(new DeskRequest(op, args, false)))!;
        JsonObject Of(WorkRow row, string ticket) => new() { ["ids"] = new JsonArray(row.Work.Id), ["ticket"] = ticket };
        async Task<bool> IsDone(string ticket) => (await Ask("status", new JsonObject { ["ticket"] = ticket })).Json["done"]!.GetValue<bool>();
        _bin.Open.Reset();
        var onThePc = shell.DeleteCommand.ExecuteAsync(before[0]);
        await Until(() => _bin.IsWaiting);

        var asked = await Task.WhenAll(Ask("delete", Of(before[1], "a")), Ask("delete", Of(before[2], "b")));
        Assert.All(asked, r => Assert.True(r.Json["running"]!.GetValue<bool>())); // 待たせずに「続けています」と返す
        Assert.False(await IsDone("a"));
        Assert.Equal("取りやめました", (await Ask("undo", new JsonObject { ["of"] = "b", ["ticket"] = "c" })).Json["message"]!.GetValue<string>());

        _bin.Open.Set();
        await onThePc;
        for (var i = 0; i < 100 && !(await IsDone("a") && await IsDone("b")); i++)
            await Task.Delay(100);
        Assert.False(IsOnDisk(before[0]) || IsOnDisk(before[1]));
        Assert.True(IsOnDisk(before[2])); // やめたほう
        Assert.False((await Ask("status", new JsonObject { ["ticket"] = "b" })).Json["ok"]!.GetValue<bool>());

        Assert.Equal(200, (await Ask("undo", new JsonObject { ["of"] = "a", ["ticket"] = "d" })).Status);
        Assert.True(IsOnDisk(before[1]));
        Assert.Equal([.. before.Skip(1).Select(w => w.Work.Id)], Ids(shell));
    });

    // ---- ビューアから ----

    private async Task<(ShellViewModel Shell, List<WorkRow> Rows)> ViewerAsync(bool split = false, string folder = "60_picture", int least = 4)
    {
        var root = _library.GetRoots().Single().Root.Id;
        _library.SetFolderSetting(new(root, "40_voice", FolderHandling.Organize, null));
        _library.SetFolderSetting(new(root, folder, FolderHandling.Inbox, null));
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs()));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        TestShell.EnterInboxMedia(shell);
        var rows = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        Assert.True(rows.Count >= least, $"見本の作品が {rows.Count} 件しかない");
        shell.SplitWithGallery = split;
        await shell.OpenItemCommand.ExecuteAsync(rows[0]);
        Assert.True(shell.IsViewerOpen);
        return (shell, rows);
    }

    private static string[] Listed(ShellViewModel shell) => [.. shell.ViewerItems.Select(r => r.Work.Id)];

    /// <summary>ビューアで消したら、左の一覧とギャラリーからすぐ外れて次の作品になる。Ctrl+Z ですぐ戻る。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Viewer_UpdatesTheListsAtOnce_AndUndoToo(bool split) => UiThread.Run(async () =>
    {
        var (shell, rows) = await ViewerAsync(split);
        string[] all = Listed(shell);
        Assert.Equal(rows[0].Work.Id, all[0]);
        _bin.Open.Reset();

        var deleting = shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.Equal(all.Skip(1), Listed(shell)); // 次の作品が映るのも、ごみ箱へ移り終わるのも待たない
        Assert.Equal(all[1], shell.ViewerCurrent!.Work.Id);
        Assert.Equal(all[1], shell.ActionWork!.Work.Id);
        Assert.DoesNotContain(rows[0].Work.Id, Ids(shell));
        await Until(() => _bin.IsWaiting);
        Assert.Equal(all[1], shell.ViewerCurrent!.Work.Id);
        Assert.True(IsOnDisk(rows[0]));

        var undoing = shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(all, Listed(shell));
        Assert.Contains(rows[0].Work.Id, Ids(shell));
        Assert.Equal(all[1], shell.ViewerCurrent!.Work.Id); // 見ている作品はそのまま

        _bin.Open.Set();
        await Task.WhenAll(deleting, undoing);
        Assert.True(IsOnDisk(rows[0]));
        Assert.Equal(all, Listed(shell));
        shell.CloseViewerCommand.Execute(null);
    });

    /// <summary>消してすぐ（次の作品が映る前に）Ctrl+Z を押したら、見ていた作品のまま。ファイルも動かさない。</summary>
    [Fact]
    public void Viewer_UndoBeforeTheNextIsShown_KeepsTheViewedWork() => UiThread.Run(async () =>
    {
        var (shell, rows) = await ViewerAsync(folder: "30_manga", least: 2); // 本は、開くのに少しかかる
        string[] all = Listed(shell);

        var deleting = shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.DoesNotContain(rows[0].Work.Id, Listed(shell));
        var undoing = shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(all, Listed(shell));
        await Task.WhenAll(deleting, undoing);

        Assert.True(IsOnDisk(rows[0]));
        Assert.Equal(all, Listed(shell));
        Assert.Equal(rows[0].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.Contains(Path.GetFileNameWithoutExtension(rows[0].Work.SourcePath), shell.Viewer!.Title, StringComparison.Ordinal);
        Assert.Equal(0, shell.UndoCount);
        shell.CloseViewerCommand.Execute(null);
    });

    /// <summary>左の一覧で選んだ作品（見ている作品のほか）を消しても、見ている作品はそのまま、すぐ外れる。</summary>
    [Fact]
    public void Viewer_DeletingPicks_KeepsTheViewedWork() => UiThread.Run(async () =>
    {
        var (shell, rows) = await ViewerAsync();
        string[] all = Listed(shell);
        shell.TogglePickCommand.Execute(rows[1]);
        shell.TogglePickCommand.Execute(rows[2]);
        _bin.Open.Reset();

        var deleting = shell.WorkActionCommand.ExecuteAsync("delete");
        Assert.Equal(all.Where(id => id != rows[1].Work.Id && id != rows[2].Work.Id), Listed(shell));
        Assert.Equal(rows[0].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.False(shell.HasPicks);
        _bin.Open.Set();
        await deleting;

        Assert.False(IsOnDisk(rows[1]) || IsOnDisk(rows[2]));
        Assert.True(IsOnDisk(rows[0]));
        Assert.Equal(rows[0].Work.Id, shell.ViewerCurrent!.Work.Id);
        shell.CloseViewerCommand.Execute(null);
    });

    /// <summary>元に戻している途中の作品を開くと、ファイルが戻ってから開く（「開けません」にしない）。</summary>
    [Fact]
    public void OpeningAWorkThatIsComingBack_WaitsForItsFile() => UiThread.Run(async () =>
    {
        var (shell, rows) = await ViewerAsync();
        shell.CloseViewerCommand.Execute(null);
        await shell.DeleteCommand.ExecuteAsync(rows[2]);
        Assert.False(IsOnDisk(rows[2]));
        _bin.Open.Reset();
        _bin.HoldRestore = true;

        var undoing = shell.UndoCommand.ExecuteAsync(null);
        var opening = shell.OpenCommand.ExecuteAsync(shell.Works.Single(w => w.Work.Id == rows[2].Work.Id));
        await Until(() => _bin.IsWaiting);
        Assert.False(shell.IsViewerOpen);
        _bin.Open.Set();
        await Task.WhenAll(undoing, opening);

        Assert.True(shell.IsViewerOpen);
        Assert.Equal(rows[2].Work.Id, shell.ViewerCurrent!.Work.Id);
        shell.CloseViewerCommand.Execute(null);
    });

    /// <summary>走査中は、一覧から外しておいて、走査が終わってからごみ箱へ移す。待っている間に Ctrl+Z を押せば、消さない。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DuringAScan_ItWaits_AndCanBeCancelled(bool cancel) => UiThread.Run(async () =>
    {
        var shell = Shell();
        var before = shell.Works.ToList();
        Task? deleting = null;
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.IsScanning) || !shell.IsScanning || deleting is not null)
                return;
            deleting = shell.DeleteCommand.ExecuteAsync(before[0]);
            Assert.DoesNotContain(before[0].Work.Id, Ids(shell));
            Assert.True(IsOnDisk(before[0]));
            if (cancel)
            {
                shell.UndoCommand.Execute(null);
                Assert.Contains(before[0].Work.Id, Ids(shell));
            }
        };

        await shell.ScanAllCommand.ExecuteAsync(null);
        await deleting!;

        Assert.Equal(cancel, IsOnDisk(before[0]));
        Assert.Equal(cancel, Ids(shell).Contains(before[0].Work.Id));
        Assert.Equal(cancel ? 0 : 1, shell.UndoCount);
        Assert.Equal(!cancel, shell.CanUndo);
    });

    /// <summary>グループのカードを消したときも、すぐ外れる。消し終わると、空になった作者のフォルダーもなくなる。</summary>
    [Fact]
    public void DeletingAGroup_LeavesAtOnce() => UiThread.Run(async () =>
    {
        var shell = Shell();
        shell.CloseGroupCommand.Execute(null);
        shell.SetInboxGroupingCommand.Execute("author");
        var card = shell.Items.OfType<GroupCard>().First();
        shell.SelectCommand.Execute(card);
        _bin.Open.Reset();

        var deleting = shell.DeleteSelectedGroupsCommand.ExecuteAsync(null);
        Assert.DoesNotContain(shell.Items.OfType<GroupCard>(), c => c.Label == card.Label);
        _bin.Open.Set();
        await deleting;
        Assert.DoesNotContain(shell.Items.OfType<GroupCard>(), c => c.Label == card.Label);
        Assert.Contains(_library.ListWorks(), w => w.Availability == Availability.Missing);
    });

    /// <summary>タグの件数は、消したあとに裏で数え直す（数えている間に、次を消しても合う）。</summary>
    [Fact]
    public void TagCounts_AreRightAfterSeveralDeletes() => UiThread.Run(async () =>
    {
        foreach (var work in _library.ListWorks())
            Assert.Null(_library.SetWorkTags(work, ["架空のタグ"]));
        var shell = Shell();
        var all = _library.ListWorks().Count;
        var rows = shell.Works.Take(3).ToList();
        await Task.WhenAll(rows.Select(r => shell.DeleteCommand.ExecuteAsync(r)));
        Assert.Equal(all - 3, shell.TagItems.Single(t => t.Name == "架空のタグ").Info.Count);
    });

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
            await Task.Delay(10);
        Assert.True(done());
    }

    /// <summary>写したところで止めておける、別のドライブへの移動。</summary>
    private sealed class SlowCopy : IMoveEnvironment
    {
        private int _waiting;

        public ManualResetEventSlim Open { get; } = new(true);
        public bool IsWaiting => Volatile.Read(ref _waiting) > 0;

        public bool SameVolume(string a, string b) => false;

        public long? FreeSpace(string path) => null;

        public void Hold(string partial)
        {
            Interlocked.Increment(ref _waiting);
            Open.Wait(TimeSpan.FromSeconds(20));
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>移し始めたところで止めておける・失敗させられるごみ箱。</summary>
    private sealed class SlowBin(FakeRecycleBin inner) : IRecycleBin
    {
        private int _waiting;

        public ManualResetEventSlim Open { get; } = new(true);
        public string? Error { get; set; }
        public string? RestoreError { get; set; }
        public bool HoldRestore { get; set; }
        public bool IsWaiting => Volatile.Read(ref _waiting) > 0;

        public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
        {
            Hold();
            return Error ?? inner.MoveToRecycleBin(fullPaths);
        }

        private void Hold()
        {
            Interlocked.Increment(ref _waiting);
            Open.Wait(TimeSpan.FromSeconds(20));
            Interlocked.Decrement(ref _waiting);
        }

        public string? CheckAvailable(string fullPath) => inner.CheckAvailable(fullPath);
        public IReadOnlyList<RecycledItem> List() => inner.List();
        public (IReadOnlyList<RecycledItem> Done, string? Error) Restore(IReadOnlyList<RecycledItem> items) => inner.Restore(items);
        public (IReadOnlyList<RecycledItem> Done, string? Error) Purge(IReadOnlyList<RecycledItem> items) => inner.Purge(items);
        public string? Restore(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc)
        {
            if (HoldRestore)
                Hold();
            return RestoreError ?? inner.Restore(fullPaths, deletedAfterUtc);
        }
    }
}
