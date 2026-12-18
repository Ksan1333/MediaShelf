namespace MediaShelf.Remote.Desk;

/// <summary>
/// Go の中でゲームを遊ぶ（2026-12-18 ユーザー「SunshineとMoonlightはなくして、アプリで完結するようにしてほしい」。ADR 0022）。
/// PC のゲームの窓の絵と音を渡し、端末のボタン・タップ・文字を PC のキーとマウスとして伝える。作るのは PC の MediaShelf（Windows の部品）。
/// </summary>
public interface IGamePlay
{
    /// <summary>
    /// after より新しい絵。変わるまで少し待ち、変わらなければ Jpeg が null のものを返す。ゲームの窓がなければ null。
    /// 長い辺を maxSide 画素までに縮め、JPEG の質 quality（1〜100）で詰める。
    /// </summary>
    Task<PlayFrame?> FrameAsync(string workId, long after, int maxSide, int quality, CancellationToken ct);

    /// <summary>キー・マウス・文字を伝える（届いた順に 1 つずつ呼ぶ）。</summary>
    Task<PlayResult> InputAsync(string workId, PlayInput input, CancellationToken ct);

    /// <summary>ゲームの音（48 kHz を 24 kHz に落とした 16 ビットのステレオの PCM。少しずつ）。窓がなければ何も返さずに終わる。</summary>
    IAsyncEnumerable<byte[]> AudioAsync(string workId, CancellationToken ct);

    /// <summary>端末が離れた：押したままのキー・マウスのボタンを離す。</summary>
    void Release(string workId);

    /// <summary>PC がロックされているか（ロック中はキーもマウスもゲームに届かず、絵も変わらない）。</summary>
    bool IsLocked { get; }
}

/// <summary>ゲームの窓の絵（Seq は変わるたびに増える番号）。</summary>
public sealed record PlayFrame(long Seq, byte[]? Jpeg);

/// <summary>押した・離したキー（<see cref="PlayKeys.All"/> のどれか）・マウス（x・y は窓の中の 0〜1）・打つ文字。</summary>
public sealed record PlayInput(IReadOnlyList<PlayKey> Keys, PlayPointer? Pointer, string? Text = null);

public sealed record PlayKey(string Key, bool Down);

/// <summary>Act は down・move・up。</summary>
public sealed record PlayPointer(string Act, double X, double Y);

public enum PlayResult
{
    /// <summary>伝えた。</summary>
    Done,

    /// <summary>ゲームの窓がない。</summary>
    NoWindow,

    /// <summary>ゲームの窓を前に出せなかった（キーはほかの窓に届いてしまうので送らなかった）。</summary>
    NotInFront,
}

/// <summary>端末から押せるキー。英字・数字・矢印・F1〜F12 と、ゲームで使う決まったキーだけ（Windows キーなどは押せない）。</summary>
public static class PlayKeys
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        Enumerable.Range('a', 26).Select(c => ((char)c).ToString())
            .Concat(Enumerable.Range(0, 10).Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            .Concat(Enumerable.Range(1, 12).Select(n => $"f{n}"))
            .Concat(["up", "down", "left", "right", "shift", "ctrl", "alt", "enter", "esc", "space", "tab", "backspace", "pageup", "pagedown", "home", "end", "insert", "delete"]),
        StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> PointerActs = new HashSet<string>(StringComparer.Ordinal) { "down", "move", "up" };

    /// <summary>一度に打てる文字の数。</summary>
    public const int MaxText = 200;
}
