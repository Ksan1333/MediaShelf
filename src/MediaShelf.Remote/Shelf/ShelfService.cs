using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MediaShelf.Remote.Shelf;

/// <summary>
/// 棚の見せ方（設計書 4.2・5 章）：シリーズにまとめた一覧・並べ替え・絞り込み・作品とシリーズの JSON・続きの巻・続きからのそろえ方。
/// 答えの形は MediaShelf Go と Pocket が読む形（tools/go-mock/server.mjs と同じ）。
/// </summary>
public sealed class ShelfService(IShelf shelf)
{
    private sealed record Catalog(string Key, IReadOnlyList<ShelfWork> Works, IReadOnlyList<SeriesGroup> Series, IReadOnlyList<ShelfWork> Singles,
        Dictionary<string, ShelfWork> ById, Dictionary<string, (SeriesGroup Series, int Index)> VolumeOf, Dictionary<string, SeriesGroup> SeriesById);

    private readonly Lock _lock = new();
    private Catalog? _catalog;

    public IShelf Shelf => shelf;

    private Catalog Current()
    {
        var overrides = shelf.SeriesOverrides();
        var key = shelf.Revision + "|" + string.Join(";", overrides.Select(o => $"{o.WorkId},{o.SeriesId},{o.SeriesTitle},{o.Volume},{o.Excluded}"));
        lock (_lock)
        {
            if (_catalog is { } c && c.Key == key) return c;
            var works = shelf.Works();
            var (series, singles) = SeriesGrouper.Group(works, overrides);
            var volumeOf = new Dictionary<string, (SeriesGroup, int)>();
            foreach (var s in series)
                for (var i = 0; i < s.Volumes.Count; i++) volumeOf[s.Volumes[i].Work.Id] = (s, i);
            _catalog = new Catalog(key, works, series, singles, works.ToDictionary(w => w.Id), volumeOf, series.ToDictionary(s => s.Id));
            return _catalog;
        }
    }

    public string Revision => Current().Key;

    // ---- フォルダー（2026-11-30 ユーザー「本や動画もスマホと PC を選べるようにして、PC を選んだらどのフォルダを読み込むか選ぶようにして」） ----
    // 作品の Folder は「ルートの番号/ルートからのフォルダー」（区切りは \。ルートのすぐ下なら「番号/」）。
    // フォルダーの番号もこの形にし、そのフォルダーと下のフォルダーの作品を「そのフォルダーの作品」とする。

