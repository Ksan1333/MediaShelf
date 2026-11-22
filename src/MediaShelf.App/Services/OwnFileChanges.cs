namespace MediaShelf.App.Services;

/// <summary>
/// MediaShelf 自身がファイルを変えている間（と終わった時刻）を覚える。ファイルの変更の自動反映（ShellViewModel.Watch）が、
/// 自分で消した・移した・名前を変えた変更を拾って走査し直さないようにする（2026-11-22 ユーザー指摘「fan サイトの整理が難しい。毎回走査がはじまってないか？」:
/// 消すたびに変わったフォルダーを走査し、その走査の書き込みを次の削除が待つので、1 回のごみ箱への移動に 16〜36 秒かかっていた）。
/// 自分の操作のあとは一覧をその場で直しているので、走査は要らない。
/// </summary>
public sealed class OwnFileChanges(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private int _active;
    private long _lastEndTicks;

    /// <summary>ファイルを変える操作の間を囲む（Dispose で終わり）。</summary>
    public IDisposable Begin()
    {
        Interlocked.Increment(ref _active);
        return new Scope(this);
    }

    public T Run<T>(Func<T> change)
    {
        using (Begin())
            return change();
    }

    /// <summary>今ファイルを変えている途中か、終わってから grace 以内か。</summary>
    public bool IsActiveOrRecent(TimeSpan grace) =>
        Volatile.Read(ref _active) > 0
        || _clock.GetUtcNow().UtcTicks - Interlocked.Read(ref _lastEndTicks) < grace.Ticks;

    private void End()
    {
        Interlocked.Exchange(ref _lastEndTicks, _clock.GetUtcNow().UtcTicks);
        Interlocked.Decrement(ref _active);
    }

    private sealed class Scope(OwnFileChanges owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                owner.End();
        }
    }
}
