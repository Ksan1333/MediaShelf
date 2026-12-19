using System.IO;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace MediaShelf.App.AiTagging;

/// <summary>1 枚の画像のベクトル（長さ 1 にそろえたもの）と、画像の幅・高さ（ピクセル。重複の画面に出す）。</summary>
public sealed record ImageEmbedding(float[] Vector, int Width, int Height);

/// <summary>画像のベクトルを作る（テストでは偽物に替える）。読めない画像は例外にする。ほかのスレッドから同時に呼んでよい。</summary>
public interface IImageEmbedder : IDisposable
{
    /// <summary>モデルの名前（覚えたベクトルが同じモデルで作ったものかを見る）。</summary>
    string ModelName { get; }

    ImageEmbedding Embed(string imagePath);

    /// <summary>もう縮めてある RGB の画素（<see cref="OnnxImageEmbedder.Size"/> 四方。動画のコマ）のベクトル。</summary>
    float[] EmbedFrame(byte[] rgb);
}

/// <summary>
/// 画像のベクトル（2026-11-24 ユーザー希望「Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい」）。MediaShelf Pocket の
/// VectorSearchService と同じモデル（MediaPipe の image_embedder/mobilenet_v3_small/float32、Apache-2.0）を ONNX に変換したもの
/// （models\image_embedder.onnx。tf2onnx 1.17 で変換）を ONNX Runtime で PC の中で動かす。画像は外へ送らない。
/// 前処理は Pocket と同じ: 2 の累乗で縮めて読み（Android の inSampleSize。縦横とも 224 以上が残るまで）、縦横比を保たずに 224×224 へ線形で縮め
/// （MediaPipe の CPU の縮め方。ぼかさない）、RGB を 0〜1 にする。出力の 1024 個を長さ 1 にそろえる（setL2Normalize(true)）。
/// 2026-11-24 に本物の MediaPipe（Python 版）と同じ画像で比べ、一致度 0.98〜0.999 だった。
/// </summary>
public sealed class OnnxImageEmbedder : IImageEmbedder
{
    public const string FileName = "image_embedder.onnx";

    /// <summary>画像の一辺（モデルの入力）。</summary>
    public const int Size = 224;

    private readonly InferenceSession _session;
    private readonly string _inputName;

