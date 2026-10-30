using System.Windows.Media.Imaging;

namespace MediaShelf.App.Services;

/// <summary>
/// 動く画像（GIF・WebP）。v0.33.0 から、全部のコマを先に作らず、再生しながら 1 コマずつ描く
/// （135 コマの 480×480 の GIF でも、先に作ると 119 MB になり上限で動かなかった。2026-10-30 ユーザー指摘）。
/// First は最初のコマ（動かさないときの表示）。描くのは CreateCursor の Cursor（表示する Image ごとに 1 つ）。
/// </summary>
public abstract class AnimatedImage
{
    /// <summary>コマの数の上限（これより多いものは動かさない）。</summary>
    public const int MaxFrames = 10_000;

    protected AnimatedImage(int width, int height, IReadOnlyList<TimeSpan> delays, BitmapSource first)
    {
        Width = width;
        Height = height;
        Delays = delays;
        First = first;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>各コマを出しておく時間。</summary>
    public IReadOnlyList<TimeSpan> Delays { get; }

    public int FrameCount => Delays.Count;

    /// <summary>最初のコマ（凍結済み）。</summary>
    public BitmapSource First { get; }

    /// <summary>描く位置を 1 つ作る（最初のコマを描いた状態）。UI のスレッドで使う。</summary>
    public abstract AnimationCursor CreateCursor();

    /// <summary>速すぎる指定（20ms 未満）はブラウザと同じく 0.1 秒にする。</summary>
    protected static TimeSpan DelayOf(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds < 20 ? 100 : milliseconds);

    /// <summary>GIF か動く WebP なら読む。どちらでもない・1 コマ・読めない・大きすぎるときは null。</summary>
    public static AnimatedImage? Decode(byte[] bytes, int maxSide) =>
        (AnimatedImage?)GifAnimation.Decode(bytes, maxSide) ?? WebpAnimation.Decode(bytes, maxSide);
}

/// <summary>重ね終えた画面全体（Pbgra32、1 画素 1 つの uint）を持ち、1 コマずつ進める。</summary>
public abstract class AnimationCursor : IDisposable
{
    protected AnimationCursor(int width, int height)
    {
        Width = width;
        Canvas = new uint[width * height];
    }

    public int Width { get; }

    /// <summary>出しているコマの番号。</summary>
    public int Index { get; protected set; }

    /// <summary>出しているコマの画面全体。</summary>
    public uint[] Canvas { get; }

    /// <summary>次のコマを描く（最後の次は最初に戻る）。</summary>
    public abstract void Advance();

    public virtual void Dispose()
    {
    }
}
