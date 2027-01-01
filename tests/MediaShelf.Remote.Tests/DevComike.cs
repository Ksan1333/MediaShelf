using System.Text.Json.Nodes;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>
/// 架空のコミケモード（テストと開発用の起動）。サークル・作者・ホールの形・絵はすべて架空で、リンクは example.com、外へは取りに行かない。
/// 印とメモは覚えるだけ。
/// </summary>
public sealed class DevComike : IComike
{
    public const string Event = "C109", Other = "架空オンリー3";

    private static readonly (string Id, string Name, string Area, string[] Blocks)[] HallList =
    [
        ("east123", "東1・2・3ホール", "東", ["Ａ", "カ", "ク", "ウ", "ノ", "タ", "ナ", "ハ", "マ", "ヤ", "ラ", "ワ"]),
        ("east7", "東7ホール", "東", ["Ｂ", "Ｋ", "Ｕ", "Ｎ", "Ｔ", "Ｈ"]),
        ("west12", "西1・2ホール", "西", ["あ", "か", "く", "う", "の", "た", "な", "は", "ま"]),
        ("south12", "南1・2ホール", "南", ["ａ", "ｋ", "ｕ", "ｎ", "ｔ"]),
    ];

    private static readonly string[] Heads = ["星図", "灯台", "砂糖", "汽車", "夜間", "鉛筆", "海辺", "月面", "綿雲", "氷点", "木曜", "歯車", "水槽", "方眼"];
    private static readonly string[] Tails = ["工房", "書房", "製作所", "倶楽部", "出版局", "通信", "文庫", "観測所", "研究会", "便り"];
    private static readonly string[] Genres = ["創作(少年)", "創作(少女)", "ゲーム(その他)", "アニメ(その他)", "同人ソフト", "評論・情報", "オリジナル雑貨", "鉄道・旅行・メカミリ"];
    private static readonly string[] Results = ["✓ 買えた 1500円", "✕ 買えなかった", "〒 委託あり", "✓ 買えた", "✕ 委託なし", "✓✕〒 委託あり", "新刊セット 1500\n既刊 500×2"];
    private static readonly string[] OriginalNames = ["架空の作品い", "架空の作品ろ", "架空の作品は"];

    private readonly List<ComikeBoardCircle> _circles = [], _others = [];
    private readonly Dictionary<long, (ComikeMark Mark, string? Memo)> _marks = [];
    private readonly Dictionary<long, string> _buys = [];
    private readonly Dictionary<long, DateTimeOffset> _visited = [];
    private readonly Dictionary<string, string> _plan = new() { ["must"] = "0" };
    private readonly Dictionary<long, string> _creators = [];
    private readonly Dictionary<long, string> _cuts = [];
    private readonly Dictionary<long, (Dictionary<string, string> Links, List<string> Posts)> _links = [];
    private readonly List<(string Key, long Id, ComikeShotKind? Kind, string File)> _added = [];
    /// <summary>作者のアイコンのある人（サークルの番号を、そのまま作者の番号に使う）。</summary>
    private readonly HashSet<long> _faces = [];
    private readonly string _dir;
    private readonly string[] _pictures;
    private readonly Lock _lock = new();

    /// <summary>取りに行ったことにした絵の数。</summary>
    public int Fetched;

    private DevComike(string dir, string[] pictures) => (_dir, _pictures) = (dir, pictures);

    /// <param name="draw">絵を ffmpeg で描く（false・ffmpeg がなければ、小さな灰色の JPEG）。</param>
    public static DevComike Create(string dir, bool draw = true)
    {
        Directory.CreateDirectory(dir);
        string[] colors = ["0x5B8DB8", "0xD98E5A", "0x6BAA75", "0xB57BB0", "0xC9A23F", "0x4F9C9C"];
        string Draw(string name, string size, string color, string boxes)
        {
            var file = Path.Combine(dir, name);
            if (File.Exists(file)) return file;
            if (draw && Samples.Ffmpeg is { } ff)
                Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", $"color=c={color}:s={size}", "-vf", boxes, "-frames:v", "1", "-q:v", "4", file], TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            if (!File.Exists(file)) File.WriteAllBytes(file, Samples.TinyJpeg);
            return file;
        }
        var comike = new DevComike(dir, [.. colors.Select((c, i) => Draw($"work{i}.jpg", "480x480", c, $"drawbox=x={60 + i * 30}:y=80:w=150:h=150:color=white@0.7:t=fill,drawbox=x=0:y=330:w=480:h=150:color=0x2B3040@0.6:t=fill"))]);
        comike.Fill([.. colors.Select((c, i) => Draw($"cut{i}.jpg", "520x738", c, $"drawbox=x=0:y=0:w=520:h=738:color=black:t=8,drawbox=x={80 + i * 20}:y=120:w=240:h=300:color=white@0.8:t=fill,drawbox=x=0:y=560:w=520:h=178:color=0x1D2230@0.8:t=fill"))]);
        return comike;
    }

