using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>まとめた書庫の 1 巻（ADR 0012）: 中の書庫の名前・書庫の全体での最初のページ・ページ数・中の書庫の大きさ（バイト）。</summary>
public sealed record BookVolume(string Name, int FirstPage, int PageCount, long Size = 0);

/// <summary>
/// 巻ごとの書庫をまとめた書庫のページ（ADR 0010。2026-11-28 ユーザー「これを開けない」: 第01〜04巻の RAR を 1 つにまとめた RAR）。
/// 外側に画像が 1 枚もなく中に ZIP・RAR・7z がある書庫の、中の書庫を一時フォルダーに取り出し（元のファイルは変えない）、
/// 名前の自然順に、それぞれの中の画像（パスの自然順）をつないで 1 冊にする。中の書庫の中の書庫は読まない（1 段だけ）。
/// 読めない中の書庫（パスワード付き・壊れている・画像がない）は飛ばす。閉じると取り出したものを消す。
/// ビューアは 1 巻ずつ開く（<see cref="OpenVolume"/>。ADR 0012）。続きから・しおりのページ番号は、今までどおり書庫の全体での番号。
/// </summary>
public sealed class NestedArchivePageSource : IPageSource
{
    private readonly IReadOnlyList<IPageSource> _volumes;
    private readonly IReadOnlyList<(int Volume, int Page)> _map;
    private readonly IReadOnlyList<IPageSource> _volumeSources;
    private readonly IReadOnlyList<IReadOnlyList<string>> _volumePages;
    /// <summary>取り出した巻を置いた一時フォルダー（取り出さずに読んだときは null）。</summary>
    private readonly string? _folder;
    /// <summary>開いた人が閉じたら 1。</summary>
    private int _closed;
    /// <summary>使っている数（開いた人の分の 1 と、<see cref="OpenVolume"/> で渡してまだ閉じていない巻の数）。0 になったら取り出したものを消す。</summary>
    private int _users = 1;

    private NestedArchivePageSource(IReadOnlyList<IPageSource> volumes, IReadOnlyList<(int, int)> map, IReadOnlyList<string> pages,
        IReadOnlyList<(string Name, long Size)> names, string? folder)
    {
        _volumes = volumes;
        _map = map;
        Pages = pages;
        _folder = folder;
        var list = new List<BookVolume>();
        var volumeSources = new List<IPageSource>();
        var volumePages = new List<IReadOnlyList<string>>();
        for (var start = 0; start < map.Count;)
        {
            var volume = map[start].Item1;
            var end = start;
            while (end < map.Count && map[end].Item1 == volume)
                end++;
            list.Add(new BookVolume(names[volume].Name, start, end - start, names[volume].Size));
            volumeSources.Add(volumes[volume]);
            var inner = volumes[volume].Pages;
            volumePages.Add(end - start == inner.Count ? inner : inner.Take(end - start).ToList()); // ページの上限で切れた巻は、切れたところまで
            start = end;
        }
        Volumes = list;
        _volumeSources = volumeSources;
        _volumePages = volumePages;
    }

    /// <summary>ページの名前（「中の書庫の名前 › 中の書庫の中のパス」。投稿の中の書庫と同じ書き方）。</summary>
    public IReadOnlyList<string> Pages { get; }

    /// <summary>つないだ巻（名前の自然順。読めなかった中の書庫は入れない）。</summary>
    public IReadOnlyList<BookVolume> Volumes { get; }

    /// <summary>書庫の全体での page を含む巻の番号（範囲の外なら近いほうの端の巻）。</summary>
    public int VolumeOf(int page)
    {
        for (var k = Volumes.Count - 1; k > 0; k--)
        {
            if (page >= Volumes[k].FirstPage)
                return k;
        }
        return 0;
    }

