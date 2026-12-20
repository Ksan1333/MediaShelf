using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Reading;

namespace MediaShelf.App.Services;

/// <summary>
/// 作品のサムネイルを作り、ディスクにキャッシュする。どのスレッドからでも呼べる（UI スレッドからは呼ばない）。
/// 結果は Freeze 済みなので UI スレッドへ渡せる。元ファイルは読むだけで変更しない。
/// </summary>
public sealed class ThumbnailService(string cacheDirectory, IShellThumbnailProvider shell)
{
    /// <summary>サムネイルの横幅（px）。カードは 2 倍密度でも粗くならない大きさにする。</summary>
    public const int Width = 400;
    /// <summary>種類のアイコンの大きさ（中身の絵がないファイルは、これで返す）。</summary>
    public const int IconSize = 128;
    /// <summary>書庫（ZIP・RAR・7z）の中の 1 画像の上限。展開爆弾対策（§5.5）。</summary>
    private const long MaxZipEntryBytes = 64L * 1024 * 1024;

    public BitmapSource? Load(WorkSummary work, string rootPath) => LoadCached(work) ?? Make(work, rootPath);

    /// <summary>前に作ったサムネイル（まだなければ null。元のファイルは読まない）。</summary>
    public BitmapSource? LoadCached(WorkSummary work) =>
        work.ThumbnailMode == ThumbnailMode.None || work.ThumbnailPath is null ? null : ReadCached(CachedPath(work));

    private string CachedPath(WorkSummary work)
    {
        var key = CacheKey(work);
        return Path.Combine(cacheDirectory, key[..2], key + (work.ThumbnailMode == ThumbnailMode.Icon ? ".png" : ".jpg"));
    }

    private static BitmapSource? ReadCached(string cached) => File.Exists(cached) ? TryDecodeFile(cached, decodeWidth: null) : null;

    /// <summary>元のファイルを読んで作る。</summary>
    public BitmapSource? Make(WorkSummary work, string rootPath)
    {
        if (work.ThumbnailMode == ThumbnailMode.None || work.ThumbnailPath is null)
            return null;

        var cached = CachedPath(work);
        var source = Path.Combine(rootPath, work.ThumbnailPath);
        var image = work.ThumbnailMode switch
        {
            ThumbnailMode.Image => TryDecodeFile(source, Width),
            ThumbnailMode.ZipFirstImage => TryDecodeZipFirstImage(source, Width),
            ThumbnailMode.Shell => FromShell(source, Width),
            ThumbnailMode.Icon => FromRaw(shell.GetThumbnail(source, IconSize, iconOnly: true)),
            _ => null,
        };
        if (image is not null)
            TrySave(image, cached);
        return image;
    }

    /// <summary>
    /// 1 つのファイルのサムネイル（v1.12.0: 重複ファイルの一覧）。画像はそのファイル、ZIP は最初の画像、PDF は 1 ページ目、動画などは Windows のサムネイル、
    /// それもなければ種類のアイコン。stamp（更新日時など）が変わったら作り直す。
    /// </summary>
    public BitmapSource? LoadFile(string fullPath, string stamp) => LoadCachedFile(fullPath, stamp) ?? MakeFile(fullPath, stamp);

    public BitmapSource? LoadCachedFile(string fullPath, string stamp) => ReadCached(CachedPath(fullPath, stamp));

