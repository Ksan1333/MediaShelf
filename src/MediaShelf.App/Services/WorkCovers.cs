using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>
/// 持ち主が選んだサムネイル（2027-01-01 ユーザー希望「サムネ画像を変えられるようにしたい」）。絵はデータのフォルダーに縮めて写し、どの作品のものかを覚える。
/// 作品のファイルと DB は変えない（作品の ID で覚えるので、名前の変更・移動・走査のあとも付いてくる）。どのスレッドからでも呼べる。
/// </summary>
public sealed class WorkCovers(string dataDirectory)
{
    public const string FileName = "work-covers.json", FolderName = "work-covers";
    private const int LongestSide = 1600;

    private readonly Lock _gate = new();
    private readonly string _folder = Path.Combine(dataDirectory, FolderName);
    private Dictionary<string, string>? _files;

    private Dictionary<string, string> Files => _files ??= Load();

    /// <summary>絵を選んだ作品。</summary>
    public IReadOnlyCollection<string> Works
    {
        get
        {
            lock (_gate)
                return [.. Files.Keys];
        }
    }

    /// <summary>作品の絵のファイル（選んでいなければ null）。</summary>
    public string? Of(string workId)
    {
        lock (_gate)
            return Files.TryGetValue(workId, out var name) ? Path.Combine(_folder, name) : null;
    }

    /// <summary>選んだ絵の顔ぶれの印（起動のキャッシュが古くないかを見る）。1 つもなければ空。</summary>
    public string Stamp()
    {
        lock (_gate)
            return Files.Count == 0 ? "" : "/c" + Hash(Encoding.UTF8.GetBytes(string.Join('\n', Files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + f.Value).Append(_folder))));
    }

    /// <summary>絵を選ぶ。読めない絵なら false（前のまま）。</summary>
    public bool Set(IReadOnlyCollection<string> workIds, byte[] picture)
    {
        if (Shrink(picture) is not { } jpeg)
            return false;
        var name = Hash(jpeg) + ".jpg"; // 絵ごとに名前を変える（サムネイルのキャッシュは、元の絵の場所で見分ける）
        Directory.CreateDirectory(_folder);
        lock (_gate)
        {
            File.WriteAllBytes(Path.Combine(_folder, name), jpeg);
            var files = new Dictionary<string, string>(Files, StringComparer.Ordinal);
            foreach (var id in workIds)
                files[id] = name;
            Save(files);
        }
        return true;
    }

    /// <summary>元の絵に戻す。</summary>
    public void Clear(IReadOnlyCollection<string> workIds)
    {
        lock (_gate)
            Save(Files.Where(f => !workIds.Contains(f.Key)).ToDictionary(StringComparer.Ordinal));
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];

    private Dictionary<string, string> Load()
    {
        var path = Path.Combine(dataDirectory, FileName);
        try
        {
            return File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path)) is { } read
                ? read.Where(f => f.Value is { Length: > 0 } && Path.GetFileName(f.Value) == f.Value).ToDictionary(StringComparer.Ordinal) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private void Save(Dictionary<string, string> files)
    {
        var path = Path.Combine(dataDirectory, FileName);
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(files));
        File.Move(path + ".tmp", path, overwrite: true); // 書きかけを残さない
        var unused = Files.Values.Except(files.Values).ToList();
        _files = files;
        foreach (var name in unused)
        {
            try
            {
                File.Delete(Path.Combine(_folder, name));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 残っても、使われないだけ
            }
        }
    }

    private static byte[]? Shrink(byte[] picture)
    {
        try
        {
            var upright = PhotoUpright.Apply(BitmapFrame.Create(new MemoryStream(picture), BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad), PhotoUpright.Of(picture));
            var scale = Math.Min(1, (double)LongestSide / Math.Max(upright.PixelWidth, upright.PixelHeight));
            var (width, height) = ((int)Math.Max(1, Math.Round(upright.PixelWidth * scale)), (int)Math.Max(1, Math.Round(upright.PixelHeight * scale)));
            // JPEG には透けた所がないので、白の上に置く
            var page = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(page, BitmapScalingMode.HighQuality);
            using (var draw = page.RenderOpen())
            {
                draw.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
                draw.DrawImage(upright, new Rect(0, 0, width, height));
            }
            var drawn = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            drawn.Render(page);
            using var saved = new MemoryStream();
            new JpegBitmapEncoder { QualityLevel = 92, Frames = { BitmapFrame.Create(drawn) } }.Save(saved);
            return saved.ToArray();
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException or ArgumentException or IOException or OverflowException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}

public sealed partial class LibraryService
{
    /// <summary>持ち主が選んだサムネイル（画面が渡す。なければ重ねない）。</summary>
    public WorkCovers? Covers { get; set; }

    private WorkSummary WithCover(WorkSummary work) =>
        Covers?.Of(work.Id) is { } cover ? work with { ThumbnailPath = cover, ThumbnailMode = ThumbnailMode.Image } : work;

    /// <summary>選んだ絵を重ねる前の作品（売り場の情報を DB に書くときに、選んだ絵まで書かない）。</summary>
    private IReadOnlyList<WorkSummary> WithoutCovers(IReadOnlyList<WorkSummary> works)
    {
        if (Covers is not { } covers || works.Where(w => covers.Of(w.Id) is not null).Select(w => w.Id).ToList() is not { Count: > 0 } ids)
            return works;
        var own = store.ListWorks(ids, true).ToDictionary(w => w.Id, StringComparer.Ordinal);
        return [.. works.Select(w => own.TryGetValue(w.Id, out var plain) ? w with { ThumbnailPath = plain.ThumbnailPath, ThumbnailMode = plain.ThumbnailMode } : w)];
    }

    /// <summary>今の作品が使っているサムネイルの元（掃除で残すもの）。</summary>
    private IReadOnlyList<(string Id, string? Path, ThumbnailMode Mode, DateTime UpdatedAt)> ThumbnailSources()
    {
        var sources = store.ReadThumbnailSources();
        if (Covers?.Works is not { Count: > 0 } chosen)
            return sources;
        return [.. sources.Where(s => !chosen.Contains(s.Id)), .. ListWorks(chosen, includeMissing: true).Select(w => (w.Id, w.ThumbnailPath, w.ThumbnailMode, w.UpdatedAt))];
    }
}
