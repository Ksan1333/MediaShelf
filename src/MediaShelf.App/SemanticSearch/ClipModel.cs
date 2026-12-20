using System.IO;
using MediaShelf.App.AiTagging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace MediaShelf.App.SemanticSearch;

/// <summary>画像と言葉を同じベクトルにする（テストでは偽物に替える）。長さは 1。</summary>
public interface ISemanticModel : IDisposable
{
    string ModelName { get; }

    float[] EmbedImage(string path);

    float[] EmbedText(string text);
}

/// <summary>
/// LINE ヤフーの clip-japanese-base-v2（Apache-2.0）。アプリに入れるのは計算の設計図（clip-image.onnx・clip-text.onnx。tools/clip-export.py で作る）だけで、
/// 重みは配布元の model.safetensors を、設計図と同じフォルダーに置いてそのまま読む。画像も言葉も外へ送らない。
/// </summary>
public sealed class ClipModel : ISemanticModel
{
    public const string ImageFile = "clip-image.onnx", TextFile = "clip-text.onnx", WeightsFile = "model.safetensors", WordsFile = "spiece.model";

    /// <summary>ベクトルの数。</summary>
    public const int Dimensions = 256;

    private const int Size = 224;
    private static readonly float[] Mean = [0.48145466f, 0.4578275f, 0.40821073f];
    private static readonly float[] Deviation = [0.26862954f, 0.26130258f, 0.27577711f];

    private readonly Lazy<InferenceSession> _image, _text;
    private readonly Lazy<ClipTokenizer> _words;

    /// <param name="threads">画像を 1 枚ずつ計算するときに使うスレッドの数（裏で動くので、全部は使わない）。</param>
    public ClipModel(string folder, int threads)
    {
        // 探すだけなら言葉の側だけ、索引を作るときは画像の側だけを読む
        _image = new(() => Open(Path.Combine(folder, ImageFile), threads));
        _text = new(() => Open(Path.Combine(folder, TextFile), threads));
        _words = new(() => new(File.ReadAllBytes(Path.Combine(folder, WordsFile))));
    }

    public string ModelName => "clip-japanese-base-v2";

