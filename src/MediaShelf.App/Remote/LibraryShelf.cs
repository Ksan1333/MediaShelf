using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Remote.Shelf;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Remote;

/// <summary>
/// MediaShelf の棚（library.db とファイル）を、スマホから見るサーバーに渡す（MediaShelf.Remote の IShelf）。
/// - 出す作品：種類が漫画で、ドライブがつながっていて、隠していないメディアのどれかに入っているもの。「R18 を出さない」なら R18 を除く（設計書 9.3）。
/// - ページの数：一覧を出すたびに本を開くと遅いので、裏で数えて覚えておく（キャッシュの page-counts.json）。まだ数えていない本は 0 で、
///   開いたときに数える（ShelfService.Work）。
/// - 続きからの「読み終えた」と端末の時計に直した時刻・シリーズの手直しは、library.db に足した表（remote_progress・remote_series）に置く。
///   DB の版（PRAGMA user_version）は上げない（上げると 1.7GB の複製を作るため。CatalogDatabase の works_token と同じやり方）。
/// - 開いた本は 4 冊まで開いたままにし、5 分使わなければ閉じる。
/// - 公開フォルダーの中の書庫・PDF も、棚に入っていなくても同じ読み方で開く（IBookFiles。2026-12-16）。
/// </summary>
internal sealed class LibraryShelf : IShelf, IBookFiles, IDisposable
{
    private const int MaxOpenBooks = 4;
    private static readonly TimeSpan IdleClose = TimeSpan.FromMinutes(5);

