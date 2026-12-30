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

/// <summary>2026-12-31 ユーザー指摘「新着の整理で削除を推してもすぐ反映されない」: 押したらすぐ一覧から外し、ごみ箱へは裏で移す。</summary>
[Collection(ViewCollection.Name)]
public sealed class QuickDeleteTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly SlowBin _bin;
    private readonly LibraryService _library;

    public QuickDeleteTests()
    {
        _bin = new SlowBin(new FakeRecycleBin { Holding = _temp.Combine("bin") });
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            _bin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        var root = _library.AddRoot(DemoLibrary.Create(_temp.Combine("E"))).Root!.Id;
        _library.SetFolderSetting(new(root, "40_voice", FolderHandling.Inbox, null));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        _bin.Open.Set();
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
        Assert.True(shell.Recycling.IsCompleted);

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

    /// <summary>移し始めたところで止めておける・失敗させられるごみ箱。</summary>
    private sealed class SlowBin(FakeRecycleBin inner) : IRecycleBin
    {
        private int _waiting;

        public ManualResetEventSlim Open { get; } = new(true);
        public string? Error { get; set; }
        public bool IsWaiting => Volatile.Read(ref _waiting) > 0;

        public string? MoveToRecycleBin(IReadOnlyList<string> fullPaths)
        {
            Interlocked.Increment(ref _waiting);
            Open.Wait(TimeSpan.FromSeconds(20));
            Interlocked.Decrement(ref _waiting);
            return Error ?? inner.MoveToRecycleBin(fullPaths);
        }

        public string? CheckAvailable(string fullPath) => inner.CheckAvailable(fullPath);
        public IReadOnlyList<RecycledItem> List() => inner.List();
        public (IReadOnlyList<RecycledItem> Done, string? Error) Restore(IReadOnlyList<RecycledItem> items) => inner.Restore(items);
        public (IReadOnlyList<RecycledItem> Done, string? Error) Purge(IReadOnlyList<RecycledItem> items) => inner.Purge(items);
        public string? Restore(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc) => inner.Restore(fullPaths, deletedAfterUtc);
    }
}
