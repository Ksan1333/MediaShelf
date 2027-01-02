using System.IO;
using System.Net.Http;
using MediaShelf.Collecting;
using MediaShelf.Organizing;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.App.Collect;

/// <summary>持っている漫画のシリーズ。Key は比べる形の名前、Name は調べる名前、Last は持っているいちばん新しい巻の番号。</summary>
public sealed record OwnedSeries(string Key, string Name, double Last);

/// <summary>ホームに出す新刊（シリーズごとに、いちばん新しい巻）。Newer は持っているものより新しい巻の数。</summary>
public sealed record NewVolume(string Key, string Title, double Volume, string? Issued, string Link, double Owned, int Newer);

/// <summary>
/// 新刊の検知（docs/spec/authors-collect.md）。持っている漫画のシリーズを、国立国会図書館サーチで 7 日ごとに調べ、結果をデータのフォルダーの
/// new-releases.json に覚える。国立国会図書館サーチへは 20 秒に 1 回まで、429（回数の制限）や 503 が来たら 1 時間休む。
/// 送るのはシリーズの名前（ローマ字の名前はカタカナの読み）だけで、R18 の作品は調べない。
/// </summary>
internal sealed class NewReleaseWatcher
{
    public const string FileName = "new-releases.json";

    private readonly NewReleaseStore _store;
    private readonly LookupWeb _web;

    public NewReleaseWatcher(string dataDirectory, LookupWeb web)
    {
        _store = new NewReleaseStore(Path.Combine(dataDirectory, FileName));
        _web = web;
    }

    /// <summary>テスト用: 決めた返事をする相手で作る。</summary>
    internal NewReleaseWatcher(string dataDirectory, HttpMessageHandler? handler, Func<DateTimeOffset>? now = null, TimeSpan? gap = null)
        : this(dataDirectory, new LookupWeb(handler, now, gap, gap))
    {
    }

    /// <summary>今わかっている新刊。</summary>
    public IReadOnlyList<NewVolume> Newer(IReadOnlyList<OwnedSeries> owned) => NewerOf(owned, _store.All());

    internal static IReadOnlyList<NewVolume> NewerOf(IReadOnlyList<OwnedSeries> owned, IEnumerable<SeriesCheck> checks)
    {
        var byKey = checks.ToDictionary(c => c.Key);
        var list = new List<NewVolume>();
        foreach (var s in owned)
        {
            if (!byKey.TryGetValue(s.Key, out var c) || c.Title is null) continue;
            var newer = c.Volumes.Where(v => v.Volume > s.Last).ToList();
            if (newer.MaxBy(v => v.Volume) is { } latest)
                list.Add(new NewVolume(s.Key, c.Title, latest.Volume, latest.Issued, latest.Link, s.Last, newer.Count));
        }
        return [.. list.OrderByDescending(v => v.Issued ?? "", StringComparer.Ordinal).ThenBy(v => v.Title, StringComparer.CurrentCulture)];
    }

    /// <summary>これから調べるシリーズの数（回数の制限で休んでいる間は 0）。</summary>
    public int CountDue(IReadOnlyList<OwnedSeries> owned) => _web.IsResting ? 0 : owned.Count(s => NewReleases.IsDue(_store.Get(s.Key), _web.Now));

    /// <summary>
    /// 調べるころのシリーズを順に調べる。回数の制限・つながらないときは、その回はそこでやめる（次の回に続きから）。
    /// found は 1 シリーズ調べるごとに呼ぶ。調べた数を返す。
    /// </summary>
    public async Task<int> CheckAsync(IReadOnlyList<OwnedSeries> owned, Action<SeriesCheck>? found, CancellationToken cancellationToken)
    {
        var done = 0;
        foreach (var s in owned)
        {
            if (_web.IsResting) break;
            if (!NewReleases.IsDue(_store.Get(s.Key), _web.Now)) continue;
            if (await LookUpAsync(s, cancellationToken) is not { } check) break;
            _store.Put(check);
            done++;
            found?.Invoke(check);
        }
        return done;
    }

