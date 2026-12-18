namespace MediaShelf.Remote.Desk;

/// <summary>
/// Go の中でゲームを遊ぶ（2026-12-18 ユーザー「SunshineとMoonlightはなくして、アプリで完結するようにしてほしい」。ADR 0022）。
/// PC のゲームの窓の絵を渡し、端末のボタン・タップを PC のキーとマウスとして伝える。作るのは PC の MediaShelf（Windows の部品）。
/// </summary>
public interface IGamePlay
{
    /// <summary>
    /// after より新しい絵。変わるまで少し待ち、変わらなければ Jpeg が null のものを返す。ゲームの窓がなければ null。
    /// 長い辺を maxSide 画素までに縮める。
    /// </summary>
    Task<PlayFrame?> FrameAsync(string workId, long after, int maxSide, CancellationToken ct);

    /// <summary>キー・マウスを伝える。ゲームの窓がなければ false。</summary>
    Task<bool> InputAsync(string workId, PlayInput input, CancellationToken ct);
}

/// <summary>ゲームの窓の絵（Seq は変わるたびに増える番号）。</summary>
public sealed record PlayFrame(long Seq, byte[]? Jpeg);

/// <summary>押した・離したキー（<see cref="PlayKeys.All"/> のどれか）と、マウス（x・y は窓の中の 0〜1）。</summary>
public sealed record PlayInput(IReadOnlyList<PlayKey> Keys, PlayPointer? Pointer);

public sealed record PlayKey(string Key, bool Down);

/// <summary>Act は down・move・up。</summary>
public sealed record PlayPointer(string Act, double X, double Y);

/// <summary>端末から押せるキー。ツクール・WOLF RPG・ノベルの決定・取り消し・ダッシュ・メニューで足りるものだけ。</summary>
public static class PlayKeys
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "up", "down", "left", "right", "z", "x", "c", "a", "s", "shift", "ctrl", "enter", "esc", "space", "tab",
    };

    public static readonly IReadOnlySet<string> PointerActs = new HashSet<string>(StringComparer.Ordinal) { "down", "move", "up" };
}