    private static InferenceSession Open(string path, int threads)
    {
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL, IntraOpNumThreads = threads };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0"); // 待つ間に CPU を使わない
        return new(path, options);
    }

    public float[] EmbedImage(string path) => EmbedPixels(Load(path));

    internal float[] EmbedPixels(float[] pixels)
    {
        using var results = _image.Value.Run([NamedOnnxValue.CreateFromTensor("pixels", new DenseTensor<float>(pixels, [1, 3, Size, Size]))]);
        return OnnxImageEmbedder.Normalize([.. results[0].AsEnumerable<float>()]);
    }

    public float[] EmbedText(string text)
    {
        var ids = Array.ConvertAll(_words.Value.Encode(text), i => (long)i);
        DenseTensor<long> Row(IEnumerable<long> values) => new(values.ToArray(), [1, ids.Length]);
        using var results = _text.Value.Run([
            NamedOnnxValue.CreateFromTensor("ids", Row(ids)),
            NamedOnnxValue.CreateFromTensor("mask", Row(ids.Select(_ => 1L))),
            NamedOnnxValue.CreateFromTensor("positions", Row(ids.Select((_, i) => (long)i)))]);
        return OnnxImageEmbedder.Normalize([.. results[0].AsEnumerable<float>()]);
    }

    /// <summary>画像をモデルの入力にする。長いほうを 224 に縮め、余りは黒で埋める。</summary>
    internal static float[] Load(string path)
    {
        using var bitmap = Decode(path);
        return Prepare(bitmap.Bytes, bitmap.Width, bitmap.Height, bitmap.RowBytes);
    }

    /// <summary>JPEG などは、要る大きさの 2 倍より小さくならない範囲で縮めて読む。</summary>
    private static SKBitmap Decode(string path)
    {
        using (var codec = SKCodec.Create(path))
            if (codec is not null)
            {
                var info = codec.Info;
                var scaled = codec.GetScaledDimensions(Math.Min(1f, Size * 2f / Math.Max(info.Width, info.Height)));
                info = (Math.Max(scaled.Width, scaled.Height) >= Size * 2 ? new SKImageInfo(scaled.Width, scaled.Height) : new SKImageInfo(info.Width, info.Height))
                    .WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Unpremul);
                var bitmap = new SKBitmap(info);
                if (codec.GetPixels(info, bitmap.GetPixels()) is SKCodecResult.Success or SKCodecResult.IncompleteInput)
                    return bitmap;
                bitmap.Dispose();
            }
        using var other = WdTagger.Decode(path); // Skia で読めない形式（HEIC など）は Windows で読む
        return other.Copy(SKColorType.Rgba8888) ?? throw new InvalidDataException("画像を読めませんでした");
    }

    internal static float[] Prepare(byte[] rgba, int width, int height, int rowBytes)
    {
        var scale = (double)Size / Math.Max(width, height);
        var (w, h) = (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
        var (left, top) = ((Size - w) / 2, (Size - h) / 2);
        var (columns, rows) = (Weights(width, w), Weights(height, h));
        // 横に縮めてから縦に縮める（Pillow と同じく、間で 0〜255 の整数に丸める）
        var wide = new float[height * w * 3];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < w; x++)
            {
                var (first, weights) = columns[x];
                for (var c = 0; c < 3; c++)
                {
                    var sum = 0f;
                    for (var i = 0; i < weights.Length; i++)
                        sum += rgba[(y * rowBytes) + ((first + i) * 4) + c] * weights[i];
                    wide[(((y * w) + x) * 3) + c] = Math.Clamp(MathF.Round(sum), 0, 255);
                }
            }
        var pixels = new float[3 * Size * Size];
        for (var c = 0; c < 3; c++)
        {
            Array.Fill(pixels, -Mean[c] / Deviation[c], c * Size * Size, Size * Size);
            for (var y = 0; y < h; y++)
            {
                var (first, weights) = rows[y];
                for (var x = 0; x < w; x++)
                {
                    var sum = 0f;
                    for (var i = 0; i < weights.Length; i++)
                        sum += wide[((((first + i) * w) + x) * 3) + c] * weights[i];
                    pixels[(c * Size * Size) + ((top + y) * Size) + left + x] = ((Math.Clamp(MathF.Round(sum), 0, 255) / 255f) - Mean[c]) / Deviation[c];
                }
            }
        }
        return pixels;
    }

    /// <summary>縮めたあとの 1 点が、元のどこからどこまでをどの割合で混ぜるか（3 次の補間。縮めるときは範囲を広げてぼかす。Pillow の BICUBIC と同じ）。</summary>
    private static (int First, float[] Weights)[] Weights(int from, int to)
    {
        var scale = (double)from / to;
        var spread = Math.Max(1, scale);
        var result = new (int, float[])[to];
        for (var i = 0; i < to; i++)
        {
            var center = (i + 0.5) * scale;
            var first = Math.Max(0, (int)(center - (2 * spread) + 0.5));
            var last = Math.Min(from, (int)(center + (2 * spread) + 0.5));
            var weights = new double[last - first];
            for (var j = 0; j < weights.Length; j++)
                weights[j] = Cubic((first + j + 0.5 - center) / spread);
            var sum = weights.Sum();
            result[i] = (first, Array.ConvertAll(weights, v => (float)(v / sum)));
        }
        return result;
    }

    private static double Cubic(double x)
    {
        x = Math.Abs(x);
        return x < 1 ? (((1.5 * x) - 2.5) * x * x) + 1 : x < 2 ? ((((-0.5 * x) + 2.5) * x) - 4) * x + 2 : 0;
    }

    public void Dispose()
    {
        if (_image.IsValueCreated)
            _image.Value.Dispose();
        if (_text.IsValueCreated)
            _text.Value.Dispose();
    }
}