    private static (string Root, string[] Parts) SplitFolder(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return ("", []);
        var slash = folder.IndexOf('/');
        var root = slash < 0 ? folder : folder[..slash];
        var rel = slash < 0 ? "" : folder[(slash + 1)..];
        return (root, rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FolderId(string root, IEnumerable<string> parts) => root + "/" + string.Join('\\', parts);

    /// <summary>作品 [w] が、フォルダー [folder]（FolderId の形）にじかにあるか（下のフォルダーは入れない）。</summary>
    public static bool DirectlyIn(ShelfWork w, string folder)
        => InFolder(w, folder) && SplitFolder(w.Folder).Parts.Length == SplitFolder(folder).Parts.Length;

    /// <summary>作品 [w] が、フォルダー [folder]（FolderId の形）かその下にあるか。</summary>
    public static bool InFolder(ShelfWork w, string folder)
    {
        var (root, parts) = SplitFolder(folder);
        var (wr, wp) = SplitFolder(w.Folder);
        if (!string.Equals(root, wr, StringComparison.OrdinalIgnoreCase) || wp.Length < parts.Length) return false;
        for (var i = 0; i < parts.Length; i++)
            if (!string.Equals(parts[i], wp[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// [parent]（なければいちばん上＝ルート）のすぐ下のフォルダーと、それぞれの下にある作品の数。[here] は [parent] そのものに置いた作品の数。
    /// [path] は上からの道（パンくず）。
    /// </summary>
    public JsonObject Folders(string? parent)
    {
        var works = Current().Works;
        var folders = new JsonArray();
        var path = new JsonArray();
        var here = 0;
        var cmp = StringComparer.Create(new System.Globalization.CultureInfo("ja-JP"), true);
        if (string.IsNullOrEmpty(parent))
        {
            foreach (var g in works.GroupBy(w => SplitFolder(w.Folder).Root, StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0)
                         .OrderBy(g => shelf.RootName(g.Key), cmp))
                folders.Add(new JsonObject { ["id"] = FolderId(g.Key, []), ["name"] = shelf.RootName(g.Key), ["count"] = g.Count() });
        }
        else
        {
            var (root, parts) = SplitFolder(parent);
            path.Add(new JsonObject { ["id"] = FolderId(root, []), ["name"] = shelf.RootName(root) });
            for (var i = 0; i < parts.Length; i++)
                path.Add(new JsonObject { ["id"] = FolderId(root, parts.Take(i + 1)), ["name"] = parts[i] });
            var inside = works.Where(w => InFolder(w, parent)).ToList();
            here = inside.Count(w => SplitFolder(w.Folder).Parts.Length == parts.Length);
            foreach (var g in inside.Where(w => SplitFolder(w.Folder).Parts.Length > parts.Length)
                         .GroupBy(w => SplitFolder(w.Folder).Parts[parts.Length], StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, cmp))
                folders.Add(new JsonObject { ["id"] = FolderId(root, parts.Append(g.Key)), ["name"] = g.Key, ["count"] = g.Count() });
        }
        return new JsonObject { ["parent"] = string.IsNullOrEmpty(parent) ? null : parent, ["path"] = path, ["folders"] = folders, ["here"] = here };
    }

    /// <summary>
    /// 1 冊。ページの数をまだ数えていない（0）なら、ここで本を開いて数える（PC の棚は、一覧を出すときには全部を数え終えていないことがある。
    /// 数えた数は IShelf が覚え、Revision が変わって次の一覧に入る）。
    /// </summary>
    public ShelfWork? Work(string id)
    {
        var w = Current().ById.GetValueOrDefault(id);
        if (w is { Pages: 0 } && shelf.PageNames(id) is { Count: > 0 } names)
            return w with { Pages = names.Count };
        return w;
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);

    private static string State(ShelfProgress? p) => p is null ? "unread" : p.Finished ? "finished" : "reading";

    private static double Pct(ShelfWork w, ShelfProgress? p) => p is null ? 0 : p.Finished ? 1 : Math.Min(1, (p.Page + 1) / (double)Math.Max(1, w.Pages));

    /// <summary>表紙の道。中身の版（v）を付ける（2026-12-01 ユーザー「サムネイルはキャッシュしときたい」：版が同じなら端末は 1 年覚えてよい）。</summary>
    private static string Cover(ShelfWork w) => $"/api/shelf/works/{Uri.EscapeDataString(w.Id)}/thumb?v={Uri.EscapeDataString(w.Version)}";

    private static JsonArray Strings(IEnumerable<string> xs) => new([.. xs.Select(x => (JsonNode?)x)]);

    public static JsonObject? ProgressJson(ShelfProgress? p)
        => p is null ? null : new JsonObject { ["page"] = p.Page, ["finished"] = p.Finished, ["updatedAt"] = Iso(p.UpdatedAt) };

    private JsonObject WorkJson(Catalog c, ShelfWork w, IReadOnlyDictionary<string, ShelfProgress> progress)
    {
        var p = progress.GetValueOrDefault(w.Id);
        JsonObject? series = null;
        if (c.VolumeOf.TryGetValue(w.Id, out var v))
        {
            var vol = v.Series.Volumes[v.Index];
            series = new JsonObject { ["id"] = v.Series.Id, ["title"] = v.Series.Title, ["label"] = vol.Label, ["volume"] = vol.Number, ["duplicate"] = vol.Duplicate };
        }
        return new JsonObject
        {
            ["type"] = "work",
            ["id"] = w.Id,
            ["title"] = w.Title,
            ["author"] = w.Author,
            ["tags"] = Strings(w.Tags),
            ["pages"] = w.Pages,
            ["rtl"] = w.Rtl,
            ["cover"] = Cover(w),
            ["state"] = State(p),
            ["percent"] = (int)Math.Round(Pct(w, p) * 100),
            ["progress"] = p is null ? null : ProgressJson(p),
            ["series"] = series,
            ["addedAt"] = Iso(w.AddedAt),
            ["lastOpenedAt"] = p is null ? null : Iso(p.UpdatedAt),
        };
    }

    /// <summary>続きの巻：読みかけの巻、なければ読了の次の巻、全部読了なら null。重複の巻は飛ばす。</summary>
    private static ShelfWork? NextVolume(SeriesGroup s, IReadOnlyDictionary<string, ShelfProgress> progress)
    {
        var vols = s.Volumes.Where(v => !v.Duplicate).Select(v => v.Work).ToList();
        var reading = vols.Where(w => State(progress.GetValueOrDefault(w.Id)) == "reading").MaxBy(w => progress[w.Id].UpdatedAt);
        if (reading is not null) return reading;
        var lastDone = -1;
        for (var i = 0; i < vols.Count; i++) if (State(progress.GetValueOrDefault(vols[i].Id)) == "finished") lastDone = i;
        return lastDone + 1 < vols.Count ? vols[lastDone + 1] : null;
    }

    private JsonObject SeriesJson(Catalog c, SeriesGroup s, IReadOnlyDictionary<string, ShelfProgress> progress, bool full)
    {
        var real = s.Volumes.Where(v => !v.Duplicate).ToList();
        var opened = s.Volumes.Select(v => progress.GetValueOrDefault(v.Work.Id)).Where(p => p is not null).Select(p => p!.UpdatedAt).ToList();
        var done = real.Count(v => State(progress.GetValueOrDefault(v.Work.Id)) == "finished");
        var next = NextVolume(s, progress);
        var o = new JsonObject
        {
            ["type"] = "series",
            ["id"] = s.Id,
            ["title"] = s.Title,
            ["author"] = s.Author,
            ["count"] = real.Count,
            ["finishedCount"] = done,
            ["cover"] = Cover(next ?? s.Volumes[0].Work),
            ["state"] = done == real.Count ? "finished" : opened.Count > 0 ? "reading" : "unread",
            ["percent"] = real.Count == 0 ? 0 : (int)Math.Round(done * 100.0 / real.Count),
            ["lastOpenedAt"] = opened.Count > 0 ? Iso(opened.Max()) : null,
            ["addedAt"] = Iso(s.Volumes.Max(v => v.Work.AddedAt)),
            ["tags"] = Strings(s.Volumes.SelectMany(v => v.Work.Tags).Distinct()),
            ["next"] = next is null ? null : new JsonObject { ["id"] = next.Id, ["label"] = s.Volumes.First(v => v.Work.Id == next.Id).Label },
        };
        if (full) o["volumes"] = new JsonArray([.. s.Volumes.Select(v => (JsonNode)WorkJson(c, v.Work, progress))]);
        return o;
    }

    /// <summary>メディア別のいちばん上（2026-12-17）。本体を起こさずに出せるよう、メディアの設定だけを返す（中の作品は、漫画は棚、ほかは本体に聞く）。</summary>
    public JsonArray Media()
    {
        var media = shelf.Media() is { Count: > 0 } defined ? defined : [new ShelfMedia("manga", "マンガ", "manga", [])];
        return [.. media.Select(m => (JsonNode)new JsonObject
        {
            ["id"] = m.Id, ["name"] = m.Name, ["kind"] = m.Kind, ["folders"] = new JsonArray([.. m.Folders.Select(f => (JsonNode)f)]),
        })];
    }

    /// <summary>作品の一覧。group=series（既定）ならシリーズを 1 件にまとめる。sort：recent・added・author・title。filter：all・unread・reading・finished。</summary>
    public JsonObject List(string? q, string? sort, string? group, string? filter, int offset, int limit, string? folder = null)
        => List(q, sort, group, filter, offset, limit, string.IsNullOrEmpty(folder) ? [] : [folder]);

    /// <summary>[List] の、いくつかのフォルダーで絞る形（2026-12-01 ユーザー「本は複数追加したい」）。どれかのフォルダーの下にあれば出す。空なら絞らない。</summary>
    public JsonObject List(string? q, string? sort, string? group, string? filter, int offset, int limit, IReadOnlyCollection<string> folders)
        => List(q, sort, group, filter, offset, limit, folders, exact: false);

    /// <summary>
    /// [exact] なら、選んだフォルダーにじかにある作品だけ（下のフォルダーのものは出さない。2026-12-01 ユーザー「サブフォルダがあったら、そのフォルダを画面に出して、フォルダを選んだらメディアを出して」。
    /// 下のフォルダーは [Folders] で出す）。
    /// </summary>
    public JsonObject List(string? q, string? sort, string? group, string? filter, int offset, int limit, IReadOnlyCollection<string> folders, bool exact)
    {
        var c = Current();
        // フォルダーで絞るとき（2026-11-30）：シリーズは、巻のどれかがそのフォルダーにあれば出す
        var picked = folders.Where(f => !string.IsNullOrEmpty(f)).ToList();
        bool Inside(ShelfWork w) => picked.Count == 0 || picked.Any(f => exact ? DirectlyIn(w, f) : InFolder(w, f));
        var progress = shelf.AllProgress();
        var key = (q ?? "").Trim().ToLowerInvariant();
        bool Hit(params IEnumerable<string?>[] xs) => key.Length == 0 || xs.SelectMany(x => x).Any(x => x is not null && x.ToLowerInvariant().Contains(key));
        var items = new List<JsonObject>();
        if (group != "none")
        {
            foreach (var s in c.Series)
                if (s.Volumes.Any(v => Inside(v.Work)) && Hit([s.Title, s.Author], s.Volumes.SelectMany(v => v.Work.Tags))) items.Add(SeriesJson(c, s, progress, false));
            foreach (var w in c.Singles)
                if (Inside(w) && Hit([w.Title, w.Author], w.Tags)) items.Add(WorkJson(c, w, progress));
        }
        else
        {
            foreach (var w in c.Works)
                if (Inside(w) && Hit([w.Title, w.Author], w.Tags)) items.Add(WorkJson(c, w, progress));
        }
        if (filter is "unread" or "reading" or "finished") items = items.Where(i => (string?)i["state"] == filter).ToList();
        static DateTimeOffset T(JsonNode? n) => n is null ? DateTimeOffset.MinValue : DateTimeOffset.Parse((string)n!, System.Globalization.CultureInfo.InvariantCulture);
        var cmp = StringComparer.Create(new System.Globalization.CultureInfo("ja-JP"), false);
        IEnumerable<JsonObject> sorted = sort switch
        {
            "added" => items.OrderByDescending(i => T(i["addedAt"])),
            "author" => items.OrderBy(i => (string?)i["author"] ?? "", cmp).ThenBy(i => (string?)i["title"] ?? "", cmp),
            "title" => items.OrderBy(i => (string?)i["title"] ?? "", cmp),
            _ => items.OrderByDescending(i => T(i["lastOpenedAt"])).ThenByDescending(i => T(i["addedAt"])),
        };
        var all = sorted.ToList();
        var page = all.Skip(offset).Take(limit).ToList();
        return new JsonObject
        {
            ["items"] = new JsonArray([.. page.Select(x => (JsonNode)x)]),
            ["total"] = all.Count,
            ["next"] = offset + page.Count < all.Count ? (offset + page.Count).ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
        };
    }

    /// <summary>最後に読んだ作品（どの端末でも）。</summary>
    public JsonObject? Recent()
    {
        var c = Current();
        var progress = shelf.AllProgress();
        var last = progress.Where(kv => c.ById.ContainsKey(kv.Key)).OrderByDescending(kv => kv.Value.UpdatedAt).Select(kv => c.ById[kv.Key]).FirstOrDefault();
        return last is null ? null : WorkJson(c, last, progress);
    }

    public JsonObject? Series(string id)
    {
        var c = Current();
        return c.SeriesById.TryGetValue(id, out var s) ? SeriesJson(c, s, shelf.AllProgress(), full: true) : null;
    }

    /// <summary>作品の詳しい情報（しおり・同じシリーズの次の巻つき）。</summary>
    public JsonObject? WorkDetail(string id)
    {
        var c = Current();
        if (!c.ById.TryGetValue(id, out var w)) return null;
        var o = WorkJson(c, w, shelf.AllProgress());
        o["bookmarks"] = new JsonArray([.. shelf.Bookmarks(id).Order().Select(b => (JsonNode)b)]);
        JsonObject? next = null, prev = null;
        if (c.VolumeOf.TryGetValue(id, out var v))
        {
            var vols = v.Series.Volumes.Where(x => !x.Duplicate).ToList();
            var i = vols.FindIndex(x => x.Work.Id == id);
            if (i >= 0 && i + 1 < vols.Count) next = new JsonObject { ["id"] = vols[i + 1].Work.Id, ["label"] = vols[i + 1].Label, ["cover"] = Cover(vols[i + 1].Work) };
            // 前の巻（2026-12-02。ビューアの最初のページの前へ払うと、同じシリーズの前の巻の最後のページへ）
            if (i > 0) prev = new JsonObject { ["id"] = vols[i - 1].Work.Id, ["label"] = vols[i - 1].Label, ["cover"] = Cover(vols[i - 1].Work) };
        }
        o["next"] = next;
        o["prev"] = prev;
        return o;
    }

    public JsonObject Pages(ShelfWork w)
    {
        var o = new JsonObject
        {
            ["count"] = w.Pages,
            ["rtl"] = w.Rtl,
            ["names"] = Strings(shelf.PageNames(w.Id)),
            ["single"] = new JsonArray([.. shelf.SinglePages(w.Id).Select(n => (JsonNode)n)]),
        };
        // まとめた書庫の巻（2026-12-02。ビューアが 1 巻ずつ読む。古い端末は読まないだけ）
        if (shelf.BookVolumes(w.Id) is { Count: > 1 } vols)
            o["volumes"] = new JsonArray([.. vols.Select(v => (JsonNode)new JsonObject { ["label"] = v.Label, ["first"] = v.First, ["count"] = v.Count })]);
        return o;
    }

    /// <summary>
    /// オフライン保存の目録（設計書 4.4・8.1）。compact は長い辺 1,800 px・品質 80 に縮めたページ（大きさは見積もり）、
    /// original は元のまま。
    /// </summary>
    public JsonObject Package(ShelfWork w, string profile)
    {
        var sizes = shelf.PageSizes(w.Id);
        var compact = profile != "original";
        var pages = new JsonArray();
        long total = 0;
        var esc = Uri.EscapeDataString(w.Id);
        for (var n = 0; n < w.Pages; n++)
        {
            var orig = n < sizes.Count ? sizes[n] : 0;
            var size = compact ? (orig > 0 ? Math.Min(orig, 450_000) : 350_000) : orig;
            total += size;
            pages.Add(new JsonObject { ["n"] = n, ["url"] = compact ? $"/api/shelf/works/{esc}/pages/{n}?w=1800&q=80" : $"/api/shelf/works/{esc}/pages/{n}", ["size"] = size });
        }
        return new JsonObject { ["id"] = w.Id, ["profile"] = compact ? "compact" : "original", ["version"] = w.Version, ["cover"] = Cover(w), ["pages"] = pages, ["size"] = total };
    }

    /// <summary>
    /// 続きからを保存する。端末の時計のずれを避けるため、端末が送った「読んだ時刻」と「送った時刻」の差を PC の今から引いた時刻にして、
    /// 前に残っていたものより新しいときだけ書く（設計書 4.2）。戻り値は残った続きから。
    /// </summary>
    public ShelfProgress SaveProgress(ShelfWork w, int page, bool? finished, DateTimeOffset? clientTime, DateTimeOffset? sentAt, DateTimeOffset now)
    {
        // まだページを数えていない本（Pages が 0）は、端末の言うページのまま残す（前は 0 ページ目にしていた）
        page = w.Pages > 0 ? Math.Clamp(page, 0, w.Pages - 1) : Math.Max(0, page);
        var at = ReadAt(clientTime, sentAt, now);
        var done = finished ?? (w.Pages > 0 && page >= w.Pages - 1);
        var current = shelf.AllProgress().GetValueOrDefault(w.Id);
        if (current is not null && current.UpdatedAt >= at) return current;
        var p = new ShelfProgress(page, done, at);
        shelf.SaveProgress(w.Id, p);
        return p;
    }

    /// <summary>端末で読んだ・見た時刻（PC の時計で）。</summary>
    internal static DateTimeOffset ReadAt(DateTimeOffset? clientTime, DateTimeOffset? sentAt, DateTimeOffset now)
    {
        var at = clientTime is { } ct && sentAt is { } sa ? now - (sa - ct) : clientTime ?? now;
        return at > now ? now : at;
    }

    /// <summary>
    /// シリーズの手直し：merge（選んだ巻を 1 つのシリーズにまとめる）・exclude（シリーズから外す）・include（外したのを戻す）・
    /// volume（巻の番号を直す）・rename（シリーズの名前を変える）。
    /// </summary>
    public void Edit(string action, IReadOnlyList<string> workIds, string? title, double? volume)
    {
        var c = Current();
        var ids = workIds.Where(c.ById.ContainsKey).ToList();
        if (ids.Count == 0) throw new ArgumentException("作品を選んでください");
        var existing = shelf.SeriesOverrides().GroupBy(o => o.WorkId).ToDictionary(g => g.Key, g => g.Last());
        SeriesOverride Cur(string id) => existing.GetValueOrDefault(id) ?? new SeriesOverride(id, null, null, null, false);
        switch (action)
        {
            case "merge":
                var sid = "m" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", ids.Order()))))[..12];
                var t = string.IsNullOrWhiteSpace(title) ? SeriesGrouper.Parse(c.ById[ids[0]].Title).BaseTitle : title.Trim();
                foreach (var id in ids) shelf.SaveSeriesOverride(Cur(id) with { SeriesId = sid, SeriesTitle = t, Excluded = false });
                break;
            case "exclude":
                foreach (var id in ids) shelf.SaveSeriesOverride(Cur(id) with { SeriesId = null, Excluded = true });
                break;
            case "include":
                foreach (var id in ids) shelf.SaveSeriesOverride(Cur(id) with { Excluded = false });
                break;
            case "volume":
                if (ids.Count != 1 || volume is null) throw new ArgumentException("巻を 1 つ選び、番号を入れてください");
                shelf.SaveSeriesOverride(Cur(ids[0]) with { Volume = volume });
                break;
            case "rename":
                if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("名前を入れてください");
                // 自動でまとめたシリーズは、名前を変えると手で作ったシリーズになる（ID は今のまま）
                if (c.VolumeOf.TryGetValue(ids[0], out var v))
                    foreach (var vol in v.Series.Volumes) shelf.SaveSeriesOverride(Cur(vol.Work.Id) with { SeriesId = v.Series.Id, SeriesTitle = title.Trim(), Excluded = false });
                else throw new ArgumentException("シリーズの巻を選んでください");
                break;
            default:
                throw new ArgumentException($"知らない操作です: {action}");
        }
    }
}
