using System.IO;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Services;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// 似ている動画の見本とテスト用の、架空の動画。ファイルの中身は読まず、名前ごとに決めた「映画の番号・始まりの秒・情報」から、
/// 場面（7 秒ごとに変わる）を答える。同じ映画の同じ時刻は、どの版でも同じ絵になる。
/// </summary>
public sealed class DemoVideos(IReadOnlyDictionary<string, (int Movie, double Start, VideoInfo Info)> videos) : IVideoReader, IImageEmbedder
{
    private const int SceneSeconds = 7;

    /// <summary>コマを取り出した動画（覚えたものを読み直さないかを確かめる）。</summary>
    public List<string> Extracted { get; } = [];

    public string ModelName => "demo";

    public VideoInfo? Probe(string path, CancellationToken cancel) => videos.TryGetValue(NameOf(path), out var video) ? video.Info : null;

    /// <summary>写し（「… - コピー」）も同じ動画。</summary>
    private static string NameOf(string path) => Path.GetFileName(path).Replace(" - コピー", "", StringComparison.Ordinal);

    public IReadOnlyList<byte[]?> Frames(string path, IReadOnlyList<double> seconds, CancellationToken cancel)
    {
        lock (Extracted)
            Extracted.Add(Path.GetFileName(path));
        var (movie, start, _) = videos[NameOf(path)];
        return [.. seconds.Select(s => Frame((byte)movie, (byte)((s + start) / SceneSeconds)))];
    }

    private static byte[] Frame(byte movie, byte scene)
    {
        var rgb = new byte[OnnxImageEmbedder.Size * OnnxImageEmbedder.Size * 3];
        for (var i = 0; i < rgb.Length; i++)
            rgb[i] = (byte)(i / 3 % 2 * 255);
        (rgb[0], rgb[1]) = (movie, scene);
        return rgb;
    }

    public ImageEmbedding Embed(string imagePath) => throw new InvalidDataException("見本の動画だけを読みます");

    public float[] EmbedFrame(byte[] rgb)
    {
        // 場面ごとに決まった、ばらばらの向き（違う場面どうしの一致度は 0 に近い）
        var random = new Random(rgb[0] * 1000 + rgb[1]);
        return OnnxImageEmbedder.Normalize([.. Enumerable.Range(0, 256).Select(_ => random.NextSingle() - 0.5f)]);
    }

    public void Dispose()
    {
    }

    /// <summary>画面の見本の動画を folder に作る。</summary>
    public static DemoVideos Create(string folder)
    {
        var videos = new Dictionary<string, (int, double, VideoInfo)>
        {
            ["架空の運動会.mov"] = (1, 0, new(724, 1920, 1080, 32_000_000, "h264")),
            ["架空の運動会_編集.mp4"] = (1, 0, new(724.4, 1920, 1080, 8_000_000, "hevc")),
            ["架空の旅.mkv"] = (3, 0, new(1510, 3840, 2160, 21_000_000, "hevc")),
            ["架空の旅_切り抜き.mp4"] = (3, 85, new(180, 1920, 1080, 6_400_000, "h264")),
            ["架空の解説.mp4"] = (5, 0, new(300, 1280, 720, 2_100_000, "h264")),
        };
        Directory.CreateDirectory(folder);
        foreach (var name in videos.Keys)
            File.WriteAllText(Path.Combine(folder, name), "見本: " + name);
        return new(videos);
    }
}