    public OnnxImageEmbedder(string modelPath)
    {
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = 1 };
        _session = new InferenceSession(modelPath, options);
        _inputName = _session.InputMetadata.First().Key;
    }

    public string ModelName => "mediapipe-mobilenet_v3_small-1";

    /// <summary>アプリの隣の models フォルダーのモデル（なければ null。開発中にモデルを置いていないときなど）。</summary>
    public static string? BundledModelPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "models", FileName);
        return File.Exists(path) ? path : null;
    }

    public ImageEmbedding Embed(string imagePath)
    {
        var (pixels, width, height) = Load(imagePath);
        return new(Run(pixels), width, height);
    }

    public float[] EmbedFrame(byte[] rgb) => Run(Array.ConvertAll(rgb, b => b / 255f));

    private float[] Run(float[] pixels)
    {
        var tensor = new DenseTensor<float>(pixels, [1, Size, Size, 3]);
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
        return Normalize(results.First().AsEnumerable<float>().ToArray());
    }

    /// <summary>長さ 1 にそろえる（長さ 0 ならそのまま）。</summary>
    public static float[] Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var v in vector)
            sum += v * v;
        if (sum <= 0)
            return vector;
        var scale = (float)(1 / Math.Sqrt(sum));
        for (var i = 0; i < vector.Length; i++)
            vector[i] *= scale;
        return vector;
    }

    /// <summary>
    /// 画像を読み、モデルの入力（224×224×3 の RGB、0〜1）と元の幅・高さにする。JPEG などは Skia で縮めて読み、Skia で読めない形式（HEIC など）は
    /// WD タガーと同じ読み方（Windows の WIC）で全体を読んでから縮める。
    /// </summary>
    public static (float[] Pixels, int Width, int Height) Load(string imagePath)
    {
        var bytes = File.ReadAllBytes(imagePath);
        SKBitmap? bitmap = null;
        int width, height;
        using (var data = SKData.CreateCopy(bytes))
        using (var codec = SKCodec.Create(data))
        {
            if (codec is not null)
            {
                (width, height) = (codec.Info.Width, codec.Info.Height);
                var sample = SampleSize(width, height);
                var info = codec.Info;
                if (sample > 1)
                {
                    var scaled = codec.GetScaledDimensions(1f / sample);
                    info = new SKImageInfo(scaled.Width, scaled.Height);
                }
                info = info.WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Unpremul);
                bitmap = new SKBitmap(info);
                var result = codec.GetPixels(info, bitmap.GetPixels());
                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    bitmap.Dispose();
                    bitmap = null;
                }
            }
            else
                (width, height) = (0, 0);
        }
        if (bitmap is null)
        {
            using var full = WdTagger.Decode(imagePath);
            (width, height) = (full.Width, full.Height);
            var sample = SampleSize(width, height);
            var info = new SKImageInfo(Math.Max(1, width / sample), Math.Max(1, height / sample), SKColorType.Rgba8888, SKAlphaType.Unpremul);
            bitmap = sample > 1 ? full.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Nearest)) : full.Copy(SKColorType.Rgba8888);
            if (bitmap is null)
                throw new InvalidDataException("画像を縮められませんでした");
        }
        using (bitmap)
        {
            if (bitmap.ColorType != SKColorType.Rgba8888)
            {
                using var converted = bitmap.Copy(SKColorType.Rgba8888);
                return (ResizeLinear(converted.Bytes, converted.Width, converted.Height, converted.RowBytes), width, height);
            }
            return (ResizeLinear(bitmap.Bytes, bitmap.Width, bitmap.Height, bitmap.RowBytes), width, height);
        }
    }

    /// <summary>
    /// 縮めて読む割合（Pocket の decodeBitmap と同じ: 縦横とも 224 より大きければ、半分の大きさを割合で割って 224 以上の間は 2 倍にする）。
    /// </summary>
    public static int SampleSize(int width, int height)
    {
        var sample = 1;
        if (height > Size || width > Size)
        {
            var (halfHeight, halfWidth) = (height / 2, width / 2);
            while (halfHeight / sample >= Size && halfWidth / sample >= Size)
                sample *= 2;
        }
        return sample;
    }

    /// <summary>
    /// RGBA の画素を 224×224 へ線形で縮め（OpenCV の INTER_LINEAR と同じく、画素の中心をそろえ、ぼかさない）、RGB の 0〜1 にする（高さ×幅×3）。
    /// 透明な所は色だけを使う（MediaPipe も RGB だけを渡す）。
    /// </summary>
    public static float[] ResizeLinear(byte[] rgba, int width, int height, int rowBytes)
    {
        var pixels = new float[Size * Size * 3];
        var (scaleX, scaleY) = ((double)width / Size, (double)height / Size);
        for (var y = 0; y < Size; y++)
        {
            var sy = (y + 0.5) * scaleY - 0.5;
            var y0 = (int)Math.Floor(sy);
            var fy = (float)(sy - y0);
            var (ya, yb) = (Math.Clamp(y0, 0, height - 1), Math.Clamp(y0 + 1, 0, height - 1));
            if (sy < 0)
                fy = 0;
            for (var x = 0; x < Size; x++)
            {
                var sx = (x + 0.5) * scaleX - 0.5;
                var x0 = (int)Math.Floor(sx);
                var fx = (float)(sx - x0);
                var (xa, xb) = (Math.Clamp(x0, 0, width - 1), Math.Clamp(x0 + 1, 0, width - 1));
                if (sx < 0)
                    fx = 0;
                var (p00, p01) = (ya * rowBytes + xa * 4, ya * rowBytes + xb * 4);
                var (p10, p11) = (yb * rowBytes + xa * 4, yb * rowBytes + xb * 4);
                var o = (y * Size + x) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var top = rgba[p00 + c] + (rgba[p01 + c] - rgba[p00 + c]) * fx;
                    var bottom = rgba[p10 + c] + (rgba[p11 + c] - rgba[p10 + c]) * fx;
                    pixels[o + c] = (top + (bottom - top) * fy) / 255f;
                }
            }
        }
        return pixels;
    }

    public void Dispose() => _session.Dispose();
}