    private string CachedPath(string fullPath, string stamp)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"file|{fullPath.ToUpperInvariant()}|{stamp}|{Width}")))[..32];
        return Path.Combine(cacheDirectory, key[..2], key + ".jpg");
    }

    public BitmapSource? MakeFile(string fullPath, string stamp)
    {
        var category = FileClassifier.Classify(Path.GetFileName(fullPath));
        var cached = CachedPath(fullPath, stamp);
        var image = category switch
        {
            FileCategory.Image => TryDecodeFile(fullPath, Width),
            FileCategory.Archive => TryDecodeZipFirstImage(fullPath, Width),
            FileCategory.Video or FileCategory.Pdf => FromShell(fullPath, Width),
            _ => null,
        };
        if (image is not null)
        {
            TrySave(image, cached);
            return image;
        }
        return FromRaw(shell.GetThumbnail(fullPath, IconSize, iconOnly: true)); // アイコンは小さいのでキャッシュしない
    }

    /// <summary>
    /// 表紙を指定の横幅で作る（キャッシュしない。v0.53.0: マンガの AI のタグ用）。作り方はサムネイルと同じ
    /// （ZIP は自然順で最初の画像、PDF は 1 ページ目、画像の表紙はそのファイル）。作れなければ null。
    /// </summary>
    public BitmapSource? RenderCover(WorkSummary work, string rootPath, int width)
    {
        if (work.ThumbnailPath is null)
            return null;
        var source = Path.Combine(rootPath, work.ThumbnailPath);
        return work.ThumbnailMode switch
        {
            ThumbnailMode.Image => TryDecodeFile(source, width),
            ThumbnailMode.ZipFirstImage => TryDecodeZipFirstImage(source, width),
            ThumbnailMode.Shell => FromShell(source, width),
            _ => null,
        };
    }

    /// <summary>
    /// Windows のサムネイル。ただし PDF はアプリの PDFium で 1 ページ目を描く（v1.8.0。2026-11-09 ユーザー指摘「ドキュメントのサムネイルが表示されていない」）。
    /// Windows の PDF のサムネイルは Adobe などの部品を入れた PC にしかなく、ユーザーの PC では PDF 273 件すべてで取れなかった。
    /// </summary>
    private BitmapSource? FromShell(string source, int width) =>
        source.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? TryRenderPdf(source, width) : FromRaw(shell.GetThumbnail(source, width, iconOnly: false));

    private static BitmapSource? TryRenderPdf(string path, int width)
    {
        try
        {
            using var pdf = PdfPageSource.Open(path);
            // RenderPage は長辺の指定。縦長のページでも横幅が足りるように 1.5 倍で描く
            var page = pdf.RenderPage(0, width * 3 / 2);
            var bitmap = BitmapSource.Create(page.Width, page.Height, 96, 96, PixelFormats.Bgra32, null, page.Bgra, page.Width * 4);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is ReadingException or DllNotFoundException || IsDecodeFailure(ex))
        {
            return null; // パスワード付き・壊れた PDF は種類のアイコンのまま
        }
    }

    private static string CacheKey(WorkSummary work) => CacheKey(work.Id, work.ThumbnailPath, work.ThumbnailMode, work.UpdatedAt);

    private static string CacheKey(string id, string? path, ThumbnailMode mode, DateTime updatedAt)
    {
        var text = $"{id}|{path}|{mode}|{updatedAt.Ticks}|{Width}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>鍵をかけた作品の絵のキャッシュを消す（使用中で消せないものは残る）。</summary>
    public void Forget(IEnumerable<WorkSummary> works)
    {
        foreach (var work in works.Where(w => w.ThumbnailPath is not null && w.ThumbnailMode != ThumbnailMode.None))
        {
            var key = CacheKey(work);
            try
            {
                File.Delete(Path.Combine(cacheDirectory, key[..2], key + (work.ThumbnailMode == ThumbnailMode.Icon ? ".png" : ".jpg")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 次に閉じたときに、また消す
            }
        }
    }

    // ---- データの掃除（2026-12-15） ----

    /// <summary>
    /// 今の作品に使っていないキャッシュ（数と大きさ）。作品が変わる（移す・名前を変える・種類を変えるなど）と名前の違うキャッシュを作るので、前のものが残る。
    /// フォルダー画面・重複の画面で作った絵（<see cref="LoadFile"/>）は、どのファイルのものか分からないので使っていないほうに入れる（見たときに作り直す）。
    /// </summary>
    public (int Count, long Bytes) MeasureUnused(IEnumerable<(string Id, string? Path, ThumbnailMode Mode, DateTime UpdatedAt)> used, CancellationToken cancellationToken = default)
    {
        var files = UnusedFiles(used, cancellationToken);
        return (files.Count, files.Sum(f => f.Length));
    }

    /// <summary>使っていないキャッシュを消す。消した数と大きさを返す（使用中で消せないものは残す。中止したら、そこまでの分を返す）。</summary>
    public (int Count, long Bytes) RemoveUnused(IEnumerable<(string Id, string? Path, ThumbnailMode Mode, DateTime UpdatedAt)> used,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        var files = UnusedFiles(used, cancellationToken);
        var (count, bytes) = (0, 0L);
        for (var i = 0; i < files.Count && !cancellationToken.IsCancellationRequested; i++)
        {
            var length = files[i].Length; // 消したあとは読めない
            try
            {
                files[i].Delete();
                (count, bytes) = (count + 1, bytes + length);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 次の掃除でまた消す
            }
            progress?.Report((i + 1, files.Count));
        }
        return (count, bytes);
    }

    /// <summary>キャッシュの名前（32 桁の 16 進）のファイルだけを見る。書きかけのまま残った一時ファイルは、1 時間より古ければ入れる。</summary>
    private List<FileInfo> UnusedFiles(IEnumerable<(string Id, string? Path, ThumbnailMode Mode, DateTime UpdatedAt)> used, CancellationToken cancellationToken)
    {
        var names = used.Select(u => CacheKey(u.Id, u.Path, u.Mode, u.UpdatedAt)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new List<FileInfo>();
        var folder = new DirectoryInfo(cacheDirectory);
        if (!folder.Exists)
            return files;
        var old = DateTime.UtcNow.AddHours(-1);
        foreach (var part in folder.EnumerateDirectories().Where(d => d.Name.Length == 2 && d.Name.All(char.IsAsciiHexDigit)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var file in part.EnumerateFiles())
            {
                var key = file.Name.Length >= 36 ? file.Name[..32] : "";
                if (!key.All(char.IsAsciiHexDigit) || key.Length == 0)
                    continue;
                if (file.Name[32..].ToLowerInvariant() is ".jpg" or ".png" ? !names.Contains(key)
                    : file.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) && file.LastWriteTimeUtc < old)
                    files.Add(file);
            }
        }
        return files;
    }

    private static BitmapSource? TryDecodeFile(string path, int? decodeWidth)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Decode(stream, decodeWidth);
        }
        catch (Exception ex) when (IsDecodeFailure(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// 書庫の中の最初の画像（名前の自然順。Shift_JIS の名前も正しく並べる）。ZIP のほか RAR・7z も（2026-11-28。ADR 0009）。
    /// 名前は前からの ThumbnailMode.ZipFirstImage に合わせたまま。
    /// </summary>
    private static BitmapSource? TryDecodeZipFirstImage(string path, int width)
    {
        try
        {
            if (BookArchive.ReadFirstImage(path, MaxZipEntryBytes) is not { } bytes)
                return null;
            using var memory = new MemoryStream(bytes, writable: false);
            return Decode(memory, width);
        }
        catch (Exception ex) when (ex is ReadingException || IsDecodeFailure(ex))
        {
            return null;
        }
    }

    /// <summary>縮小しながらデコードし、EXIF の向き（回転のみ）を反映する。</summary>
    private static BitmapSource Decode(Stream stream, int? decodeWidth)
    {
        var rotation = ReadRotation(stream);
        stream.Position = 0;

        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        if (decodeWidth is { } width)
        {
            // 90°回転する写真は保存上の「高さ」が表示上の横幅になる
            if (rotation is 90 or 270)
                image.DecodePixelHeight = width;
            else
                image.DecodePixelWidth = width;
        }
        image.EndInit();

        BitmapSource result = rotation == 0 ? image : new TransformedBitmap(image, new RotateTransform(rotation));
        result.Freeze();
        return result;
    }

    private static int ReadRotation(Stream stream)
    {
        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder.Frames[0].Metadata is BitmapMetadata metadata && metadata.ContainsQuery("System.Photo.Orientation"))
            {
                return Convert.ToInt32(metadata.GetQuery("System.Photo.Orientation")) switch
                {
                    3 => 180,
                    6 => 90,
                    8 => 270,
                    _ => 0,
                };
            }
        }
        catch (Exception ex) when (IsDecodeFailure(ex))
        {
        }
        return 0;
    }

    private static BitmapSource? FromRaw(RawImage? raw)
    {
        if (raw is null)
            return null;
        var bitmap = BitmapSource.Create(raw.Width, raw.Height, 96, 96, PixelFormats.Pbgra32, null, raw.Pixels, raw.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static void TrySave(BitmapSource image, string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            BitmapEncoder encoder = path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                ? new PngBitmapEncoder()
                : new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            // 書きかけのファイルを読まないよう、一時ファイルに書いてから置き換える
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                encoder.Save(stream);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // キャッシュに保存できなくても表示はできる
        }
    }

    private static bool IsDecodeFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException
            or FileFormatException or ArgumentException or InvalidOperationException or OverflowException
            or System.Runtime.InteropServices.COMException;
}