    private void Fill(string[] cuts)
    {
        for (var h = 0; h < HallList.Length; h++)
        {
            var (hall, _, area, blocks) = HallList[h];
            for (var day = 1; day <= 3; day++)
            {
                var id = 90_000_000L + h * 100_000 + day * 10_000;
                foreach (var block in blocks)
                    for (var n = 1; n <= 48; n++)
                        foreach (var side in n % 11 == 0 ? new[] { "ab" } : ["a", "b"])
                            _circles.Add(One(id++, day, hall, $"{area}{block}{n:00}{side}"));
            }
        }
        // 企業ブース（配置図はない）
        for (var day = 1; day <= 3; day++)
            for (var n = 0; n < 12; n++)
                _circles.Add(new(9_000_000_000 + day * 100_000_000 + n, day, "company", $"企業{1100 + n * 11}", $"架空の会社{n + 1}", "", "企業（西3ホール）") { X = $"fic_booth{n}", Links = [new("home", "出展の内容", "https://example.com/booths")] });
        // もう 1 つの催し（1 日・会場 1 つ・場所は「A01a」の形。PC が場所の番号から描いた地図）
        foreach (var block in OtherBlocks)
            for (var n = 1; n <= 24; n++)
                foreach (var side in new[] { "a", "b" })
                    _others.Add(One(70_000_000L + _others.Count, 1, "all", $"{block}{n:00}{side}") with { Links = [], Works = [], Menus = [], Shots = _others.Count % 15 == 0 ? ["1-1"] : [], News = [], Samples = _others.Count % 30 == 0 ? ["1-1", "2-1"] : [] });
        for (var k = 0; k < _others.Count; k++)
        {
            if (k % 15 == 0) _marks[_others[k].Id] = ((ComikeMark)(k % 3 + 1), null);
            if (k % 22 == 3) _creators[_others[k].Id] = _others[k].Author;
        }
        // 2 日目の西を多めに（本物のお気に入りも、日とホールでかたよる）
        var i = 0;
        foreach (var c in _circles.Where(c => c.Hall == "company" && c.Id % 5 == 1))
            (_marks[c.Id], _buys[c.Id]) = ((ComikeMark.Want, null), "✓ 買えた 800円");
        foreach (var c in _circles.Where(c => c.Hall != "company").Where((c, k) => (k * 7919L + c.Day * 31) % (c is { Hall: "west12", Day: 2 } ? 13 : 89) == 0))
        {
            i++;
            var mark = i % 9 == 0 ? ComikeMark.Must : i % 6 == 1 ? ComikeMark.Maybe : ComikeMark.Want;
            _marks[c.Id] = (mark, i % 8 == 2 ? "新刊セット（架空）を先に。売り切れが早いので 1 番目に回る" : null);
            if (i % 5 != 3) _buys[c.Id] = Results[i % Results.Length];
            if (i % 10 == 4) _visited[c.Id] = DateTimeOffset.UnixEpoch.AddDays(20_000).AddMinutes(i);
            if (i % 3 != 0) _cuts[c.Id] = cuts[i % cuts.Length];
            if (i % 4 != 0) _creators[c.Id] = c.Author;
            if (i % 5 != 0) _faces.Add(c.Id);
        }
        foreach (var c in _circles.Where(c => c.Hall != "company").Where((c, k) => (k * 31L + c.Day) % 157 == 0 && !_marks.ContainsKey(c.Id)))
            _creators[c.Id] = c.Author;
    }

