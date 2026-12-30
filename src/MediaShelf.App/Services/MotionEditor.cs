using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MediaShelf.Core.Jobs;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>コマを出す順番。</summary>
public enum MotionOrder
{
    Forward,

    /// <summary>逆再生。</summary>
    Backward,

    /// <summary>行って戻る。</summary>
    Bounce,
}

/// <summary>動く絵（GIF・動画）の編集のうち、コマの出し方（docs/design/features/edit.md）。</summary>
public sealed record MotionEdit
{
    public static readonly MotionEdit None = new();

    /// <summary>GIF のコマの長さの下限（1/100 秒）。これより短い指定は、ブラウザなどが 0.1 秒にしてしまう。</summary>
    private const int Shortest = 2;

    /// <summary>頭から切るコマの数（動画では 1/1000 秒の数）。</summary>
    public int Skip { get; init; }

    /// <summary>終わりから切るコマの数（動画では 1/1000 秒の数）。</summary>
    public int Cut { get; init; }

    public double Speed { get; init; } = 1;

    public MotionOrder Order { get; init; }

    /// <summary>出すコマの番号（元の GIF での）と、その長さ（1/100 秒）。速くして短くなりすぎるコマは抜き、全体の長さを合わせる。</summary>
    public IReadOnlyList<(int Frame, int Length)> Plan(IReadOnlyList<TimeSpan> delays)
    {
        var (first, last) = (Skip, delays.Count - 1 - Cut);
        var forward = Enumerable.Range(first, last - first + 1);
        int[] order =
        [
            .. Order == MotionOrder.Backward ? forward.Reverse() : forward,
            .. Order == MotionOrder.Bounce ? Enumerable.Range(first + 1, Math.Max(0, last - first - 1)).Reverse() : [], // 両はしは 2 回出さない
        ];
        List<(int Frame, int Length)> plan = [];
        var (time, at) = (0d, 0);
        foreach (var frame in order)
        {
            time += delays[frame].TotalMilliseconds / 10 / Speed;
            var length = (int)Math.Round(time) - at;
            if (length < Shortest)
                continue;
            plan.Add((frame, length));
            at += length;
        }
        var rest = (int)Math.Round(time) - at;
        if (plan.Count == 0)
            plan.Add((order[0], Shortest));
        else if (rest > 0)
            plan[^1] = (plan[^1].Frame, plan[^1].Length + rest);
        return plan;
    }
}

/// <summary>編集した GIF を書き出す。コマを 1 枚ずつ絵にしてから、ffmpeg で GIF か動画（MP4）にまとめる。元のファイルには触らない。</summary>
public static class MotionEditor
{
    /// <summary>GIF の 1 コマに使える色の数（透明の分を除く）。</summary>
    private const int MostColors = 255;

    /// <summary>コマを絵にするまでを、進み具合のこの割合とみなす。</summary>
    private const double DrawPart = 0.8;

