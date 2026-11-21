using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace MediaShelf.App.AiTagging;

/// <summary>AI が画像から読み取ったタグ（Danbooru の書き方の英語）と確からしさ（0〜1）。</summary>
public sealed record AiTagScore(string Name, float Score);

/// <summary>
/// 1 枚の画像を読んだ結果（2026-11-21）。Tags はしきい値を超えた一般・キャラクターのタグ、Ratings はモデルの年齢区分のタグ
/// （general・sensitive・questionable・explicit）とその確からしさ（年齢区分を決めるのに使い、タグにはしない）。
/// </summary>
public sealed record AiImageAnalysis(IReadOnlyList<AiTagScore> Tags, IReadOnlyList<AiTagScore> Ratings);

/// <summary>画像からタグを読み取る（テストでは偽物に替える）。読めない画像は例外にする。</summary>
public interface IImageTagger : IDisposable
{
    IReadOnlyList<AiTagScore> Tag(string imagePath);

    /// <summary>タグと、モデルの年齢区分のタグを読む（2026-11-21）。年齢区分を読まない偽物は、タグだけを返す。</summary>
    AiImageAnalysis Analyze(string imagePath) => new(Tag(imagePath), []);
}

/// <summary>selected_tags.csv の 1 行。分類は 0 = 一般、4 = キャラクター、9 = 年齢区分（タグにはせず、年齢区分を決めるのに使う）。</summary>
public sealed record WdTagLabel(string Name, int Category)
{
    public const int General = 0;
    public const int Character = 4;
    public const int Rating = 9;

    /// <summary>selected_tags.csv（tag_id,name,category,count）を読む。名前に「,」はない。</summary>
    public static IReadOnlyList<WdTagLabel> Parse(TextReader reader)
    {
        var labels = new List<WdTagLabel>();
        var header = reader.ReadLine();
        if (header is null || !header.StartsWith("tag_id,name,category", StringComparison.Ordinal))
            throw new InvalidDataException("selected_tags.csv の形が違います");
        while (reader.ReadLine() is { } line)
        {
            var cells = line.Split(',');
            if (cells.Length < 3 || !int.TryParse(cells[2], out var category))
                throw new InvalidDataException($"selected_tags.csv の行を読めません: {line}");
            labels.Add(new(cells[1], category));
        }
        return labels;
    }
}

/// <summary>
/// WD タガー v3（SmilingWolf/wd-vit-tagger-v3、Apache-2.0）を ONNX Runtime で PC の中で動かす（v0.51.0、ADR 0007）。
/// 入力は 1×高さ×幅×3 の BGR（0〜255 の float）。画像は白で正方形に埋めてから縮める。出力はタグごとの確からしさ。
/// 画像は外へ送らない。年齢区分のタグ（general / sensitive / ...）はタグにせず、作品の年齢区分を決めるのに使う（2026-11-21。<see cref="AgeRatingClassifier"/>）。
/// </summary>
public sealed class WdTagger : IImageTagger
{
    /// <summary>一般のタグを付ける確からしさ（WD タガーの例と同じ）。</summary>
    public const float GeneralThreshold = 0.35f;

    /// <summary>キャラクターのタグを付ける確からしさ（取り違えが目立つので高め。WD タガーの例と同じ）。</summary>
    public const float CharacterThreshold = 0.85f;

    private readonly InferenceSession _session;
    private readonly IReadOnlyList<WdTagLabel> _labels;
    private readonly string _inputName;
    private readonly int _size;

    public WdTagger(string modelDirectory)
    {
        using (var reader = new StreamReader(Path.Combine(modelDirectory, "selected_tags.csv")))
            _labels = WdTagLabel.Parse(reader);
        using var options = new SessionOptions { GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL };
        _session = new InferenceSession(Path.Combine(modelDirectory, "model.onnx"), options);
        var input = _session.InputMetadata.First();
        _inputName = input.Key;
        var dims = input.Value.Dimensions; // [-1, 448, 448, 3]
        _size = dims.Length == 4 && dims[1] > 0 ? dims[1] : 448;
    }

    public IReadOnlyList<AiTagScore> Tag(string imagePath) => Analyze(imagePath).Tags;

    public AiImageAnalysis Analyze(string imagePath)
    {
        using var bitmap = Decode(imagePath);
        var pixels = Preprocess(bitmap, _size);
        var tensor = new DenseTensor<float>(pixels, [1, _size, _size, 3]);
        using var results = _session.Run([NamedOnnxValue.CreateFromTensor(_inputName, tensor)]);
        var scores = results.First().AsEnumerable<float>().ToArray();
        return new(Select(_labels, scores), Ratings(_labels, scores));
    }