    private static ComikeBoardCircle One(long id, int day, string hall, string place)
    {
        var k = (int)(id % 99_991);
        var name = $"{Heads[k % Heads.Length]}{Tails[k / Heads.Length % Tails.Length]}" + (k % 13 == 0 ? "（架空のとても長いサークル名・第二分室）" : k % 3 == 0 ? $" {k % 90 + 10}" : "");
        var works = Enumerable.Range(0, k % 9).Select(n => n % 4 == 3
            ? new ComikeBoardWork("dlsite", "DLsite", $"https://example.com/dlsite/{id}-{n}", k % 5 == 0, false)
            : n == 1 ? new ComikeBoardWork("melonbooks", "メロンブックス", $"https://example.com/melonbooks/{id}", k % 5 == 0, k % 2 == 0) { Shop = true }
            : new ComikeBoardWork("pixiv", "pixiv", $"https://example.com/pixiv/{id}-{n}", k % 5 == 0, k % 2 == 0)).ToList();
        return new(id, day, hall, place, name, k % 9 == 0 ? "" : $"架空の作者{k}", Genres[k / 7 % Genres.Length])
        {
            Adult = k % 5 == 0,
            X = k % 4 == 0 ? null : $"fic_{k}",
            Originals = k % 6 == 0 ? [OriginalNames[k % OriginalNames.Length]] : [],
            Links =
            [
                new("catalog", "公式カタログ", $"https://example.com/catalog/{id}"), new("labo", "コミケラボ", $"https://example.com/labo/{id}"),
                new("pixiv", "pixiv", $"https://example.com/pixiv/users/{id}"), .. k % 4 == 0 ? [] : new ComikeBoardLink[] { new("x", "X", $"https://example.com/x/{id}") },
            ],
            Works = works,
            Menus = k % 7 == 0 ? [$"https://example.com/x/{id}/menu"] : [],
            Shots = k % 2 == 0 ? ["1-1"] : [],
            News = k % 3 != 0 ? ["1-1"] : [],
            Samples = k % 4 == 2 ? ["1-1", "2-1", "3-1"] : [],
        };
    }

    private ComikeBoardCircle WithMark(ComikeBoardCircle c)
    {
        var (mark, memo) = _marks.GetValueOrDefault(c.Id);
        if (_links.TryGetValue(c.Id, out var mine))
            c = c with { Menus = [.. c.Menus, .. mine.Posts], Links = [.. c.Links.Where(l => !mine.Links.ContainsKey(l.Site)), .. mine.Links.Select(l => new ComikeBoardLink(l.Key, l.Key == "x" ? "X" : "pixiv", l.Value))] };
        c = c with { Shots = With(c.Shots, c.Id, ComikeShotKind.Menu), News = With(c.News, c.Id, ComikeShotKind.New), Samples = With(c.Samples, c.Id, ComikeShotKind.Sample) };
        return c with { Mark = mark, Memo = memo, Buys = _buys.GetValueOrDefault(c.Id), Visited = _visited.TryGetValue(c.Id, out var at) ? at : null, Face = _faces.Contains(c.Id) ? $"{c.Id}-1" : null, Others = OthersOf(c), Creator = _creators.GetValueOrDefault(c.Id), CreatorKey = _creators.GetValueOrDefault(c.Id), Cut = _cuts.TryGetValue(c.Id, out var cut) ? Path.GetFileNameWithoutExtension(cut) : null };
    }

    /// <summary>3 つに 1 つのサークルは、次の日の同じ場所にもいる。</summary>
    private IReadOnlyList<ComikeBoardPlace> OthersOf(ComikeBoardCircle c) => c.Hall == "company" || c.Id % 3 != 0 ? []
        : [.. _circles.Where(o => o.Day == c.Day + 1 && o.Hall == c.Hall && o.Place == c.Place).Select(o => new ComikeBoardPlace(o.Id, o.Day, o.Place))];

    public string? FaceFile(long creatorId) => _faces.Contains(creatorId) ? _pictures[creatorId % _pictures.Length] : null;

    private static readonly string[] OtherBlocks = ["A", "B", "C", "D", "E", "F"];

    private List<ComikeBoardCircle> Of(string eventId) => eventId == Other ? _others : _circles;

    public IReadOnlyList<ComikeBoardEvent> Events() => [new(Event, Event, "2026/12/29〜31"), new(Other, "架空オンリー 3", "2027/2/14")];

    public string? VenueFile(string eventId, int number) => eventId == Event && number == 1 ? _pictures[0] : null;

    public string? ShotFile(string eventId, long circleId, ComikeShotKind kind, int number) => AddedFile(eventId, circleId, kind, number) ??
        (Of(eventId).FirstOrDefault(c => c.Id == circleId) is { } c && (kind switch { ComikeShotKind.New => c.News, ComikeShotKind.Sample => c.Samples, _ => c.Shots }).Any(s => s.StartsWith($"{number}-", StringComparison.Ordinal))
            ? _pictures[(circleId + (int)kind * 2 + number) % _pictures.Length] : null);