    private readonly LibraryService _library;
    private readonly CatalogDatabase _database;
    private readonly CatalogStore _store;
    private readonly ThumbnailService _thumbnails;
    private readonly string _countsFile;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, OpenBook> _open = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Version, int Pages)> _counts;
    private readonly Timer _timer;
    private readonly CancellationTokenSource _stop = new();
    private Loaded? _loaded;
    private (DateTime At, IReadOnlyList<RootStatus> Roots)? _roots;
    private int _countGeneration;
    private bool _countsDirty;
    private Thread? _counter;

    /// <summary>「R18 を出さない」（サーバーの設定。サーバーを作ったあとで差し込む）。</summary>
    public Func<bool> HideR18 { get; set; } = () => false;

    public LibraryShelf(LibraryService library, CatalogDatabase database, ThumbnailService thumbnails, string cacheDir)
    {
        _library = library;
        _database = database;
        _store = new CatalogStore(database);
        _thumbnails = thumbnails;
        Directory.CreateDirectory(cacheDir);
        _countsFile = Path.Combine(cacheDir, "page-counts.json");
        _counts = LoadCounts(_countsFile);
        EnsureTables(database);
        _timer = new Timer(_ => Housekeeping(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// サーバーが読める DB か（MediaShelf 本体が版を上げたあとか）。版が違えば null と理由。サーバーは DB の版を上げない
    /// （上げるのは MediaShelf 本体だけ。上げる前の複製と進み具合の窓があるため）。
    /// </summary>
    public static string? CheckDatabase(CatalogDatabase database)
    {
        if (!File.Exists(database.DatabasePath))
            return "MediaShelf のライブラリがまだありません。MediaShelf を一度開いてください";
        try
        {
            using var connection = database.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            if (version < database.SchemaVersion)
                return "MediaShelf を一度開いて、ライブラリを新しくしてください";
            if (version > database.SchemaVersion)
                return "MediaShelf が更新されています。サーバーを終了して起動し直してください";
            return null;
        }
        catch (SqliteException e)
        {
            return $"ライブラリを開けません（{e.Message}）";
        }
    }

    private static void EnsureTables(CatalogDatabase database)
    {
        using var connection = database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS remote_progress (
                work_id    TEXT PRIMARY KEY,
                finished   INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS remote_series (
                work_id      TEXT PRIMARY KEY,
                series_id    TEXT,
                series_title TEXT,
                volume       REAL,
                excluded     INTEGER NOT NULL DEFAULT 0
            );
            """;
        command.ExecuteNonQuery();
    }

    // ---- 作品 ----

    private sealed record Loaded(string BaseKey, int Generation, DateTime LoadedAt, IReadOnlyList<ShelfWork> Works,
        IReadOnlyDictionary<string, WorkSummary> Summaries)
    {
        public string Key => $"{BaseKey}:{Generation}";
    }

    /// <summary>棚が変わるたびに変わる値：作品の一覧の印（works_token）・「R18 を出さない」・数えたページの数の世代。</summary>
    public string Revision => Current().Key;

    public IReadOnlyList<ShelfWork> Works() => Current().Works;

    private Loaded Current()
    {
        var hideR18 = HideR18() ? ":1" : ":0";
        var baseKey = (_library.BeginWorksSnapshot() ?? "none") + hideR18;
        var generation = Volatile.Read(ref _countGeneration);
        Loaded? last;
        lock (_lock)
            last = _loaded;
        if (last is not null && last.BaseKey == baseKey)
        {
            if (last.Generation == generation)
                return last;
            // ページの数だけが増えた：DB は読み直さずに数を入れ直す
            var updated = last with { Generation = generation, Works = last.Works.Select(WithCount).ToList() };
            lock (_lock)
                _loaded = updated;
            return updated;
        }
        // MediaShelf 本体が書き込んでいる間（走査など）は印がすぐ変わるので、読み直すのは 10 秒に 1 回まで
        // （「R18 を出さない」を切り替えたときは待たない）
        if (IsFresh(last))
            return last;
        lock (_loadGate) // 同時に頼まれても、読むのは 1 回
        {
            lock (_lock)
                last = _loaded;
            if (last is not null && (last.BaseKey == baseKey || IsFresh(last)))
                return last;
            var loaded = Load(baseKey, generation);
            lock (_lock)
                _loaded = loaded;
            StartCounting();
            return loaded;
        }

        bool IsFresh([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] Loaded? kept) =>
            kept is not null && kept.BaseKey.EndsWith(hideR18, StringComparison.Ordinal) && DateTime.UtcNow - kept.LoadedAt < TimeSpan.FromSeconds(10);
    }

    private readonly Lock _loadGate = new();

    private ShelfWork WithCount(ShelfWork w)
    {
        lock (_lock)
            return _counts.TryGetValue(w.Id, out var c) && c.Version == w.Version && c.Pages != w.Pages ? w with { Pages = c.Pages } : w;
    }

    private Loaded Load(string baseKey, int generation)
    {
        // 28 万件を全部読むと 9 秒かかるので、漫画の作品の ID だけを先に引いてから読む
        var ids = new List<string>();
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM works WHERE kind = $kind AND availability = 'online';";
            command.Parameters.AddWithValue("$kind", EnumText.ToText(MediaKind.Manga));
            using var reader = command.ExecuteReader();
            while (reader.Read())
                ids.Add(reader.GetString(0));
        }
        if (ids.Count == 0)
            return new Loaded(baseKey, generation, DateTime.UtcNow, [], new Dictionary<string, WorkSummary>());
        var works = LibraryService.WithoutMissingFolders(_library.ListWorks(ids, includeMissing: false), Roots()); // ListWorks がフォルダーの設定を付ける
        var matchers = _library.GetMediaDefinitions().Where(m => !m.Hidden).Select(m => new MediaMatcher(m)).ToList();
        var hideR18 = HideR18();
        var locked = _library.LockedWorks(evenOpened: true);
        var list = new List<ShelfWork>();
        var summaries = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        foreach (var w in works)
        {
            if (w.Kind != MediaKind.Manga || w.Availability != Availability.Online)
                continue;
            if (hideR18 && w.EffectiveAgeRating == AgeRating.R18)
                continue;
            if (!matchers.Any(m => m.Contains(w)) || locked(w))
                continue;
            var folder = Path.GetDirectoryName(w.SourcePath) ?? "";
            var added = DateTime.SpecifyKind(w.CreatedAt == default ? w.UpdatedAt : w.CreatedAt, DateTimeKind.Utc);
            list.Add(WithCount(new ShelfWork(w.Id, w.Title, w.FirstFact(NameFields.Author), w.Tags, $"{w.RootId}/{folder}", 0, Rtl: true,
                new DateTimeOffset(added), VersionOf(w))));
            summaries[w.Id] = w;
        }
        return new Loaded(baseKey, generation, DateTime.UtcNow, list, summaries);
    }

    // ---- メディア別（2026-12-17） ----

    public IReadOnlyList<ShelfMedia> Media() =>
        [.. _library.GetMediaDefinitions().Where(m => !m.Hidden && m.Folders.Count > 0).OrderBy(m => m.SortOrder).Select(m => new ShelfMedia(m.Id, m.Name,
            m.OpenAs.ToString().ToLowerInvariant(), [.. m.Folders.Select(f => $"{f.RootId}/{f.RelativePath.Replace('/', '\\').Trim('\\')}").Distinct(StringComparer.OrdinalIgnoreCase)]))];

    private readonly Dictionary<string, (DateTime At, bool HideR18, byte[]? Picture)> _mediaCovers = new(StringComparer.Ordinal);

    public async Task<byte[]?> MediaCoverAsync(string mediaId, CancellationToken ct)
    {
        var hideR18 = HideR18();
        lock (_lock)
            if (_mediaCovers.TryGetValue(mediaId, out var known) && known.HideR18 == hideR18 && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(10))
                return known.Picture;
        var picture = await Task.Run(() => MediaCover(mediaId, hideR18), ct);
        lock (_lock)
            _mediaCovers[mediaId] = (DateTime.UtcNow, hideR18, picture);
        return picture;
    }

    /// <summary>そのメディアの新しい作品のうち、絵のある最初の 1 つ。全部の作品は読まず、新しいほうから 40 件だけを見る。</summary>
    private byte[]? MediaCover(string mediaId, bool hideR18)
    {
        if (_library.GetMediaDefinitions().FirstOrDefault(m => m.Id == mediaId && !m.Hidden) is not { Folders.Count: > 0 } media)
            return null;
        var ids = new List<string>();
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            var places = media.Folders.Select((f, i) =>
            {
                var path = f.RelativePath.Replace('/', '\\').Trim('\\');
                command.Parameters.AddWithValue($"$root{i}", f.RootId);
                command.Parameters.AddWithValue($"$path{i}", path.Length == 0 ? "" : path + "\\");
                return $"(root_id = $root{i} AND substr(source_path, 1, length($path{i})) = $path{i} COLLATE NOCASE)";
            });
            command.CommandText = $"SELECT id FROM works WHERE availability = 'online' AND ({string.Join(" OR ", places)}) ORDER BY created_at DESC LIMIT 40;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                ids.Add(reader.GetString(0));
        }
        if (ids.Count == 0)
            return null;
        var matcher = new MediaMatcher(media);
        var order = ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        var locked = _library.LockedWorks(evenOpened: true);
        return _library.ListWorks(ids).Where(w => matcher.Contains(w) && !locked(w) && !(hideR18 && w.EffectiveAgeRating == AgeRating.R18))
            .OrderBy(w => order[w.Id]).Take(6).Select(ThumbnailJpeg).FirstOrDefault(p => p is not null);
    }

    // ---- ○年前の今日（2026-12-20） ----

    /// <summary>「写真の流れ」に足す・外すフォルダー。PC で「写真の流れ」を切っていれば null（サーバーを作ったあとで差し込む）。</summary>
    public Func<PhotoFolders?> Photos { get; set; } = () => null;

    private readonly Lock _memoryLock = new();
    private (string Key, DateTime At, string Title, IReadOnlyList<Photo> Items)? _memories;

    public ShelfMemories? Memories()
    {
        if (TodaysPhotos() is not var (title, photos) || photos.Count == 0)
            return null;
        var roots = Roots().Where(r => r.State == RootState.Online && r.CurrentPath is not null).ToDictionary(r => r.Root.Id, r => r.CurrentPath!, StringComparer.Ordinal);
        return new(title, [.. photos.Where(p => roots.ContainsKey(p.Work.RootId)).Select(p =>
            new ShelfMemory(p.Work.Id, p.Work.Title, p.Work.Kind == MediaKind.Video, p.At, DateTime.SpecifyKind(p.Work.CreatedAt, DateTimeKind.Utc),
                Path.Combine(roots[p.Work.RootId], p.Work.SourcePath), p.Work.SizeBytes, VersionOf(p.Work)))]);
    }

    public byte[]? MemoryCover(string workId) => TodaysPhotos()?.Items.FirstOrDefault(p => p.Work.Id == workId) is { } photo ? ThumbnailJpeg(photo.Work) : null;

    /// <summary>今日の分。選び直すのは 10 分に 1 回まで。ただし、出しているものが鍵付きのコレクションに入ったら、すぐ選び直す。</summary>
    private (string Title, IReadOnlyList<Photo> Items)? TodaysPhotos()
    {
        if (Photos() is not { } folders)
            return null;
        var (hideR18, today) = (HideR18(), DateOnly.FromDateTime(_library.UtcNow().ToLocalTime()));
        var key = string.Join('|', [$"{today:O}", $"{hideR18}", .. folders.Added, "-", .. folders.Left]);
        var locked = _library.LockedWorks(evenOpened: true);
        lock (_memoryLock)
        {
            if (_memories is not { } known || known.Key != key || DateTime.UtcNow - known.At > TimeSpan.FromMinutes(10) || known.Items.Any(p => locked(p.Work)))
            {
                var shown = _library.GetMediaDefinitions().Where(m => !m.Hidden).Select(m => new MediaMatcher(m)).ToList();
                var found = _library.FindMemories(folders, today, w => !(hideR18 && w.EffectiveAgeRating == AgeRating.R18) && !locked(w) && shown.Any(m => m.Contains(w)));
                _memories = known = (key, DateTime.UtcNow, found?.Title ?? "", found?.Items ?? []);
            }
            return (known.Title, known.Items);
        }
    }

    /// <summary>公開フォルダーの中でも端末に見せないもの（鍵付きのコレクションの作品）。</summary>
    public Func<string, bool> HiddenFiles() => _library.LockedFiles(evenOpened: true).Contains;

    /// <summary>ids のうち、鍵付きのコレクションに入っている作品。</summary>
    public IReadOnlyList<string> LockedIds(IReadOnlyList<string> ids)
    {
        if (!_library.HasLockedCollections())
            return [];
        var locked = _library.LockedWorks(evenOpened: true);
        return [.. _library.ListWorks(ids).Where(locked).Select(w => w.Id)];
    }

    private static string VersionOf(WorkSummary w) => $"{w.SizeBytes:x}-{w.UpdatedAt.Ticks:x}";

    private WorkSummary? Summary(string workId) => Current().Summaries.GetValueOrDefault(workId);

    /// <summary>ルートの番号に付ける名前（登録したフォルダーの表示名。2026-11-30 Pocket の本のフォルダーの一覧）。</summary>
    public string RootName(string rootId)
        => Roots().FirstOrDefault(r => r.Root.Id == rootId)?.Root.DisplayName is { Length: > 0 } name ? name : rootId;

    private IReadOnlyList<RootStatus> Roots()
    {
        lock (_lock)
        {
            if (_roots is { } r && DateTime.UtcNow - r.At < TimeSpan.FromSeconds(30))
                return r.Roots;
        }
        var roots = _library.GetRoots();
        lock (_lock)
            _roots = (DateTime.UtcNow, roots);
        return roots;
    }

    // ---- 開いた本 ----

    private sealed class OpenBook(IPageSource source, string version)
    {
        public IPageSource Source { get; } = source;
        public string Version { get; } = version;
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
        public int Users { get; set; }
    }

    private readonly struct Lease(LibraryShelf owner, OpenBook? book) : IDisposable
    {
        public IPageSource? Source => book?.Source;
        public void Dispose() => owner.Release(book);
    }

    private Lease Acquire(string workId)
    {
        if (Summary(workId) is not { } work)
            return new Lease(this, null);
        var version = VersionOf(work);
        return Acquire(workId, version, () =>
        {
            var (source, _) = _library.OpenBook(work, Roots());
            if (source is not null)
                RecordCount(workId, version, source.Pages.Count);
            return source;
        });
    }

    private Lease Acquire(string key, string version, Func<IPageSource?> open)
    {
        lock (_lock)
        {
            if (_open.TryGetValue(key, out var hit) && hit.Version == version)
            {
                hit.Users++;
                hit.LastUsed = DateTime.UtcNow;
                return new Lease(this, hit);
            }
        }
        if (open() is not { } source)
            return new Lease(this, null);
        var book = new OpenBook(source, version) { Users = 1 };
        List<OpenBook> toClose = [];
        lock (_lock)
        {
            if (_open.Remove(key, out var old))
                toClose.Add(old);
            _open[key] = book;
            // 多すぎたら、使っていない古いものから閉じる
            while (_open.Count > MaxOpenBooks && _open.Where(kv => kv.Value.Users == 0).OrderBy(kv => kv.Value.LastUsed).FirstOrDefault() is { Key: not null } victim)
            {
                _open.Remove(victim.Key);
                toClose.Add(victim.Value);
            }
        }
        foreach (var b in toClose)
            CloseWhenFree(b);
        return new Lease(this, book);
    }

    private readonly List<OpenBook> _closing = [];

    private void Release(OpenBook? book)
    {
        if (book is null)
            return;
        var dispose = false;
        lock (_lock)
        {
            book.Users--;
            book.LastUsed = DateTime.UtcNow;
            if (book.Users <= 0 && _closing.Remove(book))
                dispose = true;
        }
        if (dispose)
            book.Source.Dispose();
    }

    /// <summary>使っている人がいなければ閉じる。いれば、最後の人が返したときに閉じる。</summary>
    private void CloseWhenFree(OpenBook book)
    {
        lock (_lock)
        {
            if (book.Users > 0)
            {
                _closing.Add(book);
                return;
            }
        }
        book.Source.Dispose();
    }

    private void Housekeeping()
    {
        EndViewing(DateTime.UtcNow - ViewClock.Away);
        List<OpenBook> idle = [];
        lock (_lock)
        {
            foreach (var (id, book) in _open.ToList())
            {
                if (book.Users == 0 && DateTime.UtcNow - book.LastUsed > IdleClose)
                {
                    _open.Remove(id);
                    idle.Add(book);
                }
            }
        }
        foreach (var b in idle)
            CloseWhenFree(b);
        SaveCountsIfDirty();
    }

    public IReadOnlyList<string> PageNames(string workId)
    {
        using var lease = Acquire(workId);
        return lease.Source?.Pages.ToList() ?? [];
    }

    /// <summary>巻ごとの書庫をまとめた書庫の巻（名前は PC のビューアのサイドバーの枝と同じ書き方）。</summary>
    public IReadOnlyList<ShelfBookVolume> BookVolumes(string workId)
    {
        using var lease = Acquire(workId);
        return VolumesOf(lease.Source);
    }

    private static IReadOnlyList<ShelfBookVolume> VolumesOf(IPageSource? source)
    {
        if (source is not NestedArchivePageSource { Volumes.Count: > 1 } bundle)
            return [];
        var labels = ViewModels.BookVolumeItem.Labels([.. bundle.Volumes.Select(v => v.Name)]);
        return [.. bundle.Volumes.Select((v, i) => new ShelfBookVolume(labels[i], v.FirstPage, v.PageCount))];
    }

    public IReadOnlyList<long> PageSizes(string workId)
    {
        // ページごとの大きさは書庫を開かないと分からないので、作品の大きさをページの数で割った見積もりにする
        if (Summary(workId) is not { } w)
            return [];
        var pages = PageNames(workId).Count;
        if (pages == 0)
            return [];
        var each = w.SizeBytes / pages;
        return Enumerable.Repeat(each, pages).ToList();
    }

    /// <summary>見開きにしないページ：MediaShelf の既定（表紙を単独）に合わせて 1 ページ目。</summary>
    public IReadOnlyList<int> SinglePages(string workId) => [0];

    public Task<byte[]?> PageAsync(string workId, int index, CancellationToken ct) => Task.Run(() =>
    {
        using var lease = Acquire(workId);
        return ReadPage(lease.Source, index);
    }, ct);

    private static byte[]? ReadPage(IPageSource? source, int index)
    {
        if (source is null || index < 0 || index >= source.Pages.Count)
            return null;
        try
        {
            // PDF は ReadPage を持たない（NotSupportedException）ので、描いて JPEG にする（長い辺は本体のビューアと同じくらい）
            return source is IRenderedPageSource rendered ? RenderedJpeg(rendered.RenderPage(index, PdfLongSide)) : source.ReadPage(index);
        }
        catch (ReadingException)
        {
            return null;
        }
    }

    private const int PdfLongSide = 2400;

    private static byte[] RenderedJpeg(PageBitmap page)
    {
        var image = BitmapSource.Create(page.Width, page.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, page.Bgra, page.Width * 4);
        var encoder = new JpegBitmapEncoder { QualityLevel = 90 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    public async Task<byte[]?> CoverAsync(string workId, CancellationToken ct)
    {
        var cover = await Task.Run(() => ThumbnailJpeg(workId), ct);
        return cover ?? await PageAsync(workId, 0, ct);
    }

    /// <summary>MediaShelf のサムネイル（キャッシュにあればそれ、なければ作ってキャッシュする）を JPEG にしたもの。</summary>
    private byte[]? ThumbnailJpeg(string workId) => Summary(workId) is { } work ? ThumbnailJpeg(work) : null;

    private byte[]? ThumbnailJpeg(WorkSummary work)
    {
        var rootPath = Roots().FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } p } ? p : null;
        if (rootPath is null)
            return null;
        try
        {
            if (_thumbnails.Load(work, rootPath) is not { } image)
                return null;
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception e) when (e is IOException or NotSupportedException or InvalidOperationException or ArgumentException
            or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // ---- 公開フォルダーの中の本 ----

    public bool CanOpen(string fileName) => FileClassifier.Classify(fileName) is FileCategory.Archive or FileCategory.Pdf;

    public string? WorkOf(string path)
    {
        var loaded = Current();
        Dictionary<string, string>? byPath;
        lock (_lock)
            byPath = _byPath is { } last && last.BaseKey == loaded.BaseKey ? last.Map : null;
        if (byPath is null)
        {
            var roots = Roots().Where(r => r is { State: RootState.Online, CurrentPath: not null }).ToDictionary(r => r.Root.Id, r => r.CurrentPath!);
            byPath = new(StringComparer.OrdinalIgnoreCase);
            foreach (var work in loaded.Summaries.Values)
                if (roots.TryGetValue(work.RootId, out var root))
                    byPath[Path.Combine(root, work.SourcePath)] = work.Id;
            lock (_lock)
                _byPath = (loaded.BaseKey, byPath);
        }
        return byPath.GetValueOrDefault(path);
    }

    private (string BaseKey, Dictionary<string, string> Map)? _byPath;

    private Lease AcquireFile(string path, out string version)
    {
        var file = new FileInfo(path);
        version = $"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}";
        return Acquire(path, version, () =>
        {
            try
            {
                return FileClassifier.Classify(path) switch { FileCategory.Archive => BookArchive.Open(path), FileCategory.Pdf => PdfPageSource.Open(path), _ => null };
            }
            catch (Exception e) when (e is ReadingException or InvalidDataException or NotSupportedException)
            {
                return null; // 壊れている・暗号が掛かっている・絵のない書庫
            }
        });
    }

    public FileBook? Open(string path)
    {
        using var lease = AcquireFile(path, out var version);
        return lease.Source is { } source ? new([.. source.Pages], version, VolumesOf(source)) : null;
    }

    Task<byte[]?> IBookFiles.PageAsync(string path, int index, CancellationToken ct) => Task.Run(() =>
    {
        using var lease = AcquireFile(path, out _);
        return ReadPage(lease.Source, index);
    }, ct);

    // ---- ページの数を裏で数える ----

    private void RecordCount(string workId, string version, int pages)
    {
        var changed = false;
        lock (_lock)
        {
            if (!_counts.TryGetValue(workId, out var c) || c != (version, pages))
            {
                _counts[workId] = (version, pages);
                _countsDirty = true;
                changed = true;
            }
        }
        if (changed)
            Interlocked.Increment(ref _countGeneration);
    }

    private void StartCounting()
    {
        lock (_lock)
        {
            if (_counter is { IsAlive: true })
                return;
            _counter = new Thread(CountAll) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "MediaShelf.Server.PageCounter" };
            _counter.Start();
        }
    }

    /// <summary>数えていない本を 1 冊ずつ開いて数える。100 冊ごとに一覧へ入れる（Revision を変える）。</summary>
    private void CountAll()
    {
        Loaded? loaded;
        lock (_lock)
            loaded = _loaded;
        if (loaded is null)
            return;
        var roots = Roots();
        var done = 0;
        foreach (var w in loaded.Works)
        {
            if (_stop.IsCancellationRequested)
                return;
            if (w.Pages > 0 || !loaded.Summaries.TryGetValue(w.Id, out var summary))
                continue;
            lock (_lock)
            {
                if (_counts.TryGetValue(w.Id, out var c) && c.Version == w.Version || _unreadable.Contains((w.Id, w.Version)))
                    continue;
            }
            // 本体で裏の作業を休ませている間・動画を見ている間は、HDD を読まない
            while (Services.DiskRest.IsOn())
                if (_stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)))
                    return;
            int pages;
            try
            {
                pages = Services.BackgroundIo.Run(() =>
                {
                    var (source, _) = _library.OpenBook(summary, roots);
                    using (source)
                        return source?.Pages.Count ?? 0;
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ReadingException or NotSupportedException)
            {
                pages = 0;
            }
            if (pages == 0)
            {
                lock (_lock)
                    _unreadable.Add((w.Id, w.Version)); // 棚が変わるたびに、読めない本を開き直さない（起こし直すまで）
                continue;
            }
            lock (_lock)
            {
                _counts[w.Id] = (w.Version, pages);
                _countsDirty = true;
            }
            if (++done % 100 == 0)
                Interlocked.Increment(ref _countGeneration);
        }
        if (done % 100 != 0)
            Interlocked.Increment(ref _countGeneration);
        SaveCountsIfDirty();
    }

    private readonly HashSet<(string Id, string Version)> _unreadable = [];

    private static Dictionary<string, (string Version, int Pages)> LoadCounts(string file)
    {
        var map = new Dictionary<string, (string, int)>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(file))
                return map;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.TryGetProperty("v", out var v) && p.Value.TryGetProperty("n", out var n) && v.ValueKind == JsonValueKind.String && n.TryGetInt32(out var pages))
                    map[p.Name] = (v.GetString()!, pages);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
        }
        return map;
    }

    private void SaveCountsIfDirty()
    {
        Dictionary<string, (string Version, int Pages)> copy;
        lock (_lock)
        {
            if (!_countsDirty)
                return;
            _countsDirty = false;
            copy = new Dictionary<string, (string, int)>(_counts, StringComparer.Ordinal);
        }
        try
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                foreach (var (id, (version, pages)) in copy)
                {
                    writer.WriteStartObject(id);
                    writer.WriteString("v", version);
                    writer.WriteNumber("n", pages);
                    writer.WriteEndObject();
                }
                writer.WriteEndObject();
            }
            var tmp = _countsFile + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            File.Move(tmp, _countsFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (_lock)
                _countsDirty = true;
        }
    }

    // ---- 続きから・しおり ----

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseUtc(string text) =>
        DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);

    public IReadOnlyDictionary<string, ShelfProgress> AllProgress()
    {
        var map = new Dictionary<string, ShelfProgress>(StringComparer.Ordinal);
        var shown = Current().Summaries;
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.work_id, p.page, p.updated_at, r.finished, r.updated_at
            FROM work_progress p LEFT JOIN remote_progress r ON r.work_id = p.work_id
            WHERE p.page IS NOT NULL;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (!shown.ContainsKey(id))
                continue;
            var page = reader.GetInt32(1);
            var at = ParseUtc(reader.GetString(2));
            // 読み終えた印は、そのあと PC の MediaShelf で開いていなければ使う（PC で開いたら、ページから決め直す）
            var finished = false;
            if (!reader.IsDBNull(3) && !reader.IsDBNull(4))
            {
                var remoteAt = ParseUtc(reader.GetString(4));
                if (remoteAt >= at.AddSeconds(-1))
                    finished = reader.GetInt64(3) != 0;
                if (remoteAt > at)
                    at = remoteAt;
            }
            map[id] = new ShelfProgress(page, finished, at);
        }
        return map;
    }

    public void SaveProgress(string workId, ShelfProgress progress)
    {
        // 時刻は端末の時計を直したもの（ShelfService.SaveProgress）。CatalogStore.SaveProgress は今の時刻を書くので、ここで直接書く
        using var connection = _database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO work_progress (work_id, page, position_ms, updated_at)
                SELECT $id, $page, NULL, $at WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
                ON CONFLICT (work_id) DO UPDATE SET page = excluded.page, position_ms = NULL, updated_at = excluded.updated_at;
                INSERT INTO remote_progress (work_id, finished, updated_at) VALUES ($id, $finished, $at)
                ON CONFLICT (work_id) DO UPDATE SET finished = excluded.finished, updated_at = excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$id", workId);
            command.Parameters.AddWithValue("$page", progress.Page);
            command.Parameters.AddWithValue("$at", Utc(progress.UpdatedAt));
            command.Parameters.AddWithValue("$finished", progress.Finished ? 1 : 0);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        ReadOnPhone(workId, progress);
    }

    // ---- 見た記録（2026-12-19。docs/design/features/stats.md）。PC から送った分だけが分かる ----

    /// <summary>記録を残すか（設定の「機能」の「記録」）。</summary>
    internal Func<bool> KeepsRecords { get; set; } = () => false;

    private readonly Dictionary<string, ViewClock> _viewing = new(StringComparer.Ordinal);

    /// <summary>端末で動画・音声のファイルを見ている（送るたびに来る）。</summary>
    public void Watched(string path)
    {
        if (WorkOf(path) is { } id && Summary(id) is { Kind: MediaKind.Video or MediaKind.Audio } work)
            Touch(id, work.Kind == MediaKind.Audio ? ViewKind.Listen : ViewKind.Watch, null, false);
    }

    /// <summary>端末で本のページを送った。あとからまとめて届いた分（端末に保存して読んだもの）は残さない。</summary>
    private void ReadOnPhone(string workId, ShelfProgress progress)
    {
        if (DateTimeOffset.UtcNow - progress.UpdatedAt < TimeSpan.FromMinutes(1))
            Touch(workId, ViewKind.Read, progress.Page, progress.Finished);
    }

    private void Touch(string workId, ViewKind kind, int? page, bool finished)
    {
        if (!KeepsRecords())
            return;
        var now = DateTime.UtcNow;
        EndViewing(now - ViewClock.Away);
        lock (_viewing)
        {
            if (!_viewing.TryGetValue(workId, out var clock))
                _viewing[workId] = clock = new(workId, kind, now, phone: true);
            clock.Touch(now);
            if (page is { } at)
                clock.Page(at, finished);
        }
    }

    /// <summary>before より前から動きのないものを、見終わったとして書く。</summary>
    private void EndViewing(DateTime before)
    {
        List<ViewClock> ended;
        lock (_viewing)
        {
            ended = [.. _viewing.Values.Where(c => c.LastUtc < before)];
            foreach (var clock in ended)
                _viewing.Remove(clock.WorkId);
        }
        foreach (var view in ended.Select(c => c.ToEvent()).OfType<ViewEvent>())
        {
            try
            {
                _store.AddViewEvent(view);
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                // 記録を残せなくても、見るのは続ける
            }
        }
    }

    public IReadOnlyList<int> Bookmarks(string workId) => _store.GetBookmarks(workId);

    public void SetBookmark(string workId, int page, bool on) => _store.SetBookmark(workId, page, on);

    // ---- シリーズの手直し ----

    public IReadOnlyList<SeriesOverride> SeriesOverrides()
    {
        var list = new List<SeriesOverride>();
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT work_id, series_id, series_title, volume, excluded FROM remote_series ORDER BY work_id;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SeriesOverride(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.GetInt64(4) != 0));
        }
        return list;
    }

    public void SaveSeriesOverride(SeriesOverride o)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        if (o.SeriesId is null && o.SeriesTitle is null && o.Volume is null && !o.Excluded)
        {
            command.CommandText = "DELETE FROM remote_series WHERE work_id = $id;";
            command.Parameters.AddWithValue("$id", o.WorkId);
        }
        else
        {
            command.CommandText = """
                INSERT INTO remote_series (work_id, series_id, series_title, volume, excluded) VALUES ($id, $sid, $title, $volume, $excluded)
                ON CONFLICT (work_id) DO UPDATE SET series_id = excluded.series_id, series_title = excluded.series_title,
                    volume = excluded.volume, excluded = excluded.excluded;
                """;
            command.Parameters.AddWithValue("$id", o.WorkId);
            command.Parameters.AddWithValue("$sid", (object?)o.SeriesId ?? DBNull.Value);
            command.Parameters.AddWithValue("$title", (object?)o.SeriesTitle ?? DBNull.Value);
            command.Parameters.AddWithValue("$volume", o.Volume is { } v ? v : DBNull.Value);
            command.Parameters.AddWithValue("$excluded", o.Excluded ? 1 : 0);
        }
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _timer.Dispose();
        EndViewing(DateTime.MaxValue);
        SaveCountsIfDirty();
        List<OpenBook> all;
        lock (_lock)
        {
            all = [.. _open.Values, .. _closing];
            _open.Clear();
            _closing.Clear();
        }
        foreach (var b in all)
            b.Source.Dispose();
    }
}
