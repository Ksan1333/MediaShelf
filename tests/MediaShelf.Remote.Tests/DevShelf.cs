using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>
/// 架空の棚（テストと開発用の起動）。名前はすべて架空（tools/go-mock と同じ並び）。ページは ffmpeg で描いた色の絵
/// （ffmpeg がなければ小さな灰色の JPEG）。続きから・しおり・シリーズの手直しは、覚えるだけ。
/// </summary>
public sealed class DevShelf : IShelf
{
    private readonly List<ShelfWork> _works = [];
    private readonly Dictionary<string, ShelfProgress> _progress = [];
    private readonly Dictionary<string, SortedSet<int>> _bookmarks = [];
    private readonly List<SeriesOverride> _overrides = [];
    private readonly byte[][] _pages;
    private int _rev;
    private readonly Lock _lock = new();

    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T12:00:00+09:00", System.Globalization.CultureInfo.InvariantCulture);

    private DevShelf(byte[][] pages) => _pages = pages;

    /// <summary>「変えたので読み直して」と言われた回数。</summary>
    public int Refreshed { get; private set; }

    public void Refresh() => Refreshed++;

    /// <summary>文字に起こした文（ファイルの名前ごと）。</summary>
    public Dictionary<string, IReadOnlyList<ShelfSpokenLine>> Spoken { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<ShelfSpokenHit> FindSpoken(string folder, IReadOnlyList<string> words, int most) =>
        [.. Spoken.SelectMany(s => s.Value.Select(l => (Name: s.Key, Line: l)))
            .Where(x => words.All(w => x.Line.Text.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Select(x => Directory.EnumerateFiles(folder, x.Name, SearchOption.AllDirectories).Select(p => new ShelfSpokenHit(p, x.Line.StartMs, x.Line.Text)).FirstOrDefault())
            .OfType<ShelfSpokenHit>().Take(most)];

    /// <summary>「両方から出す」にした曲と、フォルダーの作品の場所。</summary>
    public HashSet<string> Both { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? Album { get; set; }

    /// <summary>動画・音声の続きから（ファイルの名前ごと）と、作品の中のファイル（作品の ID/場所 → フルパス）。</summary>
    public Dictionary<string, ShelfPlayback> Played { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> WorkFiles { get; } = new(StringComparer.Ordinal);

    public string? FileOfWork(string workId, string path) => WorkFiles.GetValueOrDefault($"{workId}/{path}");
    public ShelfPlayback? PlaybackOf(string path) => Played.GetValueOrDefault(Path.GetFileName(path));

    public bool SavePlayback(string path, ShelfPlayback playback, bool finished)
    {
        if (path.Contains("作品ではない", StringComparison.Ordinal)) return false;
        if (PlaybackOf(path) is not { } old || old.UpdatedAt < playback.UpdatedAt) Played[Path.GetFileName(path)] = finished ? playback with { PositionMs = 0 } : playback;
        return true;
    }

    public string? AlbumFolder(string path) => Album;
    public string WordsOf(string path) => Spoken.ContainsKey(Path.GetFileName(path)) ? ShelfWords.Rough : ShelfWords.None;
    public bool BothSides(string path) => Both.Contains(Path.GetFileName(path));
    public string? OnlySide(string path, CancellationToken ct) => path.Contains("左", StringComparison.Ordinal) ? "left" : null;

    public bool SetBothSides(string path, bool on)
    {
        if (on) Both.Add(Path.GetFileName(path)); else Both.Remove(Path.GetFileName(path));
        return true;
    }

    public ShelfScript? FollowScript(string track, string script, string text)
    {
        var lines = text.Split('\n');
        if (script.EndsWith(".lrc", StringComparison.Ordinal) && Path.GetFileNameWithoutExtension(script) != Path.GetFileNameWithoutExtension(track))
            return new(lines, null, "other_track");
        // 「02:」で始まる行のある台本は、行の頭の番号の曲が読む（1 つの台本に何曲分も入っている・曲ごとに台本が分かれている見本）
        if (text.Contains("02:", StringComparison.Ordinal))
        {
            var mine = lines.Select((l, i) => l.StartsWith(Path.GetFileName(track)[..2] + ":", StringComparison.Ordinal) ? (int?)(i * 1500) : null).ToList();
            return mine.Exists(s => s is not null) ? new(lines, mine, null, mine.Count(s => s is not null) / 10.0) : new(lines, null, "no_match");
        }
        return Path.GetFileName(track).StartsWith("01", StringComparison.Ordinal) ? new(lines, [.. lines.Select((l, i) => l.Length > 0 ? (int?)(i * 1500) : null)]) : new(lines, null, "no_words");
    }

    public IReadOnlyList<ShelfSpokenLine> Transcript(string path) => Spoken.TryGetValue(Path.GetFileName(path), out var lines) ? lines : [];

    public static DevShelf Create(string dir, bool draw = true)
    {
        Directory.CreateDirectory(dir);
        string[] colors = ["0xF4F1EA", "0xEDE7DA", "0xE8EEF4", "0xF3E9EE", "0xEAF2E6", "0xF2EEE3"];
        var pages = new byte[colors.Length][];
        for (var i = 0; i < colors.Length; i++)
        {
            var p = Path.Combine(dir, $"page{i}.jpg");
            if (!File.Exists(p))
            {
                if (draw && Samples.Ffmpeg is { } ff)
                {
                    var boxes = $"drawbox=x=60:y=60:w=1080:h=760:color=0x222222:t=6,drawbox=x=60:y=860:w=520:h=780:color=0x222222:t=6,drawbox=x=620:y=860:w=520:h=780:color=0x222222:t=6,drawbox=x={200 + i * 120}:y=260:w=260:h=200:color=0x9AA6C8:t=fill";
                    Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", $"color=c={colors[i]}:s=1200x1700", "-vf", boxes, "-frames:v", "1", "-q:v", "5", p], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
                }
                if (!File.Exists(p)) File.WriteAllBytes(p, Samples.TinyJpeg);
            }
            pages[i] = File.ReadAllBytes(p);
        }
        var s = new DevShelf(pages);
        s.Fill();
        return s;
    }

    private int _seq;

    private string Add(string title, string author, string[] tags, int pages, string folder, double addedDaysAgo)
    {
        var id = $"w{++_seq}";
        _works.Add(new ShelfWork(id, title, author, tags, folder, pages, true, Now - TimeSpan.FromDays(addedDaysAgo), $"v{_seq}"));
        return id;
    }

    private void Fill()
    {
        void Series(string title, string author, string[] labels, string[] tags, int pages = 28, double days = 30)
        {
            for (var i = 0; i < labels.Length; i++) Add($"{title} {labels[i]}", author, tags, pages, $@"E:\マンガ\{author}", days - i);
        }
        Series("星図の測量士", "灯台工房", ["第1巻", "第2巻", "第3巻", "第3巻（再録版）", "第4巻", "第5巻"], ["SF", "旅"]);
        Series("第七書架の司書", "月面書房", ["上", "中", "下"], ["ファンタジー"]);
        Series("海辺の自販機", "しおかぜ堂", ["前編", "後編"], ["日常"], days: 3);
        Series("夜行列車アンソロジー", "寝台車組合", ["vol.1", "vol.2", "vol.3"], ["アンソロジー"], days: 60);
        Series("きのこ探偵の事件簿", "森の灯り社", [.. Enumerable.Range(1, 12).Select(i => $"{i}巻")], ["ミステリー"], days: 90);
        foreach (var (title, author, tag, days) in new[]
        {
            ("コーヒーと猫の研究", "湯気の研究会", "日常", 1), ("雨の日のロボット", "ブリキ屋", "SF", 5), ("屋上の天文部", "星見サークル", "青春", 8),
            ("真夜中のパン屋", "こむぎ舎", "日常", 12), ("灯台守の一年", "灯台工房", "短編集", 15), ("砂漠の郵便配達", "らくだ便", "旅", 20),
        })
            Add(title, author, [tag], 18 + title.Length * 3 % 20, $@"E:\マンガ\{author}", days);
        void Prog(string id, int page, bool finished, double daysAgo) => _progress[id] = new ShelfProgress(page, finished, Now - TimeSpan.FromDays(daysAgo));
        Prog("w1", 27, true, 6); Prog("w2", 27, true, 4); Prog("w3", 12, false, 0.1);
        Prog("w7", 27, true, 2); Prog("w8", 9, false, 1);
    }

    public string Revision { get { lock (_lock) return $"r{_rev}"; } }

    public IReadOnlyList<ShelfWork> Works() { lock (_lock) return [.. _works]; }

    public IReadOnlyDictionary<string, ShelfProgress> AllProgress() { lock (_lock) return new Dictionary<string, ShelfProgress>(_progress); }

    public void SaveProgress(string workId, ShelfProgress progress) { lock (_lock) _progress[workId] = progress; }

    public IReadOnlyList<int> Bookmarks(string workId) { lock (_lock) return _bookmarks.TryGetValue(workId, out var b) ? [.. b] : []; }

    public void SetBookmark(string workId, int page, bool on)
    {
        lock (_lock)
        {
            if (!_bookmarks.TryGetValue(workId, out var b)) _bookmarks[workId] = b = [];
            if (on) b.Add(page); else b.Remove(page);
        }
    }

    private ShelfWork W(string id) { lock (_lock) return _works.First(w => w.Id == id); }

    public IReadOnlyList<string> PageNames(string workId) => [.. Enumerable.Range(1, W(workId).Pages).Select(i => $"{i:000}.jpg")];

    public IReadOnlyList<long> PageSizes(string workId) => [.. Enumerable.Range(0, W(workId).Pages).Select(i => (long)_pages[i % _pages.Length].Length)];

    public IReadOnlyList<int> SinglePages(string workId) => [0];

    public Task<byte[]?> PageAsync(string workId, int index, CancellationToken ct)
        => Task.FromResult<byte[]?>(index >= 0 && index < W(workId).Pages ? _pages[(index + workId.Length) % _pages.Length] : null);

    public Task<byte[]?> CoverAsync(string workId, CancellationToken ct) => PageAsync(workId, 0, ct);

    public IReadOnlyList<SeriesOverride> SeriesOverrides() { lock (_lock) return [.. _overrides]; }

    public void SaveSeriesOverride(SeriesOverride o)
    {
        lock (_lock)
        {
            _overrides.RemoveAll(x => x.WorkId == o.WorkId);
            _overrides.Add(o);
        }
    }

    /// <summary>棚に作品を足す（走査したことにする）。</summary>
    public void AddWork(string title, string author, string folder)
    {
        lock (_lock)
        {
            Add(title, author, [], 20, folder, 0);
            _rev++;
        }
    }
}