    private string? AddedFile(string eventId, long id, ComikeShotKind kind, int number)
    {
        if (Of(eventId).FirstOrDefault(c => c.Id == id) is not { } c) return null;
        var at = number - 1 - (kind switch { ComikeShotKind.New => c.News, ComikeShotKind.Sample => c.Samples, _ => c.Shots }).Count;
        lock (_lock) return at < 0 ? null : _added.Where(a => a.Id == id && a.Kind == kind).Select(a => a.File).ElementAtOrDefault(at);
    }

    public ComikeBoard Board(string eventId)
    {
        lock (_lock)
        {
            if (eventId == Other)
                return new(Other, [new(1, new(2027, 2, 14))], [new("all", "会場")], [.. _others.Where(c => _marks.ContainsKey(c.Id) || _creators.ContainsKey(c.Id)).Select(WithMark)], _others.Count, "v2", false) { Title = "架空オンリー 3" };
            return new(Event, [new(1, new(2026, 12, 29)), new(2, new(2026, 12, 30)), new(3, new(2026, 12, 31))], [.. HallList.Select(h => new ComikeBoardHall(h.Id, h.Name)), new("company", "企業ブース", false)],
                [.. _circles.Where(c => _marks.ContainsKey(c.Id) || _creators.ContainsKey(c.Id)).Select(WithMark)], _circles.Count, "v1", false) { HasGenres = true, Plan = new Dictionary<string, string>(_plan), Venue = [new("1-1", "https://example.com/venue", new(2026, 12, 28, 9, 0, 0, TimeSpan.FromHours(9)))] };
        }
    }

    public IReadOnlyList<ComikeBoardRow> Rows(string eventId) =>
        [.. Of(eventId).OrderBy(c => c.Day).Select(c => new ComikeBoardRow(c.Id, c.Day, c.Hall, c.Place, c.Name, c.Author, c.Genre, c.Adult, c.X, c.Originals))];

    public ComikeBoardCircle? Circle(string eventId, long circleId)
    {
        lock (_lock) return Of(eventId).FirstOrDefault(c => c.Id == circleId) is { } c ? WithMark(c) : null;
    }

    public string? CutFile(string eventId, long circleId) => _cuts.GetValueOrDefault(circleId);

    public async Task<string?> WorkImageAsync(string eventId, long circleId, string key, CancellationToken ct)
    {
        if (_circles.FirstOrDefault(c => c.Id == circleId)?.Works is not { } works || works.FirstOrDefault(w => w.Key == key) is not { } work) return null;
        if (!work.Saved)
        {
            Interlocked.Increment(ref Fetched);
            await Task.Delay(300, ct);
        }
        return _pictures[(circleId + key[0]) % _pictures.Length];
    }

