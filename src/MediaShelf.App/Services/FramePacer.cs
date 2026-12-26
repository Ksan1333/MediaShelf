namespace MediaShelf.App.Services;

/// <summary>
/// 動く画像のコマを、経過時間に合わせて進める（v0.35.0）。タイマーは粒度（約 15.6ms）で遅れるので、
/// 画面を描くたびに「今どのコマを出すべきか」を経過時間から決める（遅れたらコマを飛ばして追いつく）。
/// 2026-10-30 ユーザー指摘: 20ms ごとの GIF が約 31ms ごとにしか進まず、遅く見えた。
/// </summary>
/// <param name="start">始めるコマの番号。</param>
public sealed class FramePacer(IReadOnlyList<TimeSpan> delays, int start = 0)
{
    /// <summary>これより遅れたら（画面から外れていた・重かった）追いつかずに今から数え直す。</summary>
    public static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);

    private TimeSpan? _due;

    /// <summary>出しているコマの番号。</summary>
    public int Index { get; private set; } = start;

    /// <summary>now の時点で進めるコマの数を返す（0 ならそのまま）。最初の呼び出しで数え始める。</summary>
    public int Advance(TimeSpan now)
    {
        if (_due is not { } due)
        {
            _due = now + delays[Index];
            return 0;
        }
        if (now - due > MaxLag)
        {
            _due = now + delays[Index];
            return 0;
        }
        var steps = 0;
        while (now >= due)
        {
            Index = (Index + 1) % delays.Count;
            due += delays[Index];
            steps++;
        }
        _due = due;
        return steps;
    }

    /// <summary>止めていた（画面から外れた）あと、次の呼び出しから数え直す。</summary>
    public void Pause() => _due = null;
}
