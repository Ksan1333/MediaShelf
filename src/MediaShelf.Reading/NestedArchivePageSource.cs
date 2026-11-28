using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>
/// 巻ごとの書庫をまとめた書庫のページ（ADR 0010。2026-11-28 ユーザー「これを開けない」: 第01〜04巻の RAR を 1 つにまとめた RAR）。
/// 外側に画像が 1 枚もなく中に ZIP・RAR・7z がある書庫の、中の書庫を一時フォルダーに取り出し（元のファイルは変えない）、
/// 名前の自然順に、それぞれの中の画像（パスの自然順）をつないで 1 冊にする。中の書庫の中の書庫は読まない（1 段だけ）。
/// 読めない中の書庫（パスワード付き・壊れている・画像がない）は飛ばす。閉じると取り出したものを消す。
/// </summary>
public sealed class NestedArchivePageSource : IPageSource
{
    private readonly IReadOnlyList<IPageSource> _volumes;
    private readonly IReadOnlyList<(int Volume, int Page)> _map;
    private readonly string _folder;
    private int _disposed;

    private NestedArchivePageSource(IReadOnlyList<IPageSource> volumes, IReadOnlyList<(int, int)> map, IReadOnlyList<string> pages, string folder)
    {
        _volumes = volumes;
        _map = map;
        Pages = pages;
        _folder = folder;
    }

    /// <summary>ページの名前（「中の書庫の名前 › 中の書庫の中のパス」。投稿の中の書庫と同じ書き方）。</summary>
    public IReadOnlyList<string> Pages { get; }

    /// <summary>つないだ中の書庫の数（読めなかったものは入れない。テスト・診断用）。</summary>
    public int Volumes => _volumes.Count;

