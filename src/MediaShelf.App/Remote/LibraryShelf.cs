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

    public void Refresh()
    {
        lock (_lock)
            _loaded = _loaded is { } last ? last with { LoadedAt = default } : null;
    }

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
        // （「R18 を出さない」を切り替えたときと、スマホから変えたあと〔Refresh〕は待たない）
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
            list.Add(WithCount(new ShelfWork(w.Id, w.Title, AuthorTags.NamesOf(w).FirstOrDefault(), w.Tags, $"{w.RootId}/{folder}", 0, Rtl: true,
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

    public IReadOnlyList<ShelfSpokenHit> FindSpoken(string folder, IReadOnlyList<string> words, int most) =>
        [.. _library.FindSpoken(folder, words, most).Select(h => new ShelfSpokenHit(h.Path, h.StartMs, h.Text))];

    /// <summary>
    /// 再生に合わせて出す字幕（PC の音声の画面と同じ順）: 曲と同じ名前の字幕、なければ台本の文に聞き取りの時刻を付けたもの、それもなければ文字起こし。
    /// </summary>
    public IReadOnlyList<ShelfSpokenLine> Transcript(string path)
    {
        var (words, isFile) = Spoken(path);
        var made = words.Count == 0 || isFile || FileClassifier.Classify(path) != FileCategory.Audio ? null : ScriptCaptions.Best(ScriptsAround(path), words);
        return [.. (made ?? words).Select(l => new ShelfSpokenLine(l.StartMs, l.EndMs!.Value, l.Text))];
    }

    public string WordsOf(string path) =>
        FileClassifier.Classify(path) == FileCategory.Audio && WordsBeside(path).Count > 0 ? ShelfWords.File
        : _library.GetTranscript(path) is not { } found ? ShelfWords.None
        : found.Lines.Count == 0 ? ShelfWords.Silent
        : found.Lines.All(l => l.Words is null) ? ShelfWords.Rough : ShelfWords.Heard;

    /// <summary>作品のフォルダー（1 曲だけの作品なら、曲と同じフォルダー）の中の、台本かもしれないテキスト（20 個まで）。</summary>
    private List<string> ScriptsAround(string track)
    {
        try
        {
            var (folder, depth) = AlbumFolder(track) is { } album ? (album, SearchOption.AllDirectories) : (Path.GetDirectoryName(track)!, SearchOption.TopDirectoryOnly);
            return [.. Directory.EnumerateFiles(folder, "*.txt", depth)
                .Where(f => new FileInfo(f).Length is > 200 and < 4 * 1024 * 1024).Order(StringComparer.OrdinalIgnoreCase).Take(20)
                .Select(f => MediaShelf.Remote.Files.TextFile.Read(f)?.Text).OfType<string>()];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>曲と同じフォルダーの、同じ名前の字幕があればそれを、なければ文字起こしを使う。</summary>
    private (IReadOnlyList<TimedLine> Lines, bool IsFile) Spoken(string path) =>
        FileClassifier.Classify(path) == FileCategory.Audio && WordsBeside(path) is { Count: > 0 } words
            ? ([.. words.Select((l, i) => new TimedLine(l.StartMs, l.EndMs ?? (i + 1 < words.Count ? words[i + 1].StartMs : l.StartMs + 5000), l.Text))], true)
        : (_library.GetTranscript(path) is { } found ? [.. found.Lines.Select(l => new TimedLine(l.StartMs, l.EndMs, l.Text, l.Words))] : [], false);

    /// <summary>曲と同じ名前の字幕（同じフォルダーになければ、作品のフォルダーの中のもの。PC の音声の画面と同じ）。中国語・韓国語のものは使わない（日本語の聞き取りを使う）。</summary>
    private IReadOnlyList<TimedLine> WordsBeside(string track)
    {
        try
        {
            return Path.GetDirectoryName(track) is not { } folder ? []
                : Find(folder, SearchOption.TopDirectoryOnly) ?? (AlbumFolder(track) is { } album ? Find(album, SearchOption.AllDirectories) : null) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        IReadOnlyList<TimedLine>? Find(string folder, SearchOption depth) => Directory.EnumerateFiles(folder, "*", depth)
            .Where(f => TimedText.IsTimedText(f) && TimedText.BelongsTo(f, track)).Order(StringComparer.OrdinalIgnoreCase)
            .Select(f => MediaShelf.Remote.Files.TextFile.Read(f) is { } read ? TimedText.Parse(read.Text, f) : []).FirstOrDefault(l => l.Count > 0 && !TimedText.IsTranslated(l));
    }

    // ---- 音声の画面 ----

    /// <summary>曲か、曲の入っているフォルダーの作品（棚の一覧は漫画だけなので、場所から直接引く）。</summary>
    private WorkSummary? AudioWorkOf(string path) => _library.FindWorkHolding(path, Roots());

    public string? AlbumFolder(string path) =>
        AudioWorkOf(path) is { Unit: WorkUnit.Folder } work ? _library.FullPathOf(work, Roots()) : null;

    public ShelfScript? FollowScript(string track, string script, string text)
    {
        // 時刻の付いた文（字幕）なら、その時刻のまま。ほかの曲の字幕なら、送らずに見せるだけ
        if (TimedText.IsTimedText(script) && TimedText.Parse(text, script) is { Count: > 0 } timed)
            return new([.. timed.Select(l => l.Text.ReplaceLineEndings(" "))], TimedText.BelongsTo(script, track) ? [.. timed.Select(l => (int?)l.StartMs)] : null,
                TimedText.BelongsTo(script, track) ? null : "other_track", TimedText.BelongsTo(script, track) ? 1 : 0);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var (words, _) = Spoken(track);
        if (words.Count == 0)
            return new(lines, null, "no_words");
        var match = ScriptAlign.Match(lines, words);
        return match.IsGood ? new(lines, match.Starts, null, match.Covered) : new(lines, null, "no_match");
    }

    public string? OnlySide(string path, CancellationToken ct) => Playback.Sound.RememberedOnlySide(path, ct) switch
    {
        Playback.SoundSide.Left => "left",
        Playback.SoundSide.Right => "right",
        _ => null,
    };

    public bool BothSides(string path) => AudioWorkOf(path) is { } work && _library.GetBothSides(work);

    public bool SetBothSides(string path, bool on)
    {
        if (AudioWorkOf(path) is not { } work)
            return false;
        _library.SetBothSides(work, on);
        return true;
    }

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

    public (string WorkId, int Page)? VolumeOf(string path)
    {
        if (_library.FindWorkHolding(path, Roots()) is not { } found || Summary(found.Id) is not { } work || !LibraryService.IsVolumeFolder(work))
            return null;
        using var lease = Acquire(work.Id);
        var name = Path.GetFileName(path);
        if ((lease.Source as NestedArchivePageSource)?.Volumes.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)) is not { } volume)
            return null;
        // その巻を読みかけていれば、続きから
        var page = _library.GetProgress(work)?.Page ?? 0;
        return (work.Id, page >= volume.FirstPage && page < volume.FirstPage + volume.PageCount ? page : volume.FirstPage);
    }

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

    /// <summary>数える専用のスレッドの入り口。ここで外へ投げると、サーバーごと落ちる（library.db が開けない間など）ので、やめて記録だけ残す。</summary>
    private void CountAll()
    {
        try
        {
            CountBooks();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            MediaShelf.App.Collect.CrashLog.Write($"本のページ数を数えるのをやめました: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>数えていない本を 1 冊ずつ開いて数える。100 冊ごとに一覧へ入れる（Revision を変える）。</summary>
    private void CountBooks()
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
        ProgressSaved?.Invoke(workId);
    }

    /// <summary>端末が続きからを書いた作品（MediaShelf 本体に知らせて、開いたままの画面を合わせる）。</summary>
    internal Action<string>? ProgressSaved { get; set; }

    // ---- 動画・音声の続きから（2027-01-02） ----

    public string? FileOfWork(string workId, string path)
    {
        if (_library.ListWorks([workId]).FirstOrDefault() is not { Availability: Availability.Online } work
            || HideR18() && work.EffectiveAgeRating == AgeRating.R18 || _library.LockedWorks(evenOpened: true)(work) || _library.FullPathOf(work, Roots()) is not { } place)
            return null;
        // 整理の作品の中身を開くとき（WorkPlaces）と同じ決まり：ファイルの束の作品は、その束のファイルだけ
        var root = new MediaShelf.Remote.Data.RemoteRoot(0, "", work.Unit == WorkUnit.Group ? Path.GetDirectoryName(place)! : place, Writable: false)
        {
            Only = work.Unit == WorkUnit.Group ? _library.GetWorkFileNames(work).ToHashSet(StringComparer.OrdinalIgnoreCase) : null,
        };
        try
        {
            return root.Resolve(path);
        }
        catch (MediaShelf.Remote.Files.RemotePathException)
        {
            return null;
        }
    }

    /// <summary>そのファイルが、どの作品の何曲目・何話目か（PC で流すときの並びでの番号。続きからはその番号で残る）。</summary>
    private (WorkSummary Work, int Index, int Count)? TrackOf(string path)
    {
        var roots = Roots();
        if (_library.FindWorkHolding(path, roots) is not { Kind: MediaKind.Video or MediaKind.Audio } work || _library.OpenPlaylist(work, roots).Items is not { } items)
            return null;
        var index = items.ToList().FindIndex(i => string.Equals(Path.GetFullPath(i.Path), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : (work, index, items.Count);
    }

    public ShelfPlayback? PlaybackOf(string path) =>
        TrackOf(path) is { } track && _library.GetProgress(track.Work) is { } at && (at.Page ?? 0) == track.Index
            ? new ShelfPlayback(at.PositionMs ?? 0, new DateTimeOffset(at.UpdatedAt)) : null;

    public bool SavePlayback(string path, ShelfPlayback playback, bool finished)
    {
        if (TrackOf(path) is not { } track)
            return false;
        // 最後まで見たら、PC と同じく次の曲・話の頭。最後の 1 つなら、次は最初から
        var (index, position) = !finished ? (track.Index, playback.PositionMs) : (track.Index + 1 < track.Count ? track.Index + 1 : 0, 0L);
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO work_progress (work_id, page, position_ms, updated_at)
            SELECT $id, $index, $position, $at WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET page = excluded.page, position_ms = excluded.position_ms, updated_at = excluded.updated_at
                WHERE work_progress.updated_at < excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$id", track.Work.Id);
        command.Parameters.AddWithValue("$index", index);
        command.Parameters.AddWithValue("$position", position);
        command.Parameters.AddWithValue("$at", Utc(playback.UpdatedAt));
        if (command.ExecuteNonQuery() > 0)
            ProgressSaved?.Invoke(track.Work.Id);
        return true;
    }

    // ---- 見た記録（2026-12-19。docs/design/features/stats.md）。PC から送った分だけが分かる ----

    /// <summary>記録を残すか（設定の「機能」の「記録」）。</summary>
    internal Func<bool> KeepsRecords { get; set; } = () => false;

    private readonly Dictionary<string, ViewClock> _viewing = new(StringComparer.Ordinal);

    /// <summary>端末で動画・音声のファイルを見ている（送るたびに来る）。</summary>
    public void Watched(string path)
    {
        if (!KeepsRecords())
            return;
        // 棚の一覧（WorkOf）は漫画だけなので、場所から引く（前は一覧から引いていて、動画・音声の記録が残らなかった）。同じファイルを少しずつ送る間は、引き直さない
        var last = _watched;
        if (last?.Path != path || DateTime.UtcNow - last.At > TimeSpan.FromMinutes(1))
            _watched = last = new(path, DateTime.UtcNow, _library.FindWorkHolding(path, Roots()));
        if (last.Work is { Kind: MediaKind.Video or MediaKind.Audio } work)
            Touch(work.Id, work.Kind == MediaKind.Audio ? ViewKind.Listen : ViewKind.Watch, null, false);
    }

    private sealed record WatchedFile(string Path, DateTime At, WorkSummary? Work);

    private volatile WatchedFile? _watched;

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
