using System.Collections.Concurrent;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>
/// MediaShelf を 1 つだけ動かす（2026-11-22 ユーザー希望「2 回目に起動したときは、新しく開かずに 1 つ目の窓を前に出す」）。
/// ミューテックスはスレッドのものなので、2 つ目の MediaShelf は別のスレッドで試す。
/// </summary>
public sealed class SingleInstanceTests
{
    private static (string Mutex, string Pipe) Names()
    {
        var id = Guid.NewGuid().ToString("N");
        return (@"Local\MediaShelf.Instance.Test." + id, "MediaShelf.OpenFile.Test." + id);
    }

    /// <summary>別のスレッド（2 つ目の MediaShelf）で起動を試し、結果を返す（持てたミューテックスはすぐ手放す）。</summary>
    private static SingleInstanceResult ClaimElsewhere(string message, (string Mutex, string Pipe) names, TimeSpan wait)
    {
        var result = (SingleInstanceResult)(-1);
        var thread = new Thread(() =>
        {
            using var instance = SingleInstance.Claim(message, wait, names.Mutex, names.Pipe, sendTimeoutMs: 300);
            result = instance.Result;
        });
        thread.Start();
        thread.Join();
        return result;
    }

    [Fact]
    public void SecondStart_PassesTheMessageToTheRunningOne()
    {
        var names = Names();
        using var first = SingleInstance.Claim(OpenFileChannel.ActivateMessage, TimeSpan.FromSeconds(1), names.Mutex, names.Pipe, 300);
        Assert.Equal(SingleInstanceResult.Owner, first.Result); // ほかに動いていない
        using var cancel = new CancellationTokenSource();
        var received = new ConcurrentQueue<string>();
        OpenFileChannel.Listen(received.Enqueue, cancel.Token, names.Pipe);
        Assert.True(SpinWait.SpinUntil(() => OpenFileChannel.PipeExists(names.Pipe), TimeSpan.FromSeconds(10)));

        // ふつうの 2 回目の起動は「前に出て」、ほかのアプリから開くファイルはそのパスを渡して終わる
        Assert.Equal(SingleInstanceResult.Passed, ClaimElsewhere(OpenFileChannel.ActivateMessage, names, TimeSpan.FromSeconds(10)));
        Assert.Equal(SingleInstanceResult.Passed, ClaimElsewhere(@"E:\架空のフォルダー\写真.png", names, TimeSpan.FromSeconds(10)));
        Assert.Equal([OpenFileChannel.ActivateMessage, @"E:\架空のフォルダー\写真.png"], received);
        cancel.Cancel();
    }

    [Fact]
    public void SecondStart_GivesUp_WhenTheRunningOneDoesNotAnswer()
    {
        var names = Names();
        using var first = SingleInstance.Claim(OpenFileChannel.ActivateMessage, TimeSpan.FromSeconds(1), names.Mutex, names.Pipe, 300);
        Assert.Equal(SingleInstanceResult.Owner, first.Result);

        // 動いている MediaShelf が待ち受けていない（止まっている）: 開かずに知らせて終わる（2 つ目を開かない）
        Assert.Equal(SingleInstanceResult.NoAnswer, ClaimElsewhere(OpenFileChannel.ActivateMessage, names, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void SecondStart_RunsAfterTheFirstClosesOrCrashes()
    {
        var names = Names();
        // 閉じる途中（待ち受けはやめた）: 閉じ終わるまで待ってから、こちらが動く
        using var holding = new ManualResetEventSlim();
        var closing = new Thread(() =>
        {
            using var instance = SingleInstance.Claim(OpenFileChannel.ActivateMessage, TimeSpan.FromSeconds(1), names.Mutex, names.Pipe, 300);
            holding.Set();
            Thread.Sleep(700);
        });
        closing.Start();
        holding.Wait();
        Assert.Equal(SingleInstanceResult.Owner, ClaimElsewhere(OpenFileChannel.ActivateMessage, names, TimeSpan.FromSeconds(10)));
        closing.Join();

        // 落ちた（手放さずに終わった）: こちらが動く
        var crashed = new Thread(() => SingleInstance.Claim(OpenFileChannel.ActivateMessage, TimeSpan.FromSeconds(1), names.Mutex, names.Pipe, 300));
        crashed.Start();
        crashed.Join();
        Assert.Equal(SingleInstanceResult.Owner, ClaimElsewhere(OpenFileChannel.ActivateMessage, names, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task Messages_BringTheWindowToFront_AndOpenFilesOnceTheWindowIsReady()
    {
        var fronts = 0;
        var opened = new List<string>();
        var messages = new InstanceMessages(() => fronts++);

        // 起動の途中（DB を更新している間）に届いた: 前に出すだけで、ファイルは預かる
        await messages.ReceiveAsync(OpenFileChannel.ActivateMessage);
        await messages.ReceiveAsync(@"E:\架空\a.png");
        await messages.ReceiveAsync(@"E:\架空\b.mp4");
        Assert.Equal(3, fronts);
        Assert.Empty(opened);

        // 窓ができたら届いた順に開き、そのあとに届いたものはすぐ開く（「前に出て」は開かない）
        await messages.ReadyAsync(path =>
        {
            opened.Add(path);
            return Task.CompletedTask;
        });
        Assert.Equal([@"E:\架空\a.png", @"E:\架空\b.mp4"], opened);
        await messages.ReceiveAsync(@"E:\架空\c.zip");
        await messages.ReceiveAsync(OpenFileChannel.ActivateMessage);
        Assert.Equal([@"E:\架空\a.png", @"E:\架空\b.mp4", @"E:\架空\c.zip"], opened);
        Assert.Equal(5, fronts);
    }
}
