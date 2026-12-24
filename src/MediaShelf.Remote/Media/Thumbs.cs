using System.Security.Cryptography;
using System.Text;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Media;

/// <summary>
/// 画像を縮めた JPEG を作るもの。MediaShelf.Server（Windows）は WIC で JPEG・PNG などを読むものを差し込む。
/// 作れなければ false（次に ffmpeg を試す）。
/// </summary>
public interface IImageResizer
{
    bool CanRead(string fileName);
    Task<bool> TryMakeJpegAsync(string src, string outJpeg, int maxPx, int quality, CancellationToken ct);
}

/// <summary>
/// サムネイルと、表示用の JPEG（HEIC など、ブラウザーがそのまま出せない画像用）。
/// 差し込んだ IImageResizer（Windows は WIC）で作れなければ、ffmpeg で作る（HEIC/HEIF/AVIF と動画は ffmpeg）。
/// 作ったものは置き場所（%LOCALAPPDATA%\MediaShelf-cache\remote\thumbs）に置き、ファイルの場所・サイズ・更新日時が同じ間は使い回す。
/// </summary>
public sealed class Thumbs(string dir, IImageResizer? resizer = null)
{
    /// <summary>サムネイル・表示用の JPEG の品質の既定（1〜100）。</summary>
    public const int DefaultQuality = 82;

    private readonly SemaphoreSlim _sem = new(3, 3);

    public string Dir => dir;

