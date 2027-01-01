using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Remote.Shelf;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Remote;

/// <summary>
/// PC のコミケモード（collect.db と collect\comike のファイル）を、スマホから見るサーバーに渡す（2026-12-16 ユーザー希望
/// 「MediaShelfGOでもコミケモードを使いたい」）。印とメモは PC のコミケモードと同じ表に書くので、PC で開き直せばそのまま出る。
/// サーバーは本体とは別のプロセスで、同じ collect.db を開く（WAL と 5 秒の待ち。書くのは 1 件ずつ）。
/// </summary>
/// <param name="dataFolder">MediaShelf のデータの場所（collect.db がある所）。</param>
internal sealed class PhoneComike(string dataFolder) : IComike, IDisposable
{
    /// <summary>すべてのサークル（約 3 万）は、使わなければ手放す（サーバーはずっと動いているため）。</summary>
    static readonly TimeSpan KeepCircles = TimeSpan.FromMinutes(5);

    readonly string _root = Path.Combine(CollectView.CollectFolder(dataFolder), "comike");
    readonly ViewSettingsStore _view = new(Path.Combine(dataFolder, "settings.json"));
    /// <summary>作品の絵を取りに行くのは、PC の画面と同じく一度に 4 枚まで。</summary>
    readonly SemaphoreSlim _fetch = new(4, 4);
    readonly Lock _storeLock = new(), _circlesLock = new(), _writeLock = new();
    /// <summary>端末から受け取った絵の名前（返事が届かずに、同じ絵がもう一度送られてくることがある）。</summary>
    readonly HashSet<string> _received = [];
    Store? _store;
    AllCircles? _all;
    Timer? _forget;

    /// <summary>「R18 を出さない」（サーバーの設定）。R-18 の作品の絵とリンクを渡さない。</summary>
    public Func<bool> HideR18 { get; set; } = () => false;

    sealed record AllCircles(string EventId, string Version, IReadOnlyList<ComikeCircle> Circles, IReadOnlyDictionary<long, ComikeCircle> ById)
    {
        /// <summary>同じ人のほかの場所（約 3 万サークルで 0.5 秒ほどかかるので、要るときに 1 度だけ作る）。</summary>
        public Lazy<ComikeSamePeople> People { get; } = new(() => new(Circles));
    }

    /// <summary>集めるのデータ。MediaPick から引き継ぐ前（collect.db を MediaShelf が持っていない）は null で、あとで引き継げば使えるようになる。</summary>
    Store? OpenStore()
    {
        lock (_storeLock)
            return _store ??= CollectTakeover.IsOwned(dataFolder) ? new Store(Path.Combine(dataFolder, CollectImport.FileName)) : null;
    }

    ComikeFiles Files(string eventId) => new(_root, eventId);

    static string? VersionOf(DateTime? at) => at?.ToUniversalTime().Ticks.ToString("x");