    public ComikeBoardCircle? Save(string eventId, long circleId, ComikeChange change)
    {
        lock (_lock)
        {
            if (Of(eventId).All(c => c.Id != circleId)) return null;
            foreach (var url in (change.Links ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                Register(circleId, url);
            var had = _marks.TryGetValue(circleId, out var now);
            if (change.Mark is ComikeMark.None)
            {
                if ((now.Memo ?? "") == (change.SeenMemo ?? "") && (_buys.GetValueOrDefault(circleId) ?? "") == (change.SeenBuys ?? ""))
                {
                    _marks.Remove(circleId);
                    _buys.Remove(circleId);
                    _visited.Remove(circleId);
                }
            }
            else if (had || change.Mark is not null || !string.IsNullOrWhiteSpace(change.Memo) || !string.IsNullOrWhiteSpace(change.Buys) || change.Visited == true)
            {
                if (change.Buys is { } buys)
                {
                    _buys.Remove(circleId);
                    if (buys.Trim() is { Length: > 0 } text) _buys[circleId] = text;
                }
                if (change.Visited is { } visited)
                {
                    _visited.Remove(circleId);
                    if (visited) _visited[circleId] = change.VisitedAt ?? DateTimeOffset.UtcNow;
                }
                // 「追加で買った」は、もう印が付いていれば、その印を残す（本物の PC と同じ）
                _marks[circleId] = (change.Mark is { } mark && !(had && mark == ComikeMark.Extra) ? mark : had ? now.Mark : ComikeMark.Want, change.Memo is { } memo ? memo.Trim() is { Length: > 0 } m ? m : null : now.Memo);
            }
        }
        return Circle(eventId, circleId);
    }

    /// <summary>本物は PC（PhoneComike）が見分ける。ここでは、投稿・作品らしい URL と、そのほかに分けるだけ。</summary>
    private void Register(long id, string url)
    {
        var mine = _links.TryGetValue(id, out var had) ? had : _links[id] = ([], []);
        if (url.Contains("/status/", StringComparison.Ordinal) || url.Contains("/artworks/", StringComparison.Ordinal)) { if (!mine.Posts.Contains(url)) mine.Posts.Add(url); }
        else mine.Links[url.Contains("pixiv", StringComparison.Ordinal) ? "pixiv" : "x"] = url;
    }

    public ComikeBoardCircle? AddPicture(string eventId, long circleId, ComikeShotKind? kind, string key, byte[] image)
    {
        lock (_lock)
        {
            if (Of(eventId).All(c => c.Id != circleId)) return null;
            if (!image.AsSpan().StartsWith((byte[])[0xFF, 0xD8])) throw new InvalidDataException();
            if (_added.All(a => a.Key != key))
            {
                var file = Path.Combine(_dir, $"added-{_added.Count}.jpg");
                File.WriteAllBytes(file, image);
                _added.Add((key, circleId, kind, file));
                if (kind is null) _cuts[circleId] = file;
            }
            _marks.TryAdd(circleId, (ComikeMark.Want, null));
        }
        return Circle(eventId, circleId);
    }

    /// <summary>端末から入れた絵の番号と版（はじめからある絵のあとに続ける）。</summary>
    private IReadOnlyList<string> With(IReadOnlyList<string> shots, long id, ComikeShotKind kind) =>
        [.. shots, .. _added.Where(a => a.Id == id && a.Kind == kind).Select((a, i) => $"{shots.Count + i + 1}-added{Path.GetFileNameWithoutExtension(a.File)[6..]}")];

    public IReadOnlyDictionary<string, string>? SavePlan(string eventId, string key, string value)
    {
        if (key.Length == 0 || key.Contains(' ')) return null;
        lock (_lock)
        {
            _plan.Remove(key);
            if (value.Trim() is { Length: > 0 } text) _plan[key] = text;
            return new Dictionary<string, string>(_plan);
        }
    }

    // ---- 配置図 ----

    /// <summary>背中合わせの 2 列を 1 ブロックにして並べる。上の段は右から左へ番号が続き、いちばん上のブロックは壁ぎわ。</summary>
    public JsonObject? Map(string eventId, string hall)
    {
        var other = eventId == Other && hall == "all";
        (string Id, string Name, string Area, string[] Blocks) info = other ? ("all", "会場", "", OtherBlocks) : HallList.FirstOrDefault(h => h.Id == hall);
        if (info.Id is null) return null;
        const double desk = 28, wide = 26;
        var (desks, labels) = (new JsonArray(), new JsonArray());
        static JsonArray Row(params object[] v) => new([.. v.Select(x => x switch { string s => JsonValue.Create(s), double d => JsonValue.Create(d), int i => (JsonNode)JsonValue.Create(i), _ => (JsonNode)x })]);
        static JsonArray Box(double x, double y, double w, double h) => Row(Row(Row(x, y), Row(x + w, y), Row(x + w, y + h), Row(x, y + h)));
        for (var b = 0; b < info.Blocks.Length; b++)
        {
            var left = 160 + b * 190.0;
            for (var n = 1; n <= 48; n++)
            {
                var right = n > 24;
                var row = right ? 48 - n : n - 1;
                desks.Add((JsonNode)Row(left + (right ? desk : 0), 150 + row * (wide * 2) + (row >= 12 ? 120 : 0), desk, wide * 2, info.Blocks[b], n, 1, right ? 1 : 0, b == 0 ? 1 : 0, n is 23 or 24 ? "3" : ""));
            }
            labels.Add((JsonNode)Row(left + desk, 150 + 12 * wide * 2 + 60, 60.0, info.Blocks[b]));
        }
        double width = 160 + info.Blocks.Length * 190 + 60, height = 150 + 24 * wide * 2 + 120 + 120;
        return new JsonObject
        {
            ["view"] = Row(0.0, 0.0, width, height),
            ["desk"] = desk,
            ["area"] = other,
            ["desks"] = desks,
            ["labels"] = labels,
            ["buildings"] = new JsonArray(Box(20, 20, width - 40, 16), Box(20, 20, 16, height - 40), Box(width - 36, 20, 16, height - 40), Box(20, height - 36, width * 0.4, 16), Box(width * 0.6, height - 36, width * 0.4 - 20, 16)),
            ["structures"] = new JsonArray(Box(width * 0.45, 60, width * 0.1, 40)),
            ["lines"] = new JsonArray((JsonNode)Row(4.0, Row(Row(width * 0.42, height - 28), Row(width * 0.42, height - 90)))),
            ["toilets"] = new JsonArray((JsonNode)Row(80.0, height - 80)),
        };
    }
}