    internal static string Key(string src, long len, long mtime, int maxPx, int quality)
    {
        var tail = quality == DefaultQuality ? $"|{len}|{mtime}|{maxPx}|v1" : $"|{len}|{mtime}|{maxPx}|q{quality}|v1";
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(src + tail));
        return Convert.ToHexStringLower(h)[..32];
    }

    /// <summary>
    /// 最大 maxPx ピクセル・品質 quality の JPEG の場所を返す（なければ作る）。ファイル名（拡張子の前）は、
    /// 元の場所・サイズ・更新日時・大きさ・品質から決まるので、HTTP の ETag にも使える。作れなければ例外（説明つき）。
    /// </summary>
    public async Task<string> GetAsync(string src, int maxPx, int quality, string? ffmpeg, CancellationToken ct = default)
    {
        quality = Math.Clamp(quality, 30, 95);
        var info = new FileInfo(src);
        if (!info.Exists) throw new ThumbnailException("ファイルが見つかりません");
        var key = Key(src, info.Length, FileTimes.ToMs(info.LastWriteTimeUtc), maxPx, quality);
        var outPath = Path.Combine(dir, key[..2], key + ".jpg");
        if (File.Exists(outPath))
        {
            TouchIfOld(outPath);
            return outPath;
        }
        await _sem.WaitAsync(ct);
        try
        {
            if (File.Exists(outPath)) return outPath;
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            var tmp = Path.ChangeExtension(outPath, $".{Guid.NewGuid():N}.part.jpg");
            var name = Path.GetFileName(src);
            string? error = "作り方がありません";
            if (resizer is not null && resizer.CanRead(name))
            {
                try { if (await resizer.TryMakeJpegAsync(src, tmp, maxPx, quality, ct)) error = null; }
                catch (Exception e) when (e is IOException or InvalidOperationException or NotSupportedException or UnauthorizedAccessException) { error = e.Message; }
            }
            if (error is not null)
            {
                if (ffmpeg is not null) error = await MakeWithFfmpegAsync(ffmpeg, src, tmp, maxPx, quality, MediaInfo.KindOf(name) == MediaKind.Video, ct);
                else if (resizer is null || !resizer.CanRead(name)) error = "ffmpeg が見つからないので、この形式のサムネイルは作れません";
            }
            if (error is null && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                Place(tmp, outPath);
                return outPath;
            }
            TryDelete(tmp);
            throw new ThumbnailException(error ?? "絵を作れませんでした");
        }
        finally { _sem.Release(); }
    }

    /// <summary>
    /// 作り終えたものを置き場所に移す。同じ絵を同時に 2 つ頼まれる（同じページを大きさ違いで、2 台の端末から、など）ことがあるので、
    /// 作りかけの名前は 1 回ごとに変え、先に置かれていたらそちらを使う（2026-12-16。前は取り合いになり、片方の絵が欠けた）。
    /// </summary>
    internal static void Place(string tmp, string path)
    {
        try { File.Move(tmp, path); }
        catch (IOException) when (File.Exists(path)) { TryDelete(tmp); }
    }

    private static void TryDelete(string p)
    {
        try { File.Delete(p); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 鍵をかけた作品の絵を、端末用の置き場所から消す。絵の名前には大きさと品質も入っていて元のファイルからは引けないので、縮めた絵とページは全部消す
    /// （次に見たときに作り直す）。作り直した動画は、時間がかかるので files のものだけ。
    /// </summary>
    public static void ForgetAll(string cacheDir, IEnumerable<string> files)
    {
        foreach (var dir in new[] { "thumbs", "pagesrc" }.Select(d => Path.Combine(cacheDir, d)).Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList())
                TryDelete(file);
        var lite = new LiteVideos(Path.Combine(cacheDir, "lite"));
        var sounds = new LiteSounds(Path.Combine(cacheDir, "lite-sounds"));
        foreach (var made in files.SelectMany(f => new[] { lite.MadeFrom(f), sounds.MadeFrom(f) }).OfType<string>())
            TryDelete(made);
    }

    /// <summary>置き場所が maxBytes を超えていたら、長く使っていない（更新日時の古い）ものから keepBytes まで消す。</summary>
    public int Prune(long maxBytes, long keepBytes) => PruneDir(dir, maxBytes, keepBytes, ".part.jpg");

    /// <summary>dir/&lt;2 文字&gt;/&lt;ファイル&gt; の形の置き場所を上限の中に収める。作りかけは 1 時間より前のものを消す。消した数を返す。</summary>
    public static int PruneDir(string dir, long maxBytes, long keepBytes, string partSuffix)
    {
        if (!Directory.Exists(dir)) return 0;
        var removed = 0;
        var files = new List<FileInfo>();
        foreach (var sub in new DirectoryInfo(dir).EnumerateDirectories())
        {
            foreach (var f in sub.EnumerateFiles())
            {
                if (f.Name.EndsWith(partSuffix, StringComparison.Ordinal))
                {
                    if (DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromHours(1))
                    {
                        try { f.Delete(); removed++; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                    }
                    continue;
                }
                files.Add(f);
            }
        }
        var total = files.Sum(f => f.Length);
        if (total <= maxBytes) return removed;
        foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc))
        {
            if (total <= keepBytes) break;
            try
            {
                var len = f.Length;
                f.Delete();
                total -= len;
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 使っている・読み取り専用。次のものへ
        }
        return removed;
    }

    /// <summary>使ったものの更新日時を今にする（上限を超えたとき、長く使っていないものから消すため）。1 日より前に触ったものだけ。</summary>
    internal static void TouchIfOld(string path)
    {
        try
        {
            var t = File.GetLastWriteTimeUtc(path);
            if (DateTime.UtcNow - t > TimeSpan.FromDays(1)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>JPEG の品質（1〜100）を、ffmpeg の -q:v（2 がいちばん良く、31 がいちばん粗い）にする。既定の 82 は 4。</summary>
    internal static int FfmpegQscale(int quality) => (int)Math.Clamp(Math.Round((100.0 - quality) / 4.5, MidpointRounding.AwayFromZero), 2, 31);

    private static async Task<string?> MakeWithFfmpegAsync(string ff, string src, string outPath, int maxPx, int quality, bool video, CancellationToken ct)
    {
        var scale = $"scale='min({maxPx},iw)':'min({maxPx},ih)':force_original_aspect_ratio=decrease";
        var q = FfmpegQscale(quality).ToString(System.Globalization.CultureInfo.InvariantCulture);
        List<string> Args(bool seek)
        {
            var a = new List<string>();
            if (seek) a.AddRange(["-ss", "1"]);
            a.AddRange(["-i", src, "-frames:v", "1", "-vf", scale, "-q:v", q, "-f", "image2", "-c:v", "mjpeg", outPath]);
            return a;
        }
        var attempts = video ? new[] { Args(true), Args(false) } : new[] { Args(false) }; // 動画は 1 秒目（真っ黒な最初のコマを避ける）
        string? last = "ffmpeg を動かしていません";
        foreach (var args in attempts)
        {
            last = await Ffmpeg.RunAsync(ff, args, TimeSpan.FromSeconds(60), ct);
            if (last is null && File.Exists(outPath) && new FileInfo(outPath).Length > 0) return null;
        }
        return last ?? "ffmpeg が絵を出しませんでした";
    }
}

public sealed class ThumbnailException(string message) : Exception(message);