    /// <summary>1 シリーズを調べる。途中で止まったら null（覚えない）。</summary>
    private async Task<SeriesCheck?> LookUpAsync(OwnedSeries s, CancellationToken ct)
    {
        var from = DateOnly.FromDateTime(_web.Now.LocalDateTime).AddYears(-NewReleases.YearsBack);
        SeriesCheck Found(string query, (string Title, IReadOnlyList<ReleaseVolume> Volumes) hit) => new(s.Key, query, _web.Now, hit.Title, hit.Volumes);
        SeriesCheck NotFound(string? query) => new(s.Key, query, _web.Now, null, []);

        if (!s.Name.All(char.IsAscii))
        {
            // 日本語の名前は、そのまま題名で引く
            if (await NdlAsync(s.Name, from, ct) is not { } books) return null;
            return NewReleases.Match(s.Name, isReading: false, books) is { } hit ? Found(s.Name, hit) : NotFound(s.Name);
        }
        if (NewReleases.ToKatakana(s.Name) is { } reading)
        {
            if (await NdlAsync(reading, from, ct) is not { } books) return null;
            if (NewReleases.Match(reading, isReading: true, books) is { } hit) return Found(reading, hit);
        }
        // 読みで当たらない（英語の混じった名前など）：英語版 Wikipedia で日本語の題名を探して引き直す
        if (await _web.WikipediaAsync(NewReleases.WikipediaUrl(s.Name), ct) is not { } json) return null;
        foreach (var title in NewReleases.ParseWikipedia(json).Take(2))
        {
            if (await NdlAsync(title, from, ct) is not { } books) return null;
            if (NewReleases.Match(title, isReading: false, books) is { } hit) return Found(title, hit);
        }
        return NotFound(null);
    }

    private Task<IReadOnlyList<BookRecord>?> NdlAsync(string title, DateOnly from, CancellationToken ct) => _web.BooksAsync(NewReleases.NdlUrl(title, from), ct);

    /// <summary>
    /// 持っている漫画から、シリーズと持っている最後の巻を作る。名前に巻の番号がある作品と、巻をまとめた zip（中の巻の名前の番号）を使う。
    /// 番号のない 1 冊は入れない。「最終巻」のあるシリーズは、finished のときだけ入れる（番号の分かる巻の、いちばん後ろの番号を使う）。works は（名前, 本体のフルパス）。
    /// </summary>
    internal static IReadOnlyList<OwnedSeries> OwnedSeriesOf(IEnumerable<(string Title, string? Path)> works, Func<string, IReadOnlyList<string>>? entries = null, bool finished = false)
    {
        entries ??= path => VolumeBundles.IsVolumeFolder(path) || VolumeBundles.IsBundle(path) ? VolumeBundles.EntryNames(path) : [];
        var marks = new List<(string Key, string Name, double Number)>();
        foreach (var (title, path) in works)
        {
            var mark = SeriesGrouper.Parse(title);
            var numbers = new List<double>();
            if (mark.Number is { } n) numbers.Add(n);
            else if (path is not null && (string.Equals(System.IO.Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase) || VolumeBundles.IsVolumeFolder(path)))
            {
                try
                {
                    numbers.AddRange(entries(path).Select(e => SeriesGrouper.Parse(System.IO.Path.GetFileNameWithoutExtension(e)).Number).OfType<double>());
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    // 読めない zip は飛ばす
                }
            }
            if (numbers.Count == 0 || NewReleases.SearchName(mark.BaseTitle) is not { } name) continue;
            var key = NewReleases.FoldTitle(name);
            if (key.Length == 0) continue;
            marks.AddRange(numbers.Select(x => (key, name, x)));
        }
        return [.. marks.GroupBy(m => m.Key)
            .Where(g => finished || g.All(m => m.Number < SeriesGrouper.LastNumber))
            .Select(g => new OwnedSeries(g.Key, g.First().Name, g.Where(m => m.Number < SeriesGrouper.LastNumber).Select(m => m.Number).DefaultIfEmpty().Max()))
            .OrderBy(s => s.Key, StringComparer.Ordinal)];
    }

    /// <summary>発売日の書き方（「2026/12/11」「2026年12月」「2026年」。今日より後なら「発売予定」も付ける）。</summary>
    internal static string DescribeIssued(string? issued, DateOnly today)
    {
        if (issued is null) return "発売日不明";
        var parts = issued.Split('-');
        var text = parts.Length switch { 3 => $"{parts[0]}/{int.Parse(parts[1])}/{int.Parse(parts[2])}", 2 => $"{parts[0]}年{int.Parse(parts[1])}月", _ => $"{parts[0]}年" };
        return string.CompareOrdinal(issued, today.ToString(parts.Length switch { 3 => "yyyy-MM-dd", 2 => "yyyy-MM", _ => "yyyy" })) > 0 ? $"{text} 発売予定" : $"{text} 発売";
    }

    internal static string Number(double n) => n.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
}
