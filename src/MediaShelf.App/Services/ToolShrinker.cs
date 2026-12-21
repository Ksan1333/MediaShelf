using System.IO;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>容量を減らす変換をするもの（テストでは偽物に替える）。</summary>
public interface IShrinker
{
    /// <summary>変換して確かめ、できたファイルを output に拡張子を付けて置く。</summary>
    /// <param name="fit">動画を縮める先（null なら縦横を変えない）。</param>
    ShrinkResult Convert(string source, string output, ShrinkKind kind, (double Start, double Seconds)? from, IProgress<double>? progress, CancellationToken cancel, ShrinkFit? fit);

    /// <summary>その秒の絵（画像ならそのもの）を PNG で。取り出せなければ null。</summary>
    byte[]? Frame(string path, double seconds, CancellationToken cancel);
}

/// <summary>動画は ffmpeg、画像は Skia で変換する。</summary>
public sealed class ToolShrinker(string? ffmpeg) : IShrinker
{
    public ShrinkResult Convert(string source, string output, ShrinkKind kind, (double Start, double Seconds)? from, IProgress<double>? progress, CancellationToken cancel, ShrinkFit? fit) =>
        kind == ShrinkKind.Picture ? PictureShrinker.Convert(source, output)
        : ffmpeg is null ? new(null, 0, "変換できませんでした: ffmpeg が見つかりません")
        : new VideoShrinker(ffmpeg).Convert(source, output, kind, from, progress, cancel, fit);

    public byte[]? Frame(string path, double seconds, CancellationToken cancel)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".png" or ".bmp" or ".webp"))
            return ffmpeg is null ? null : new VideoShrinker(ffmpeg).Frame(path, seconds, cancel);
        using var picture = SKBitmap.Decode(path);
        using var data = picture?.Encode(SKEncodedImageFormat.Png, 100);
        return data?.ToArray();
    }
}