    /// <summary>
    /// 1 巻だけのページ（2026-11-29 ユーザー希望「その巻だけビュワーを開いて、残りはサイドバーで枝分かれさせて他の巻をひらけるように」。ADR 0012）。
    /// ページの名前は巻の中のパス。渡した巻を閉じるまでは、この書庫を閉じても取り出したものを消さない（巻を移るときに取り出し直さない）。
    /// 書庫も渡した巻もすべて閉じたあとは ObjectDisposedException。
    /// </summary>
    public IPageSource OpenVolume(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Volumes.Count);
        while (true)
        {
            var users = Volatile.Read(ref _users);
            ObjectDisposedException.ThrowIf(users == 0, this);
            if (Interlocked.CompareExchange(ref _users, users + 1, users) == users)
                return new VolumePageSource(this, index);
        }
    }

    /// <summary>使う人が 1 人減った（最後の 1 人なら、開いた巻を閉じて取り出したものを消す）。</summary>
    private void Release()
    {
        if (Interlocked.Decrement(ref _users) != 0)
            return;
        foreach (var volume in _volumes)
            volume.Dispose();
        ArchiveTemp.TryDeleteFolder(_folder);
    }

    /// <summary>1 巻だけのページ（閉じると、書庫を使う人が 1 人減る）。</summary>
    private sealed class VolumePageSource(NestedArchivePageSource owner, int index) : IPageSource
    {
        private int _closed;

        public IReadOnlyList<string> Pages => owner._volumePages[index];

        public byte[] ReadPage(int page)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)page, (uint)Pages.Count, nameof(page));
            return owner._volumeSources[index].ReadPage(page);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
                owner.Release();
        }
    }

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
                // 中の巻がすべて無圧縮で入った ZIP なら、取り出さずに ZIP の中の場所から直接読む（2026-12-01 ユーザー指摘
                // 「ビュワーのサイドバーでクリックしてもなかなか漫画が開かない。読み込みが遅い」: 前は開くたびに、すべての巻を一時フォルダーに取り出していた）
                if (outer.Format == ArchiveFormat.Zip && DirectRanges(path, inner) is { } ranges)
                    return opened = OpenDirect(path, inner, ranges, limits, cacheRoot, label);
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
            var names = new List<(string Name, long Size)>();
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
                names.Add((inner[k].Name, inner[k].Length));
                for (var p = 0; p < volume.Pages.Count && map.Count < limits.MaxPages; p++)
                {
                    map.Add((volumes.Count - 1, p));
                    pages.Add($"{inner[k].Name} › {volume.Pages[p]}");
                }
            }
            if (map.Count == 0)
                throw new ReadingException(error is null ? $"{label} の中の書庫に画像がありません" : $"{label} の中の書庫を読めません（{error}）");
            return opened = new NestedArchivePageSource(volumes, map, pages, names, folder);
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
    /// 巻を 1 つずつの書庫で入れたフォルダー（ADR 0024）を、まとめた書庫と同じ 1 冊として開く。files は巻のフルパス（並びの順）。
    /// 開いている間も、巻の名前の変更・削除を妨げない。読めない巻は飛ばす。読める巻が 1 つもなければ ReadingException。
    /// </summary>
    public static NestedArchivePageSource OpenFiles(IReadOnlyList<string> files, ReadingLimits? limits = null, string? cacheRoot = null)
    {
        if (files.Count == 0)
            throw new ReadingException("フォルダーの中に巻がありません");
        try
        {
            var volumes = files.Select(f => (Name: Path.GetFileName(f), new FileInfo(f).Length, Path: f)).ToList();
            return OpenInPlace([.. volumes.Select(v => (v.Name, v.Length, (Func<Stream>)(() => new FileRangeStream(v.Path, 0, v.Length))))],
                limits ?? ReadingLimits.Default, cacheRoot ?? ArchivePageSource.DefaultCacheRoot, "フォルダー", mustBeBook: false)!;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ReadingException($"巻を読めません: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 中の巻がすべて、無圧縮で入った ZIP（中身の先頭が「PK」）なら、それぞれの ZIP の中の場所。そうでなければ null（取り出して読む）。
    /// 中の巻が RAR のときは取り出す: RAR の目録は書庫のあちこちに散らばっていて、場所から直接読むと、HDD ではまとめて取り出すより遅い
    /// （2026-12-01 の実測: 781 ページの RAR の目録を読むのに 50 秒）。ZIP の目録は末尾の 1 か所にあるので速い。
    /// </summary>
    private static IReadOnlyList<(long Offset, long Length)>? DirectRanges(string path, IReadOnlyList<ArchiveItem> inner)
    {
        try
        {
            var all = ZipEntryRanges.Of(path);
            var ranges = new List<(long, long)>();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[2];
            foreach (var item in inner)
            {
                if (item.Index >= all.Count || all[item.Index] is not { } range || range.Length != item.Length || range.Length < 22)
                    return null;
                file.Position = range.Offset;
                if (file.ReadAtLeast(head, 2, throwOnEndOfStream: false) < 2 || head[0] != (byte)'P' || head[1] != (byte)'K')
                    return null;
                ranges.Add(range);
            }
            return ranges;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>中の巻を、ZIP の中の場所から直接開く（一時フォルダーには何も置かない）。最初に開けた巻に画像がなければ null（巻ごとの本ではない）。</summary>
    private static NestedArchivePageSource? OpenDirect(string path, IReadOnlyList<ArchiveItem> inner, IReadOnlyList<(long Offset, long Length)> ranges,
        ReadingLimits limits, string cacheRoot, string label) =>
        OpenInPlace([.. inner.Select((item, k) => (item.Name, ranges[k].Length, (Func<Stream>)(() => new FileRangeStream(path, ranges[k].Offset, ranges[k].Length))))],
            limits, cacheRoot, label, mustBeBook: true);

    /// <summary>巻を、置いてある場所から直接開いて 1 冊につなぐ。mustBeBook なら、最初に開けた巻に画像がないとき null。</summary>
    private static NestedArchivePageSource? OpenInPlace(IReadOnlyList<(string Name, long Length, Func<Stream> Open)> inner, ReadingLimits limits, string cacheRoot,
        string label, bool mustBeBook)
    {
        var volumes = new List<IPageSource>();
        var map = new List<(int, int)>();
        var pages = new List<string>();
        var names = new List<(string Name, long Size)>();
        string? error = null;
        var done = false;
        try
        {
            for (var k = 0; k < inner.Count && map.Count < limits.MaxPages; k++)
            {
                IPageSource volume;
                try
                {
                    volume = BookArchive.OpenFlat(inner[k].Open, inner[k].Name, inner[k].Length, limits, cacheRoot);
                }
                catch (ReadingException ex)
                {
                    if (mustBeBook && volumes.Count == 0 && error is null && ex.Message.Contains("画像がありません", StringComparison.Ordinal))
                        return null; // 最初の巻に画像がない: 音声・ゲームの書庫をまとめたものなど（今までと同じ）
                    error ??= $"「{inner[k].Name}」: {ex.Message}";
                    continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    error ??= $"「{inner[k].Name}」: {ex.Message}";
                    continue;
                }
                volumes.Add(volume);
                names.Add((inner[k].Name, inner[k].Length));
                for (var p = 0; p < volume.Pages.Count && map.Count < limits.MaxPages; p++)
                {
                    map.Add((volumes.Count - 1, p));
                    pages.Add($"{inner[k].Name} › {volume.Pages[p]}");
                }
            }
            if (map.Count == 0)
                throw new ReadingException(error is null ? $"{label} の中の書庫に画像がありません" : $"{label} の中の書庫を読めません（{error}）");
            var result = new NestedArchivePageSource(volumes, map, pages, names, null);
            done = true;
            return result;
        }
        finally
        {
            if (!done)
            {
                foreach (var volume in volumes)
                    volume.Dispose();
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
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
        var (volume, page) = _map[index];
        return _volumes[volume].ReadPage(page);
    }

    /// <summary>開いた人が閉じる（OpenVolume で渡した巻がまだ開いていれば、取り出したものはそれを閉じたときに消す）。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
            Release();
    }
}
