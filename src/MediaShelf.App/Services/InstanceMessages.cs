namespace MediaShelf.App.Services;

/// <summary>
/// 動いている MediaShelf に届いた知らせ（<see cref="OpenFileChannel"/>）を、画面のスレッドで受け取る（2026-11-22）。
/// 2 回目の起動の「前に出て」（<see cref="OpenFileChannel.ActivateMessage"/>）でも、ほかのアプリから開くファイルでも、出ている窓を前に出す。
/// 起動の途中（データを写す・DB を更新している間）に届いたファイルは預かり、窓ができてから届いた順に開く。
/// </summary>
public sealed class InstanceMessages(Action bringToFront)
{
    private readonly List<string> _waiting = [];
    private Func<string, Task>? _open;

    public Task ReceiveAsync(string message)
    {
        bringToFront();
        if (message == OpenFileChannel.ActivateMessage)
            return Task.CompletedTask;
        if (_open is null)
        {
            _waiting.Add(message);
            return Task.CompletedTask;
        }
        return _open(message);
    }

    /// <summary>窓ができた: 預かったファイルを開き、このあと届いたファイルはすぐ開く。</summary>
    public async Task ReadyAsync(Func<string, Task> open)
    {
        // 開いている間に届いたものも預かり、この順に続けて開く
        while (_waiting.Count > 0)
        {
            var path = _waiting[0];
            _waiting.RemoveAt(0);
            try
            {
                await open(path);
            }
            catch (Exception ex)
            {
                Collect.CrashLog.Write($"渡されたものを開けなかった\n{ex}"); // 1 つのために、このあと届くものまで開けなくしない
            }
        }
        _open = open;
    }
}