    public IReadOnlyList<ComikeBoardEvent> Events()
    {
        try
        {
            if (OpenStore() is not { } store)
                return [];
            // お気に入りがまだなくても、PC が一覧を取っていれば見られる
            var today = DateOnly.FromDateTime(DateTime.Today);
            var events = ComikeFiles.EventsIn(_root, today).Where(e => Files(e.Id).HasData).ToList();
            var picked = store.GetComikeEvents();
            events.AddRange(picked.Where(id => !events.Exists(e => e.Id.Equals(id, StringComparison.OrdinalIgnoreCase))).Select(id => Files(id).Info));
            var missing = store.CountComikeMissing();
            var sorted = ComikeFiles.Sorted(events, today);
            var first = ComikeFiles.First(sorted, today, e => picked.Contains(e.Id, StringComparer.OrdinalIgnoreCase), _ => true);
            return [.. sorted.Select(e => new ComikeBoardEvent(e.Id, e.Title, e.DateSpan) { Missing = missing.GetValueOrDefault(e.Id), IsFirst = e == first })];
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    AllCircles Load(string eventId)
    {
        var files = Files(eventId);
        var version = VersionOf(files.ChangedAt) ?? "";
        lock (_circlesLock)
        {
            _forget ??= new Timer(_ => { lock (_circlesLock) _all = null; });
            _forget.Change(KeepCircles, Timeout.InfiniteTimeSpan);
            if (_all is { } last && last.EventId == eventId && last.Version == version)
                return last;
            // 途中まで（ホールが欠けた）の一覧では、作者別の人や数が合わなくなるので、そろっているときだけ使う
            IReadOnlyList<ComikeCircle> circles = [];
            try { circles = version.Length > 0 ? files.LoadCircles() : []; }
            catch (Exception ex) when (ex is IOException or FormatException or JsonException or AggregateException) { } // 読めなければ、お気に入りだけを見せる
            var byId = new Dictionary<long, ComikeCircle>();
            foreach (var circle in circles)
                byId.TryAdd(circle.Id, circle);
            return _all = new(eventId, version, circles, byId);
        }
    }

    /// <summary>集めるの DB が使えなかったとき（本体が長く書いているなど）は、サーバーが「PC側でエラーが起きました」と返せる形にする。</summary>
    static T Guarded<T>(Func<T> read)
    {
        try { return read(); }
        catch (SqliteException ex) { throw new IOException($"即売会のデータを読み書きできません（{ex.Message}）", ex); }
    }

    public ComikeBoard Board(string eventId) => Guarded(() => ReadBoard(eventId));

    ComikeBoard ReadBoard(string eventId)
    {
        var info = Files(eventId).Info;
        var all = Load(eventId);
        var context = new Pictures(this, eventId);
        var (favorites, creators) = OpenStore() is { } store ? (store.GetComikeFavorites(eventId), store.GetCreators()) : ([], []);
        var known = new Dictionary<long, CreatorSummary>();
        foreach (var (creator, circle) in ComikeCreators.Attending(creators, all.Circles.Count > 0 ? all.Circles : favorites.Select(f => f.Circle), OpenStore()?.GetWrongEventLinks(eventId)))
            known.TryAdd(circle.Id, creator);
        var circles = favorites.Select(f => (Circle: all.ById.GetValueOrDefault(f.Circle.Id) ?? f.Circle, Favorite: (ComikeFavorite?)f)).ToList();
        var marked = favorites.Select(f => f.Circle.Id).ToHashSet();
        circles.AddRange(known.Keys.Where(id => !marked.Contains(id)).Select(id => all.ById.GetValueOrDefault(id)).OfType<ComikeCircle>().Select(c => (c, (ComikeFavorite?)null)));
        var view = _view.Load();
        return new(eventId, [.. Enumerable.Range(1, info.DayCount).Select(d => new ComikeBoardDay(d, d <= info.Days.Count ? info.Days[d - 1] : null))],
            [.. info.Halls.Select(h => new ComikeBoardHall(h.Key, h.Name, h.Key != Comike.Company.Key))],
            [.. circles.OrderBy(c => c.Circle, ComikeCircleOrder.Instance).Select(c => ToBoard(eventId, c.Circle, c.Favorite,
                SavedCreator(creators, c.Circle, c.Favorite) ?? known.GetValueOrDefault(c.Circle.Id), context))],
            all.Circles.Count, VersionOf(Files(eventId).ListChangedAt), view.BlurEnabled && view.BlurFrom <= AgeRating.R18) { Title = info.Title, Plan = OpenStore() is { } plans ? plans.GetComikePlan(eventId) : [], HasGenres = all.Circles.Any(c => c.Genre.Length > 0 || c.Originals.Count > 0),
            Venue = [.. Files(eventId).VenuePictures().Select(v => new ComikeBoardVenue($"{v.Number}-{File.GetLastWriteTimeUtc(v.Path).Ticks:x}", v.Url, v.At))] };
    }

    public IReadOnlyList<ComikeBoardRow> Rows(string eventId) =>
        [.. Load(eventId).Circles.Order(ComikeCircleOrder.Instance).Select(c => new ComikeBoardRow(c.Id, c.Day, c.Hall, c.Place, c.Name, c.Author, c.Genre, c.Adult, c.X, c.Originals))];

    /// <summary>今の一覧の中身。一覧にもうなければ、お気に入りに入れたときの中身。</summary>
    (ComikeCircle Circle, ComikeFavorite? Favorite)? Find(string eventId, long circleId)
    {
        var favorite = OpenStore()?.GetComikeFavorite(eventId, circleId);
        return (Load(eventId).ById.GetValueOrDefault(circleId) ?? favorite?.Circle) is { } circle ? (circle, favorite) : null;
    }

    public ComikeBoardCircle? Circle(string eventId, long circleId) => Guarded(() => ReadCircle(eventId, circleId));

    ComikeBoardCircle? ReadCircle(string eventId, long circleId)
    {
        if (Find(eventId, circleId) is not var (circle, favorite))
            return null;
        var creators = OpenStore()?.GetCreators() ?? [];
        return ToBoard(eventId, circle, favorite, SavedCreator(creators, circle, favorite)
            ?? ComikeCreators.Attending(creators, [circle], OpenStore()?.GetWrongEventLinks(eventId)).Select(a => a.Creator).FirstOrDefault(), new Pictures(this, eventId));
    }

    /// <summary>お気に入りと結び付けてある作者（前に誤って結び付いたものは除く。PC の画面と同じ）。</summary>
    static CreatorSummary? SavedCreator(IReadOnlyList<CreatorSummary> creators, ComikeCircle circle, ComikeFavorite? favorite) =>
        favorite?.CreatorId is { } id && creators.FirstOrDefault(c => c.Id == id) is { } linked && ComikeCreators.IsOwn(linked, circle) ? linked : null;

    ComikeBoardCircle ToBoard(string eventId, ComikeCircle c, ComikeFavorite? favorite, CreatorSummary? creator, Pictures pictures) =>
        new(c.Id, c.Day, c.Hall, c.Place, c.Name, c.Author, c.Genre)
        {
            Adult = c.Adult,
            X = c.X,
            Originals = c.Originals,
            Links = [.. ComikePage.SitesOf(eventId, c, creator).Select(s => new ComikeBoardLink(s.Kind, s.Label, s.Url))],
            Works = [.. WorksOf(c).Select(w => new ComikeBoardWork(w.Site, Comike.SiteName(w.Site), w.Url, w.Adult, pictures.HasWork(w)) { Shop = Comike.IsShop(w.Site) })],
            Menus = c.Menus,
            Shots = pictures.ShotsOf(ComikePictureKind.Menu, c.Id),
            News = Hidden(c) ? [] : pictures.ShotsOf(ComikePictureKind.New, c.Id),
            Samples = Hidden(c) ? [] : pictures.ShotsOf(ComikePictureKind.Sample, c.Id),
            Cut = pictures.CutVersion(c.Id),
            Mark = favorite is null ? ComikeMark.None : (ComikeMark)(int)favorite.Priority,
            Memo = favorite?.Memo,
            Buys = favorite?.Buys,
            Visited = favorite?.VisitedAt,
            Creator = creator?.Name,
            CreatorKey = creator is null ? null : AuthorFolders.Key(CreatorFolders.Name(creator.Name)),
            Face = creator is not null && pictures.FaceVersion(creator.Id) is { } version ? $"{creator.Id}-{version}" : null,
            Others = [.. Load(eventId).People.Value.OthersOf(c).Select(o => new ComikeBoardPlace(o.Id, o.Day, o.Place))],
        };

    /// <summary>中身の絵（新刊）を渡さないサークル（「R18 を出さない」のときの、R-18 のサークル）。</summary>
    bool Hidden(ComikeCircle circle) => circle.Adult && HideR18();

    IReadOnlyList<ComikeWork> WorksOf(ComikeCircle circle) => HideR18() ? [.. circle.Works.Where(w => !w.Adult)] : circle.Works;

    /// <summary>PC がもう持っている絵（カット・作品のサムネイル）。数百のサークルぶんを 1 つずつ確かめると遅いので、フォルダーごとに 1 回で調べる。</summary>
    sealed class Pictures
    {
        readonly Dictionary<string, string> cuts = new(StringComparer.OrdinalIgnoreCase), faces = new(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> thumbs = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<ComikePictureKind, ILookup<string, string>> shots = [];
        readonly ThumbnailCache cache;

        public Pictures(PhoneComike owner, string eventId)
        {
            var files = owner.Files(eventId);
            cache = new(files.ThumbFolder);
            if (Directory.Exists(files.CutFolder))
                foreach (var file in new DirectoryInfo(files.CutFolder).EnumerateFiles("*.png"))
                    cuts[Path.GetFileNameWithoutExtension(file.Name)] = $"{file.LastWriteTimeUtc.Ticks:x}-{file.Length:x}";
            // 名前は「サークルの番号-何枚目.jpg」。前に「サンプル」として入れた絵は置き場所が別で、番号が新刊と重なるので、分けて渡す（スマホの画面で、新刊に続ける）
            foreach (var kind in (ComikePictureKind[])[ComikePictureKind.Menu, ComikePictureKind.New, ComikePictureKind.Sample])
                shots[kind] = (Directory.Exists(files.FolderOf(kind)) ? new DirectoryInfo(files.FolderOf(kind)).EnumerateFiles("*-*.jpg") : [])
                    .Select(f => (Parts: Path.GetFileNameWithoutExtension(f.Name).Split('-'), Version: $"{f.LastWriteTimeUtc.Ticks:x}"))
                    .Where(f => f.Parts.Length == 2 && int.TryParse(f.Parts[1], out _)).OrderBy(f => int.Parse(f.Parts[1], System.Globalization.CultureInfo.InvariantCulture))
                    .ToLookup(f => f.Parts[0], f => $"{f.Parts[1]}-{f.Version}");
            if (Directory.Exists(files.ThumbFolder))
                foreach (var file in new DirectoryInfo(files.ThumbFolder).EnumerateFiles("*.img"))
                    thumbs.Add(file.Name);
            if (Directory.Exists(owner.FaceFolder))
                foreach (var file in new DirectoryInfo(owner.FaceFolder).EnumerateFiles("*.img"))
                    faces[Path.GetFileNameWithoutExtension(file.Name)] = $"{file.LastWriteTimeUtc.Ticks:x}";
        }

        public string? FaceVersion(long creatorId) => faces.GetValueOrDefault(creatorId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public string? CutVersion(long circleId) => cuts.GetValueOrDefault(circleId.ToString(System.Globalization.CultureInfo.InvariantCulture));

        public IReadOnlyList<string> ShotsOf(ComikePictureKind kind, long circleId) => [.. shots[kind][circleId.ToString(System.Globalization.CultureInfo.InvariantCulture)]];

        public bool HasWork(ComikeWork work) => thumbs.Contains(Path.GetFileName(cache.PathFor(work.Site, ComikeThumbnails.IdOf(work))));
    }

    /// <summary>作者のアイコン（作者別の画面と同じもの）。</summary>
    string FaceFolder => Path.Combine(CollectView.CollectFolder(dataFolder), CollectImport.AvatarFolder);

    public string? FaceFile(long creatorId) => Path.Combine(FaceFolder, $"{creatorId}.img") is var path && File.Exists(path) ? path : null;

    public string? CutFile(string eventId, long circleId) => Files(eventId) is var files && files.HasCut(circleId) ? files.CutPath(circleId) : null;

    public string? ShotFile(string eventId, long circleId, ComikeShotKind shot, int number)
    {
        var kind = KindOf(shot);
        if (kind != ComikePictureKind.Menu && HideR18() && Guarded(() => Find(eventId, circleId)) is not { Circle.Adult: false })
            return null;
        return Files(eventId).PictureAt(kind, circleId, number);
    }

    public string? VenueFile(string eventId, int number) => Files(eventId).VenuePicture(number);

    /// <summary>作品の絵。PC のコミケモードと同じ置き場所・同じ取り方（端末で見えているものだけ、そのページを Referer にして 1 枚）。</summary>
    public async Task<string?> WorkImageAsync(string eventId, long circleId, string key, CancellationToken ct)
    {
        if (Guarded(() => Find(eventId, circleId)) is not var (circle, _) || WorksOf(circle).FirstOrDefault(w => ComikeBoardWork.KeyOf(w.Url) == key) is not { } work)
            return null;
        var cache = new ThumbnailCache(Files(eventId).ThumbFolder);
        if (cache.PathFor(work.Site, ComikeThumbnails.IdOf(work)) is var path && File.Exists(path))
            return path;
        await _fetch.WaitAsync(ct);
        try { return await cache.FetchAsync(work.Site, ComikeThumbnails.IdOf(work), work.Thumbnail, ComikeThumbnails.RefererOf(work)); }
        finally { _fetch.Release(); }
    }

    public IReadOnlyDictionary<string, string>? SavePlan(string eventId, string key, string value) => Guarded(() =>
    {
        if (OpenStore() is not { } store || !ComikePlan.IsValid(key, value.Trim()))
            return null;
        store.SetComikePlan(eventId, key, value);
        return (IReadOnlyDictionary<string, string>)store.GetComikePlan(eventId);
    });

    public JsonObject? Map(string eventId, string hall)
    {
        var files = Files(eventId);
        if (files.Info.Halls.All(h => h.Key != hall))
            return null;
        try { return (files.Info.IsComike ? files.LoadMap(hall) : EventMap.Of(Load(eventId).Circles)) is { } map ? MapJson(map) : null; }
        catch (Exception ex) when (ex is IOException or FormatException) { return null; }
    }

    internal static JsonObject MapJson(ComikeMap map)
    {
        static JsonArray Row(params object[] values) => new([.. values.Select(v => v switch
        {
            double d => JsonValue.Create(Math.Round(d, 2)),
            int i => JsonValue.Create(i),
            bool b => JsonValue.Create(b ? 1 : 0),
            string s => JsonValue.Create(s),
            _ => (JsonNode?)v,
        })]);
        static JsonArray Points(IEnumerable<MapPoint> points) => new([.. points.Select(p => Row(p.X, p.Y))]);
        static JsonArray Shapes(IReadOnlyList<IReadOnlyList<IReadOnlyList<MapPoint>>> shapes) => new([.. shapes.Select(rings => new JsonArray([.. rings.Select(Points)]))]);
        return new()
        {
            ["view"] = Row(map.View.X, map.View.Y, map.View.Width, map.View.Height),
            ["desk"] = map.DeskSize,
            ["area"] = map.HasArea,
            ["desks"] = new JsonArray([.. map.Desks.Select(d => Row(d.Rect.X, d.Rect.Y, d.Rect.Width, d.Rect.Height, d.Block, d.Number, d.Stacked, d.Reversed, d.Wall, d.OffDays))]),
            ["labels"] = new JsonArray([.. map.Labels.Select(l => Row(l.Center.X, l.Center.Y, l.Size, l.Text))]),
            ["buildings"] = Shapes(map.Buildings),
            ["structures"] = Shapes(map.Structures),
            ["lines"] = new JsonArray([.. map.Lines.Select(l => Row(l.Width, Points(l.Points)))]),
            ["toilets"] = new JsonArray([.. map.Toilets.Select(t => Row(t.Center.X, t.Center.Y))]),
            ["meter"] = map.Meter,
            ["pictures"] = new JsonArray([.. map.Pictures.Select(p => new JsonArray((int)p.Tone, new JsonArray([.. p.Rings.Select(Points)])))]),
        };
    }

    public ComikeBoardCircle? Save(string eventId, long circleId, ComikeChange change) => Guarded(() => Write(eventId, circleId, change));

    ComikeBoardCircle? Write(string eventId, long circleId, ComikeChange change)
    {
        if (OpenStore() is not { } store || Find(eventId, circleId) is not var (circle, favorite))
            return null;
        if (change.Links is { } links)
            circle = Register(store, eventId, circle, links);
        if (change.Mark is ComikeMark.None)
        {
            // 端末が見ていないメモ・買えたかの記録が PC にあれば、外さない（外すと一緒に消えるため）
            if (favorite is not null && Same(favorite.Memo, change.SeenMemo) && Same(favorite.Buys, change.SeenBuys))
            {
                store.DeleteComikeFavorite(eventId, circleId);
                Decline(store, eventId, circle, true);
            }
        }
        else
        {
            // 端末で書いている間に PC でお気に入りから外していたら、メモ・買えたかの記録・回った印をなくさないよう ○ で入れ直す
            var writes = !string.IsNullOrWhiteSpace(change.Memo) || !string.IsNullOrWhiteSpace(change.Buys) || change.Visited == true;
            // 「追加で買った」（＋）は、お気に入りでなかったものに付ける。その間に PC で ◎ などを付けていたら、そのまま
            ComikeMark? mark = change.Mark is ComikeMark.Extra && favorite is not null ? null : change.Mark ?? (favorite is null && writes ? ComikeMark.Want : null);
            if (mark is { } m)
            {
                store.SaveComikeFavorites(eventId, [(circle, (ComikePriority)(int)m)]);
                if (favorite is null)
                    Decline(store, eventId, circle, false);
                if (favorite is null && ComikeCreators.Attending(store.GetCreators(), [circle], store.GetWrongEventLinks(eventId)) is [var (creator, _), ..])
                    store.SetComikeCreator(eventId, circleId, creator.Id);
            }
            // 端末が見ていた文も届いていれば、その間に PC で書いた分と行ごとに合わせる（前の版の Go は送らない）
            if (change.Memo is { } memo)
            {
                if (favorite is null || change.SeenMemo is null)
                    store.SetComikeMemo(eventId, circleId, memo.Trim());
                else
                    store.EditComikeMemo(eventId, circleId, change.SeenMemo, memo);
            }
            if (change.Buys is { } buys)
            {
                if (favorite is null || change.SeenBuys is null)
                    store.SetComikeBuys(eventId, circleId, buys.Trim());
                else
                    store.EditComikeBuys(eventId, circleId, change.SeenBuys, buys);
            }
            if (change.Visited is { } visited)
                store.SetComikeVisited(eventId, circleId, visited, change.VisitedAt);
        }
        return ReadCircle(eventId, circleId);

        static bool Same(string? saved, string? seen) => Lines(saved) == Lines(seen);
        static string Lines(string? text) => (text ?? "").Trim().ReplaceLineEndings("\n");
    }

    /// <summary>自分で外した場所を覚える（PC の「ほかの日の場所を足す」で、また勧めないように。入れ直したら忘れる）。</summary>
    void Decline(Store store, string eventId, ComikeCircle circle, bool declined)
    {
        var list = ComikePlan.IdsOf(store.GetComikePlan(eventId).GetValueOrDefault(ComikePlan.Declined));
        if (declined ? Load(eventId).People.Value.OthersOf(circle).Any(c => c.Day != circle.Day) && list.Add(circle.Id) : list.Remove(circle.Id))
            store.SetComikePlan(eventId, ComikePlan.Declined, string.Join(' ', list));
    }

    /// <summary>X・pixiv を登録する（PC の「登録」と同じ所に入る）。アカウントはそのサークルのものにし、投稿と作品は、PC で開くのを待つ。</summary>
    ComikeCircle Register(Store store, string eventId, ComikeCircle circle, string links)
    {
        var (files, accounts, posts) = (Files(eventId), ComikeAccounts.Find(links), PostLink.Find(links));
        if (accounts is null && posts.Count == 0)
            return circle;
        lock (_writeLock)
        {
            if (accounts is not null)
                files.SetAccounts(circle.Id, accounts);
            if (posts.Count > 0)
                files.AddPosts(circle.Id, posts);
            var next = files.WithMine(circle);
            store.UpdateComikeCircles(eventId, [next]); // お気に入りなら、覚えてある中身も
            return next;
        }
    }

    public ComikeBoardCircle? AddPicture(string eventId, long circleId, ComikeShotKind? shot, string key, byte[] image) => Guarded(() =>
    {
        if (OpenStore() is not { } store || Find(eventId, circleId) is not var (_, favorite))
            return null;
        var picture = ComikeCuts.Decode(image) ?? throw new InvalidDataException();
        lock (_writeLock)
            if (_received.Add(key))
                try { ComikeCuts.SavePicture(Files(eventId), shot is { } kind ? KindOf(kind) : ComikePictureKind.Cut, circleId, picture); }
                catch
                {
                    _received.Remove(key);
                    throw;
                }
        return favorite is null ? Write(eventId, circleId, new(ComikeMark.Want, null, null)) : ReadCircle(eventId, circleId);
    });

    static ComikePictureKind KindOf(ComikeShotKind shot) => shot switch { ComikeShotKind.New => ComikePictureKind.New, ComikeShotKind.Sample => ComikePictureKind.Sample, _ => ComikePictureKind.Menu };

    public void Dispose()
    {
        _forget?.Dispose();
        _fetch.Dispose();
    }
}