    /// <summary>作ったファイルの場所（folder の中）か、できなかった理由。</summary>
    public static (string? Path, string? Problem) Make(string ffmpeg, byte[] gif, PictureEdit edit, bool video, string folder, Action<double>? progress, CancellationToken cancel)
    {
        if (GifAnimation.Decode(gif, int.MaxValue) is not { } source)
            return (null, "GIF として読めません");
        var plan = edit.Motion.Plan(source.Delays);
        var colors = DrawFrames(source, plan, edit, video, folder, p => progress?.Invoke(p * DrawPart), cancel);
        File.WriteAllText(Path.Combine(folder, "list.txt"), FrameList(plan, video));
        var made = Path.Combine(folder, video ? "made.mp4" : "made.gif");
        foreach (var arguments in video ? [VideoArguments(made)] : GifArguments(made, colors, LoopOf(gif), plan[^1].Length))
        {
            var (code, errors) = ToolProcess.Run(ffmpeg, ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", .. arguments], folder, null, cancel);
            if (code != 0)
                return (null, "書き出せませんでした: " + (errors.Split('\n').LastOrDefault(l => l.Length > 0) ?? $"ffmpeg が {code} で終わりました"));
        }
        progress?.Invoke(0.95);
        var problem = video ? CheckVideo(ffmpeg, made, edit.Result(source.Width, source.Height), plan, cancel) : CheckGif(made, edit.Result(source.Width, source.Height), plan);
        return problem is null ? (made, null) : (null, problem);
    }

    // ---- コマを絵にする ----

    /// <summary>GIF の画面全体を入れる絵。</summary>
    internal static SKBitmap CanvasFor(AnimatedImage motion)
    {
        using var srgb = SKColorSpace.CreateSrgb();
        return new(new SKImageInfo(motion.Width, motion.Height, SKColorType.Bgra8888, SKAlphaType.Premul, srgb));
    }

    internal static void Fill(SKBitmap picture, uint[] canvas)
    {
        MemoryMarshal.AsBytes(canvas.AsSpan()).CopyTo(picture.GetPixelSpan());
        picture.NotifyPixelsChanged();
    }

    /// <summary>色の表の作り方。</summary>
    private enum Palette
    {
        /// <summary>全部のコマで 1 つの表。色が足りるので、元の色のまま。</summary>
        Shared,

        /// <summary>コマごとの表。1 コマずつなら色が足りるので、元の色のまま。</summary>
        PerFrame,

        /// <summary>色が足りない（縮めて中間の色ができた）ので、近い色を混ぜて見せる。</summary>
        Mixed,
    }

    private static Palette DrawFrames(GifAnimation source, IReadOnlyList<(int Frame, int Length)> plan, PictureEdit edit, bool video, string folder, Action<double> progress, CancellationToken cancel)
    {
        var wanted = plan.Select(p => p.Frame).ToHashSet();
        var last = wanted.Max();
        HashSet<uint> all = [];
        var fits = true;
        using var cursor = source.CreateCursor();
        using var canvas = CanvasFor(source);
        for (var i = 0; ; i++)
        {
            JobPause.Checkpoint();
            cancel.ThrowIfCancellationRequested();
            if (wanted.Contains(i))
            {
                Fill(canvas, cursor.Canvas);
                using var picture = PictureEditor.Render(canvas, edit);
                fits = fits && !video && CountColors(picture, all);
                using var pixels = picture.PeekPixels();
                using var shown = video ? pixels.WithAlphaType(SKAlphaType.Opaque) : pixels.WithAlphaType(picture.AlphaType); // 動画に透明はないので、黒の上に置いた色になる
                using var file = File.Create(Path.Combine(folder, FrameName(i)));
                if (!shown.Encode(file, new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, 1)))
                    throw new IOException("コマを書き出せませんでした");
            }
            progress((i + 1d) / (last + 1));
            if (i == last)
                return !fits ? Palette.Mixed : all.Count <= MostColors ? Palette.Shared : Palette.PerFrame;
            cursor.Advance();
        }
    }

    /// <summary>この絵の色を all に足す。1 枚で使える数を超えたら false。</summary>
    private static bool CountColors(SKBitmap picture, HashSet<uint> all)
    {
        HashSet<uint> own = [];
        var before = 0u;
        foreach (var color in MemoryMarshal.Cast<byte, uint>(picture.GetPixelSpan()))
        {
            if (color == before || color >> 24 < 128)
                continue;
            before = color;
            if (own.Add(color) && own.Count > MostColors)
                return false;
        }
        if (all.Count <= MostColors)
            all.UnionWith(own);
        return true;
    }

    // ---- ffmpeg に渡すもの ----

    private static string FrameName(int frame) => frame.ToString(CultureInfo.InvariantCulture) + ".png";

    private static string FrameList(IReadOnlyList<(int Frame, int Length)> plan, bool video)
    {
        var text = new StringBuilder("ffconcat version 1.0\n");
        void Add(int frame, int length) => text.Append(CultureInfo.InvariantCulture, $"file '{FrameName(frame)}'\noption framerate 100\nduration {length / 100d:0.00}\n");
        foreach (var (frame, length) in video ? plan.SkipLast(1) : plan)
            Add(frame, length);
        if (video)
        {
            // 動画は最後のコマの長さが残らないので、同じ絵を終わりの時刻にもう 1 枚置く
            Add(plan[^1].Frame, plan[^1].Length - 1);
            Add(plan[^1].Frame, 1);
        }
        return text.ToString();
    }

    private static readonly string[] Input = ["-f", "concat", "-safe", "0", "-i", "list.txt"];

