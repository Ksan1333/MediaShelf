namespace MediaShelf.App.Services;

/// <summary>
/// 画面のスレッドでいま何をしているかの印（2026-11-20 フリーズ対策の見張り）。
/// 重くなりうる処理の入口で <see cref="Mark"/> を呼んでおくと、画面が止まったときに <see cref="UiStallMonitor"/> が
/// 直前の操作として crash.log に書く（止まった原因を、あとで記録から見分けるため。名前と原因の番号の対応は仕様書の 11.6）。
/// 見張りを始めたあとは、画面のスレッドで呼ばれたものだけを覚える（裏のスレッドの処理は画面を止めないため）。
/// </summary>
public static class UiActivity
{
    /// <summary>覚えておく数（新しいものから）。</summary>
    public const int Keep = 3;

    /// <summary>印。<see cref="At"/> は <see cref="UiStallMonitor.Now"/> の時計（スリープの間は進まない）。</summary>
    public readonly record struct Entry(string Name, TimeSpan At);

    private static readonly object Gate = new();
    private static readonly Entry[] Recent = new Entry[Keep];
    private static int _count;
    private static int _newest = -1;
    private static int _threadId; // 0: どのスレッドの印も覚える（見張りを始める前・テスト）

    /// <summary>重くなりうる処理の入口で呼ぶ。名前（メソッドの名前など）はそのまま crash.log に出る。</summary>
    public static void Mark(string name)
    {
        var thread = Volatile.Read(ref _threadId);
        if (thread != 0 && thread != Environment.CurrentManagedThreadId)
            return;
        var at = UiStallMonitor.Now();
        lock (Gate)
        {
            // 続けて同じ名前なら時刻だけ新しくする（1 秒ごとに数え直す画面などで、ほかの印を押し出さない）
            if (_count > 0 && Recent[_newest].Name == name)
            {
                Recent[_newest] = new Entry(name, at);
                return;
            }
            _newest = (_newest + 1) % Keep;
            Recent[_newest] = new Entry(name, at);
            if (_count < Keep)
                _count++;
        }
    }

    /// <summary>覚えている印（新しい順）。</summary>
    public static IReadOnlyList<Entry> Latest()
    {
        lock (Gate)
        {
            var list = new Entry[_count];
            for (var i = 0; i < _count; i++)
                list[i] = Recent[(_newest - i + Keep) % Keep];
            return list;
        }
    }

    /// <summary>このスレッド（画面のスレッド）で呼ばれた印だけを覚えるようにする（<see cref="UiStallMonitor.Start"/> が呼ぶ）。</summary>
    public static void BindTo(int managedThreadId) => Volatile.Write(ref _threadId, managedThreadId);
}