    /// <summary>
    /// 画像を読む（v0.52.1）。中身は .NET で読み（日本語のパスでも確実に）、Skia で読めない形式（TIFF・HEIC・AVIF など）は
    /// サムネイルと同じ Windows の読み方（WIC）で読む。どちらでも読めなければ理由を付けて InvalidDataException。
    /// </summary>
    public static SKBitmap Decode(string imagePath)
    {
        var bytes = File.ReadAllBytes(imagePath);
        using (var data = SKData.CreateCopy(bytes))
        using (var codec = SKCodec.Create(data)) // 知らない形式は null（SKBitmap.Decode は例外になる）
        {
            if (codec is not null && SKBitmap.Decode(codec) is { } bitmap)
                return bitmap;
        }
        try
        {
            var decoder = BitmapDecoder.Create(new MemoryStream(bytes, writable: false),
                BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
            var frame = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
            var result = new SKBitmap(new SKImageInfo(frame.PixelWidth, frame.PixelHeight, SKColorType.Bgra8888, SKAlphaType.Unpremul));
            frame.CopyPixels(Int32Rect.Empty, result.GetPixels(), result.ByteCount, result.RowBytes);
            return result;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException
            or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            var extension = Path.GetExtension(imagePath);
            throw new InvalidDataException(
                $"この形式（{(extension.Length > 0 ? extension : "拡張子なし")}）を読めません。HEIC・AVIF は Windows の拡張機能が要ります", ex);
        }
    }

    /// <summary>
    /// 画像を白い正方形の真ん中に置き（透明な所も白）、size×size に縮めて、BGR の順の 0〜255 の float にする（高さ×幅×3）。
    /// </summary>
    public static float[] Preprocess(SKBitmap bitmap, int size)
    {
        var side = Math.Max(bitmap.Width, bitmap.Height);
        var scale = (float)size / side;
        var (width, height) = (bitmap.Width * scale, bitmap.Height * scale);
        var dest = SKRect.Create((size - width) / 2, (size - height) / 2, width, height);
        using var square = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(square))
        using (var image = SKImage.FromBitmap(bitmap))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(image, dest, new SKSamplingOptions(SKCubicResampler.Mitchell));
        }
        var bytes = square.Bytes; // B G R A（白の上に描いたので不透明）
        var pixels = new float[size * size * 3];
        for (int i = 0, j = 0; j < pixels.Length; i += 4, j += 3)
        {
            pixels[j] = bytes[i];
            pixels[j + 1] = bytes[i + 1];
            pixels[j + 2] = bytes[i + 2];
        }
        return pixels;
    }

    /// <summary>しきい値を超えた一般・キャラクターのタグ（確からしさの高い順）。年齢区分は除く。</summary>
    public static IReadOnlyList<AiTagScore> Select(IReadOnlyList<WdTagLabel> labels, IReadOnlyList<float> scores,
        float general = GeneralThreshold, float character = CharacterThreshold)
    {
        if (scores.Count != labels.Count)
            throw new InvalidDataException($"モデルの出力の数（{scores.Count}）がタグの数（{labels.Count}）と合いません");
        var tags = new List<AiTagScore>();
        for (var i = 0; i < labels.Count; i++)
        {
            var threshold = labels[i].Category switch
            {
                WdTagLabel.General => general,
                WdTagLabel.Character => character,
                _ => float.NaN,
            };
            if (!float.IsNaN(threshold) && scores[i] >= threshold)
                tags.Add(new(labels[i].Name, scores[i]));
        }
        return tags.OrderByDescending(t => t.Score).ToList();
    }

    /// <summary>年齢区分のタグ（分類 9: general・sensitive・questionable・explicit）とその確からしさ（2026-11-21）。</summary>
    public static IReadOnlyList<AiTagScore> Ratings(IReadOnlyList<WdTagLabel> labels, IReadOnlyList<float> scores)
    {
        if (scores.Count != labels.Count)
            throw new InvalidDataException($"モデルの出力の数（{scores.Count}）がタグの数（{labels.Count}）と合いません");
        var ratings = new List<AiTagScore>();
        for (var i = 0; i < labels.Count; i++)
        {
            if (labels[i].Category == WdTagLabel.Rating)
                ratings.Add(new(labels[i].Name, scores[i]));
        }
        return ratings;
    }

    public void Dispose() => _session.Dispose();
}