    private static string[][] GifArguments(string made, Palette colors, int loop, int lastLength)
    {
        string[] output = ["-fps_mode", "passthrough", "-loop", loop.ToString(CultureInfo.InvariantCulture), "-final_delay", lastLength.ToString(CultureInfo.InvariantCulture), "-f", "gif", made];
        if (colors == Palette.PerFrame)
            return [[.. Input, "-lavfi", "split[a][b];[a]palettegen=stats_mode=single[p];[b][p]paletteuse=new=1:dither=none:diff_mode=rectangle", .. output]];
        // 混ぜ方は、縮めた本物の GIF 18 個で比べて決めた（2026-12-26。sierra2_4a は容量が最大 1.5 倍になり、画質も良くならなかった）。
        // 1 回で済ませると、色の表ができるまで ffmpeg が全部のコマをメモリに持つ。stats_mode=diff は、動かない所の色が変わる
        return
        [
            [.. Input, "-vf", "palettegen=stats_mode=full", "-frames:v", "1", "-update", "1", "palette.png"],
            [.. Input, "-i", "palette.png", "-lavfi", $"paletteuse=dither={(colors == Palette.Shared ? "none" : "bayer:bayer_scale=5")}:diff_mode=rectangle", .. output],
        ];
    }

    /// <summary>縦横は偶数にそろえる。B フレームを使うと、コマの間隔がそろわない動画の長さが短く記録される。</summary>
    private static string[] VideoArguments(string made) =>
    [
        .. Input, "-vf", "crop=trunc(iw/2)*2:trunc(ih/2)*2,scale=out_color_matrix=bt709:out_range=tv,format=yuv420p", "-c:v", "libx264", "-preset", "medium", "-crf", "16", "-bf", "0",
        "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv", "-fps_mode", "passthrough", "-movflags", "+faststart", made,
    ];

    /// <summary>GIF が繰り返す回数（ffmpeg の -loop の値。0 はずっと、書いてなければ 1 回だけの -1）。</summary>
    internal static int LoopOf(ReadOnlySpan<byte> gif)
    {
        var mark = "NETSCAPE2.0\u0003\u0001"u8;
        var at = gif.IndexOf(mark);
        return at < 0 || at + mark.Length + 2 > gif.Length ? -1 : BinaryPrimitives.ReadUInt16LittleEndian(gif[(at + mark.Length)..]);
    }

    // ---- できたものを読み直す ----

    private static string? CheckGif(string path, (int Width, int Height) size, IReadOnlyList<(int Frame, int Length)> plan)
    {
        var bytes = File.ReadAllBytes(path);
        if (plan.Count == 1)
        {
            using var still = SKBitmap.Decode(bytes);
            return still is not null && (still.Width, still.Height) == size ? null : "できた GIF を読み直せませんでした";
        }
        if (GifAnimation.Decode(bytes, int.MaxValue) is not { } made)
            return "できた GIF を読み直せませんでした（大きすぎるときは、大きさを下げるか、前後を切ってください）";
        return (made.Width, made.Height) == size && made.Delays.Select(d => (int)(d.TotalMilliseconds / 10)).SequenceEqual(plan.Select(p => p.Length)) ? null : "できた GIF のコマが、編集した内容と合いません";
    }

    private static string? CheckVideo(string ffmpeg, string path, (int Width, int Height) size, IReadOnlyList<(int Frame, int Length)> plan, CancellationToken cancel)
    {
        if (new FfmpegVideoReader(ffmpeg).Probe(path, cancel) is not { } made)
            return "できた動画を読み直せませんでした";
        if ((made.Width, made.Height) != (size.Width / 2 * 2, size.Height / 2 * 2) || Math.Abs(made.Seconds - (plan.Sum(p => p.Length) / 100d)) > 0.1)
            return "できた動画の長さか縦横が、編集した内容と合いません";
        var (code, errors) = ToolProcess.Run(ffmpeg, ["-hide_banner", "-nostdin", "-loglevel", "error", "-xerror", "-i", path, "-f", "null", "-"], null, null, cancel);
        return code == 0 ? null : "できた動画を終わりまで再生できませんでした: " + errors.Split('\n').LastOrDefault();
    }
}