    /// <summary>
    /// 巻ごとの書庫をまとめた書庫なら開く。そうでなければ null: 外側に画像がある・中に書庫がない・外側を読めない・
    /// 最初に取り出せた巻に画像がない（音声・ゲームの書庫をまとめたものなど。残りの巻は取り出さない）。
    /// まとめた書庫だが読めない（読める巻が 1 つもない・一時フォルダーに取り出せない・展開爆弾）なら ReadingException。
    /// </summary>
    public static NestedArchivePageSource? TryOpen(string path, ReadingLimits? limits = null, string? cacheRoot = null)
    {
        limits ??= ReadingLimits.Default;
        cacheRoot ??= ArchivePageSource.DefaultCacheRoot;
        ArchiveReader outer;
        try
        {
            outer = ArchiveReader.Open(path);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null; // 外側を読めない理由は、画像を探したときの理由のまま
        }

        var label = ArchiveFormats.Label(outer.Format);
        string? folder = null;
        var volumes = new List<IPageSource>();
        NestedArchivePageSource? opened = null;
        try
        {
            IReadOnlyList<ArchiveItem> inner;
            Dictionary<int, string>? files;
            string? error;
            using (outer)
            {
                inner = NestedArchives.InnerOf(outer.Items);
                if (inner.Count == 0)
                    return null;
                if (outer.Format != ArchiveFormat.Zip && ArchiveContent.ExpansionError(outer, path, limits) is { } expansion)
                    throw new ReadingException(expansion);
                folder = ArchiveTemp.NewFolder(cacheRoot);
                var total = inner.Sum(i => i.Length);
                if (ArchiveTemp.LacksSpace(folder, total))
                    throw new ReadingException($"一時フォルダーのドライブの空きが足りないため、{label} の中の書庫を取り出せません（{total / 1024 / 1024:N0} MB 必要）");
                (files, error) = ExtractAll(outer, inner, folder, limits);
            }
            if (files is null)
                return null;

            var map = new List<(int, int)>();
            var pages = new List<string>();
            for (var k = 0; k < inner.Count && map.Count < limits.MaxPages; k++)
            {
                if (!files.TryGetValue(k, out var file))
                    continue;
                IPageSource volume;
                try
                {
                    volume = BookArchive.OpenFlat(file, limits, cacheRoot);
                }
                catch (ReadingException ex)
                {
                    error ??= $"「{inner[k].Name}」: {ex.Message}";
                    continue;
                }
                volumes.Add(volume);
                for (var p = 0; p < volume.Pages.Count && map.Count < limits.MaxPages; p++)
                {
                    map.Add((volumes.Count - 1, p));
                    pages.Add($"{inner[k].Name} › {volume.Pages[p]}");
                }
            }
            if (map.Count == 0)
                throw new ReadingException(error is null ? $"{label} の中の書庫に画像がありません" : $"{label} の中の書庫を読めません（{error}）");
            return opened = new NestedArchivePageSource(volumes, map, pages, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReadingException($"{label} の中の書庫を一時フォルダーに取り出せませんでした: {ex.Message}", ex);
        }
        finally
        {
            if (opened is null)
            {
                foreach (var volume in volumes)
                    volume.Dispose();
                ArchiveTemp.TryDeleteFolder(folder);
            }
        }
    }

    /// <summary>
    /// 中の書庫を folder に「番号.拡張子」で書き出す（番号は名前の自然順の位置。書庫の中の名前はファイル名に使わない）。
    /// 書き出せたものの場所と、読めなかったものの最初の理由を返す。最初に書き出せた巻に画像がなければ、場所は null（巻ごとの本ではない）。
    /// ソリッドでない書庫は名前の自然順に 1 つずつ、ソリッドの書庫は先頭から 1 回展開しながら書き出す。書けない（ディスクがいっぱいなど）ときは IOException。
    /// </summary>
    private static (Dictionary<int, string>? Files, string? Error) ExtractAll(ArchiveReader outer, IReadOnlyList<ArchiveItem> inner, string folder,
        ReadingLimits limits)
    {
        var files = new Dictionary<int, string>();
        string? error = null;
        var wanted = new Dictionary<int, int>(); // 書庫の中の位置 → 名前の自然順の位置
        for (var k = 0; k < inner.Count; k++)
        {
            if (NestedArchives.IsTooCompressed(inner[k], ReadingLimits.RatioCheckFrom, limits.MaxCompressionRatio))
                error ??= $"「{inner[k].Name}」は圧縮率が異常に高いため読みません";
            else
                wanted[inner[k].Index] = k;
        }
        string Target(int k) => Path.Combine(folder, $"{k}{Path.GetExtension(inner[k].Name).ToLowerInvariant()}");

        if (!outer.IsSolid)
        {
            foreach (var k in wanted.Values.Order())
            {
                try
                {
                    using var content = outer.OpenItem(inner[k]);
                    NestedArchives.Extract(content, inner[k], Target(k));
                }
                catch (InvalidDataException ex)
                {
                    error ??= $"「{inner[k].Name}」: {ex.Message}"; // 壊れた巻は飛ばす（ほかの巻は読む）
                    continue;
                }
                files[k] = Target(k);
                if (files.Count == 1 && !MayHaveImages(files[k]))
                    return (null, error); // 残りの巻は取り出さない
            }
            return (files, error);
        }
        try
        {
            foreach (var (item, content) in outer.InOrder())
            {
                if (!wanted.TryGetValue(item.Index, out var k))
                    continue;
                NestedArchives.Extract(content, item, Target(k));
                files[k] = Target(k);
                if (files.Count == wanted.Count)
                    break;
            }
        }
        catch (InvalidDataException ex)
        {
            // ソリッドの書庫は、壊れたところから後ろを読めない（それまでに取り出せた巻は読む）
            error ??= $"{ArchiveFormats.Label(outer.Format)} の途中が壊れています（{ex.Message}）";
        }
        return files.Count > 0 && !MayHaveImages(files[files.Keys.Min()]) ? (null, error) : (files, error);
    }

    /// <summary>取り出した巻に画像があるか（目録の名前で。読めない巻は true: 開くときに理由を添えて飛ばす）。</summary>
    private static bool MayHaveImages(string file)
    {
        try
        {
            using var reader = ArchiveReader.Open(file);
            return reader.Items.Any(i => FileClassifier.Classify(i.Name) == FileCategory.Image);
        }
        catch (InvalidDataException)
        {
            return true;
        }
    }

    public byte[] ReadPage(int index)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var (volume, page) = _map[index];
        return _volumes[volume].ReadPage(page);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var volume in _volumes)
            volume.Dispose();
        ArchiveTemp.TryDeleteFolder(_folder);
    }
}
