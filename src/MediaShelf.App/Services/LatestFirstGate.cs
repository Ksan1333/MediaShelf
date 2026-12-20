namespace MediaShelf.App.Services;

/// <summary>
/// 同時に動く数を抑える関所。待っているものは、あとから頼まれたまとまりを先に通す（一覧を送ったとき、通り過ぎたカードより今見えているカードを先に読む）。
/// 待つ数が capacity を超えたら、いちばん古いものから断る。
/// </summary>
internal sealed class LatestFirstGate(int slots, int capacity)
{
    /// <summary>この間に続けて頼まれたものは、ひとまとまりとして頼まれた順に通す（ミリ秒）。</summary>
    private const long BatchLength = 50;

    private readonly Lock _gate = new();
    private readonly LinkedList<(long Batch, TaskCompletionSource<bool> Turn)> _waiting = new();
    private int _free = slots;
    private long _batch;

    /// <summary>順番が来たら true（終わったら <see cref="Release"/> で返す）。断られたら false（返さない）。</summary>
    public Task<bool> EnterAsync()
    {
        TaskCompletionSource<bool>? refused = null;
        var turn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_free > 0)
            {
                _free--;
                return Task.FromResult(true);
            }
            var now = Environment.TickCount64;
            if (now - _batch > BatchLength)
                _batch = now;
            _waiting.AddLast((_batch, turn));
            if (_waiting.Count > capacity)
            {
                refused = _waiting.First!.Value.Turn;
                _waiting.RemoveFirst();
            }
        }
        refused?.SetResult(false);
        return turn.Task;
    }

    public void Release()
    {
        TaskCompletionSource<bool> next;
        lock (_gate)
        {
            if (_waiting.Last is not { } node)
            {
                _free++;
                return;
            }
            while (node.Previous is { } before && before.Value.Batch == node.Value.Batch)
                node = before;
            next = node.Value.Turn;
            _waiting.Remove(node);
        }
        next.SetResult(true);
    }
}
