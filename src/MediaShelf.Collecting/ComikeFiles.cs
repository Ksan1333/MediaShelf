using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.Collecting;

/// <summary>サークルの絵の種類（一覧に並べる順）。</summary>
public enum ComikePictureKind
{
    Cut, Menu, New,
    /// <summary>
    /// 前に「サンプル」として分けて入れた絵の置き場所（samples）。見せるときは <see cref="New"/> に続ける（2026-12-31 ユーザー希望「新刊とサンプルは一緒にして」）。
    /// 絵を動かすと、スマホに保存した絵の道が変わって全部を保存し直すことになるので、そのまま置いておく。ここへ足すのは、前の版のスマホから届いた分だけ。
    /// </summary>
    Sample,
}

/// <summary>
/// 即売会 1 回分のデータの置き場所（…\collect\comike\C109）。コミケは、ホールごとの配置図とサークルの一覧（JSON。2026-12-15 に取ったもの）と、保存したサークルカット。
/// ほかの催しは event.json（名前・日付・会場・一覧のページ）と、読んだサークルの一覧（data\circles.json）。
/// コミケの一覧と配置図を配っていた所（非公式の「コミケラボ」）はなくなったので、新しくは取らない。取ってあるものを消さない。
/// </summary>
public sealed partial class ComikeFiles(string root, string eventId)
{
    public string EventId { get; } = eventId;

    public string Folder { get; } = Path.Combine(root, eventId);

    public string CutFolder => Path.Combine(Folder, "cuts");

    /// <summary>保存したサークルカット（PNG）の場所。</summary>
    public string CutPath(long circleId) => Path.Combine(CutFolder, $"{circleId}.png");

    public bool HasCut(long circleId) => File.Exists(CutPath(circleId));

    // ───────────── お品書き・新刊（1 サークルに何枚でも。番号-1.jpg） ─────────────

    public static string NameOf(ComikePictureKind kind) => kind switch { ComikePictureKind.Cut => "カット", ComikePictureKind.Menu => "お品書き", _ => "新刊" };

    public string FolderOf(ComikePictureKind kind) => kind switch
    {
        ComikePictureKind.Cut => CutFolder, ComikePictureKind.Menu => Path.Combine(Folder, "menus"), ComikePictureKind.New => Path.Combine(Folder, "new"), _ => Path.Combine(Folder, "samples"),
    };

    /// <summary>そのサークルの絵（入れた順。カットは 1 枚まで）。新刊には、前に「サンプル」として入れた絵も続ける。</summary>
    public IReadOnlyList<string> PicturesOf(ComikePictureKind kind, long circleId) => kind switch
    {
        ComikePictureKind.Cut => HasCut(circleId) ? [CutPath(circleId)] : [],
        ComikePictureKind.New => [.. PicturesAt(kind, circleId), .. PicturesAt(ComikePictureKind.Sample, circleId)],
        _ => PicturesAt(kind, circleId),
    };

    /// <summary>その置き場所の絵（番号の順）。</summary>
    IReadOnlyList<string> PicturesAt(ComikePictureKind kind, long circleId)
    {
        var folder = FolderOf(kind);
        return !Directory.Exists(folder) ? []
            : [.. Directory.EnumerateFiles(folder, $"{circleId}-*.jpg").Select(p => (Path: p, Number: NumberOf(p))).Where(m => m.Number > 0).OrderBy(m => m.Number).Select(m => m.Path)];
    }

    /// <summary>その置き場所の、その番号の絵（なければ null）。</summary>
    public string? PictureAt(ComikePictureKind kind, long circleId, int number) => Path.Combine(FolderOf(kind), $"{circleId}-{number}.jpg") is var path && File.Exists(path) ? path : null;

    /// <summary>次に入れる絵の場所。消した絵の番号も使わない（ごみ箱から戻す場所と、元の投稿の記録をふさがないため）。</summary>
    public string NextPicturePath(ComikePictureKind kind, long circleId)
    {
        if (kind == ComikePictureKind.Cut)
            return CutPath(circleId);
        var start = KeyOf(Path.Combine(FolderOf(kind), $"{circleId}-"));
        var used = PicturesAt(kind, circleId).Concat(ReadSources().Keys.Where(k => k.StartsWith(start, StringComparison.Ordinal)));
        return Path.Combine(FolderOf(kind), $"{circleId}-{used.Select(NumberOf).DefaultIfEmpty(0).Max() + 1}.jpg");
    }

    /// <summary>消した絵の番号を、次の絵に使わせない（投稿から入れた絵は、その記録が残っているので要らない）。</summary>
    public void KeepNumber(string path)
    {
        if (!ReadSources().ContainsKey(KeyOf(path)))
            SetSource(path, "");
    }

    static int NumberOf(string path) => int.TryParse(Path.GetFileNameWithoutExtension(path).Split('-')[^1], out var n) ? n : 0;

    /// <summary>この回の、サークルごと・種類ごとの枚数（サークルごとに調べると遅いので、フォルダーごとに 1 回）。</summary>
    public Dictionary<(ComikePictureKind Kind, long CircleId), int> CountPictures()
    {
        var counts = new Dictionary<(ComikePictureKind, long), int>();
        foreach (var kind in Enum.GetValues<ComikePictureKind>())
            if (Directory.Exists(FolderOf(kind)))
                foreach (var file in Directory.EnumerateFiles(FolderOf(kind), kind == ComikePictureKind.Cut ? "*.png" : "*-*.jpg"))
                    if (long.TryParse(Path.GetFileNameWithoutExtension(file).Split('-')[0], out var id))
                    {
                        var key = (kind == ComikePictureKind.Sample ? ComikePictureKind.New : kind, id);
                        counts[key] = counts.GetValueOrDefault(key) + 1;
                    }
        return counts;
    }

    // ───────────── 絵の元の投稿（pictures.json。「menus/番号-1.jpg」→ URL） ─────────────

    string SourcesPath => Path.Combine(Folder, "pictures.json");

    /// <summary><see cref="ReadSources"/> の、その絵の名前。</summary>
    public string KeyOf(string path) => Path.GetRelativePath(Folder, path).Replace('\\', '/');

    /// <summary>絵ごとの元の投稿（読めなければ空）。</summary>
    public Dictionary<string, string> ReadSources()
    {
        try { return File.Exists(SourcesPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SourcesPath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    public string? SourceOf(string path) => ReadSources().GetValueOrDefault(KeyOf(path)) is { Length: > 0 } url ? url : null;

    /// <summary>その絵の元の投稿を書く（null なら消す）。</summary>
    public void SetSource(string path, string? url)
    {
        var sources = ReadSources();
        if (url is null ? !sources.Remove(KeyOf(path)) : sources.GetValueOrDefault(KeyOf(path)) == url)
            return;
        if (url is not null)
            sources[KeyOf(path)] = url;
        Directory.CreateDirectory(Folder);
        Replace(SourcesPath, JsonSerializer.Serialize(sources, Json));
    }

    /// <summary>その投稿から入れた絵が、今もあるか（消した絵の記録は、元に戻したときのために残っている）。</summary>
    public bool HasSource(string key) => ReadSources().Any(s => PostLink.KeyOf(s.Value) == key && File.Exists(Path.Combine(Folder, s.Key)));

    /// <summary>絵を別の種類に移し、新しい場所を返す（カットは形が違うので、ここでは扱わない）。</summary>
    public string MovePicture(string path, ComikePictureKind to, long circleId)
    {
        var (source, next) = (SourceOf(path), NextPicturePath(to, circleId));
        Directory.CreateDirectory(FolderOf(to));
        File.Move(path, next);
        SetSource(path, null);
        SetSource(next, source);
        return next;
    }

    // ───────────── 自分で入れた X・pixiv（accounts.json。サークルの番号 → 名前と番号） ─────────────

    string AccountsPath => Path.Combine(Folder, "accounts.json");

    /// <summary>サークルごとの、自分で入れた X・pixiv（読めなければ空）。</summary>
    public Dictionary<long, ComikeAccounts> ReadAccounts()
    {
        try { return File.Exists(AccountsPath) ? JsonSerializer.Deserialize<Dictionary<long, ComikeAccounts>>(File.ReadAllText(AccountsPath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>サークルの X・pixiv を入れる（前に入れたもう片方は残す。null なら、どちらも外して一覧のものに戻す）。</summary>
    public void SetAccounts(long circleId, ComikeAccounts? accounts)
    {
        var all = ReadAccounts();
        if (accounts is null)
            all.Remove(circleId);
        else
            all[circleId] = all.GetValueOrDefault(circleId) is { } old ? new(accounts.X ?? old.X, accounts.Pixiv ?? old.Pixiv) : accounts;
        Directory.CreateDirectory(Folder);
        Replace(AccountsPath, JsonSerializer.Serialize(all, Json)); // 空になっても残す（ChangedAt で、外したことが分かるように）
    }

    // ───────────── スマホで登録した投稿（posts.json。サークルの番号 → 投稿の URL → PC で開くのを待っているか） ─────────────

    string PostsPath => Path.Combine(Folder, "posts.json");

    /// <summary>
    /// サークルごとの、スマホで登録した投稿・作品（2026-12-29 ユーザー希望「スマホでも登録できるようにしたい」）。true は、まだ PC で開いていないもの。
    /// X は自動の読み取りを断っているので、絵は、利用者が PC で開いたときに入れる。
    /// </summary>
    public Dictionary<long, Dictionary<string, bool>> ReadPosts()
    {
        try { return File.Exists(PostsPath) ? JsonSerializer.Deserialize<Dictionary<long, Dictionary<string, bool>>>(File.ReadAllText(PostsPath), Json) ?? [] : []; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>投稿を足す（もうあるものと、絵を入れてあるものは、待ちにしない）。</summary>
    public void AddPosts(long circleId, IEnumerable<PostLink> posts)
    {
        var all = ReadPosts();
        var mine = all.GetValueOrDefault(circleId) ?? [];
        var known = mine.Keys.Select(PostLink.KeyOf).ToHashSet();
        foreach (var post in posts.Where(p => known.Add(p.Key)))
            mine[post.Url] = !HasSource(post.Key);
        all[circleId] = mine;
        Directory.CreateDirectory(Folder);
        Replace(PostsPath, JsonSerializer.Serialize(all, Json));
    }

    /// <summary>サークルに登録した投稿を、リンクごと外す。</summary>
    public void RemovePosts(long circleId)
    {
        var all = ReadPosts();
        if (all.Remove(circleId))
            Replace(PostsPath, JsonSerializer.Serialize(all, Json));
    }

    /// <summary>PC で開いた投稿を、待ちから外す（リンクは残す）。</summary>
    public void PostOpened(string key)
    {
        var all = ReadPosts();
        var opened = all.Values.SelectMany(mine => mine.Where(p => p.Value && PostLink.KeyOf(p.Key) == key).Select(p => (mine, p.Key)).ToList()).ToList();
        if (opened.Count == 0)
            return;
        foreach (var (mine, url) in opened)
            mine[url] = false;
        Replace(PostsPath, JsonSerializer.Serialize(all, Json));
    }

    /// <summary>作品のサムネイルの置き場所。</summary>
    public string ThumbFolder => Path.Combine(Folder, "thumbs");

    string FileOf(string name) => Path.Combine(Folder, "data", name);

    const string ListFile = "circles.json";

    string InfoPath => Path.Combine(Folder, "event.json");

    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    ComikeEvent? info;

    public bool HasInfo => File.Exists(InfoPath);

    /// <summary>この回の名前・日付・会場など。</summary>
    public ComikeEvent Info => info ??= ReadInfo() ?? Comike.Event(EventId);

    ComikeEvent? ReadInfo()
    {
        try { return HasInfo && JsonSerializer.Deserialize<ComikeEvent>(File.ReadAllText(InfoPath), Json) is { Days: not null } read ? read with { Id = EventId } : null; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>この回の日付かホールが、読んだあとに（裏で調べて）変わったか。</summary>
    public bool IsInfoOld => ReadInfo() is { } now && (now.HallKeys != Info.HallKeys || !now.Days.SequenceEqual(Info.Days));

    public void SaveInfo(ComikeEvent value)
    {
        if (HasInfo && Info with { Days = value.Days } == value && Info.Days.SequenceEqual(value.Days)) return;
        Directory.CreateDirectory(Folder);
        Replace(InfoPath, JsonSerializer.Serialize(value, Json));
        info = value;
    }

    /// <summary>コミケ以外の催しの一覧を置き換える。</summary>
    public void SaveCircles(ComikeEvent value, IReadOnlyList<ComikeCircle> circles)
    {
        Directory.CreateDirectory(Path.Combine(Folder, "data"));
        Replace(FileOf(ListFile), JsonSerializer.Serialize(circles, Json));
        SaveInfo(value);
    }

    static void Replace(string path, string text)
    {
        File.WriteAllText(path + ".new", text);
        File.Move(path + ".new", path, overwrite: true);
    }

    /// <summary>この PC にある催し（これから開かれるものを近い順に、そのあとに終わったものを新しい順に）。</summary>
    public static IReadOnlyList<ComikeEvent> EventsIn(string root, DateOnly today)
    {
        if (!Directory.Exists(root)) return [];
        var events = new DirectoryInfo(root).EnumerateDirectories().Select(d => new ComikeFiles(root, d.Name)).Where(f => f.HasInfo || Comike.IsComike(f.EventId) && f.HasData).Select(f => f.Info).ToList();
        return Sorted(events, today);
    }

    public static IReadOnlyList<ComikeEvent> Sorted(IEnumerable<ComikeEvent> events, DateOnly today)
    {
        var list = events.ToList();
        return [.. list.Where(e => !e.IsOver(today)).OrderBy(e => e.Days.Count > 0 ? e.Days[0] : DateOnly.MaxValue).ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase),
            .. list.Where(e => e.IsOver(today)).OrderByDescending(e => e.Days[^1]).ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>お気に入りのある回を、終わったあともはじめに見せる日数（振り返りと、委託を探すため）。</summary>
    const int ReviewDays = 14;

    /// <summary>
    /// はじめに見せる回：これから開かれるお気に入りのある回 → 終わって 2 週間までのお気に入りのある回 → これから開かれる一覧のある回 → いちばん最近の回。
    /// 近いイベントが自動で増えても、終わったばかりの回の振り返りを隠さない（2026-12-31）。
    /// </summary>
    /// <param name="sorted"><see cref="Sorted"/> の順。</param>
    public static ComikeEvent? First(IReadOnlyList<ComikeEvent> sorted, DateOnly today, Func<ComikeEvent, bool> hasFavorites, Func<ComikeEvent, bool> hasData) =>
        sorted.FirstOrDefault(e => !e.IsOver(today) && hasFavorites(e))
        ?? sorted.FirstOrDefault(e => e.IsOver(today) && e.Days[^1].AddDays(ReviewDays) >= today && hasFavorites(e))
        ?? sorted.FirstOrDefault(e => hasFavorites(e) || hasData(e));

    /// <summary>サークルの一覧があるか。コミケは、コミケラボの一覧と配置図がそろっているか（C109 まで）、自分で入れたサークルか公式の地図があるか。</summary>
    public bool HasData => Comike.IsComike(EventId) ? HasWholeList || HasOwn : File.Exists(FileOf(ListFile));

    /// <summary>一覧を取った日時（まだなら null）。</summary>
    public DateTime? FetchedAt => !HasData ? null : DataPaths.Select(File.GetLastWriteTime).DefaultIfEmpty().Max() is var at && HasWholeList && !HasOwnCircles
        ? Comike.DataFiles(Info).Min(f => File.GetLastWriteTime(FileOf(f))) : at;

    /// <summary>一覧の中身が変わった日時（自分で入れた X・pixiv・投稿も。コミケは企業ブースのページを読み直したときも）。</summary>
    public DateTime? ChangedAt => Latest(CompaniesPath, AccountsPath, PostsPath);

    /// <summary>
    /// 取ってきた一覧が変わった日時（自分で入れたものは数えない）。スマホは、これが変わると全部のサークルと配置図を保存し直すので、
    /// 1 つ登録しただけで変えると、会場で開けなくなる。
    /// </summary>
    public DateTime? ListChangedAt => Latest(CompaniesPath, FileOf(ListFile));

    DateTime? Latest(params string?[] others) => FetchedAt is { } at ? others.Where(File.Exists).Select(p => File.GetLastWriteTime(p!)).Append(at).Max() : null;

    /// <summary>お役立ち情報（comike の隣の event-guide）の、この回の企業ブースのページ。</summary>
    string? CompaniesPath => Comike.IsComike(EventId) ? Guide.PagePath(ComikeCompanies.Slug(EventId)) : null;

    EventGuideFiles Guide => new(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(root)) ?? root, "event-guide"));

    /// <summary>使うホールが決まっている回か（C109 と、一度取った回）。ほかの回は event.json にある。</summary>
    bool KnowsHalls => EventId.Equals("C109", StringComparison.OrdinalIgnoreCase) || Info.HallKeys is { Length: > 0 };

    /// <summary>ホールの配置図（まだ取っていなければ null）。コミケ以外と、公式の地図のないブロックのまとまりは、場所の番号から描く。</summary>
    public ComikeMap? LoadMap(string hall) => !Comike.IsComike(EventId) ? hall == ComikeEvent.Whole.Key ? EventMap.Of(LoadCircles()) : null
        : HasMap(hall) ? ComikeMap.Parse(File.ReadAllText(FileOf(Comike.MapFile(hall))))
        : HasWholeList ? null : EventMap.Of(LoadCircles().Where(c => c.Hall == hall));

    /// <summary>その回のすべてのサークル（コミケは約 3 万。まだ取っていないホール・日は飛ばす）。自分で入れた X・pixiv・投稿を重ねてある。</summary>
    public IReadOnlyList<ComikeCircle> LoadCircles()
    {
        var (list, accounts, posts) = (ReadCircles(), ReadAccounts(), ReadPosts());
        return accounts.Count + posts.Count == 0 ? list : [.. list.Select(c => WithMine(c, accounts.GetValueOrDefault(c.Id), posts.GetValueOrDefault(c.Id)))];
    }

    /// <summary>自分で入れた X・pixiv・投稿を、サークルに重ねる。</summary>
    public ComikeCircle WithMine(ComikeCircle circle) => WithMine(circle, ReadAccounts().GetValueOrDefault(circle.Id), ReadPosts().GetValueOrDefault(circle.Id));

    static ComikeCircle WithMine(ComikeCircle circle, ComikeAccounts? accounts, Dictionary<string, bool>? posts)
    {
        circle = accounts?.On(circle) ?? circle;
        return posts is null ? circle : circle with { Menus = [.. circle.Menus.Concat(posts.Keys).DistinctBy(u => PostLink.KeyOf(u) ?? u)] };
    }

    IReadOnlyList<ComikeCircle> ReadCircles()
    {
        if (!Comike.IsComike(EventId))
            return HasData ? [.. (JsonSerializer.Deserialize<List<ComikeCircle>>(File.ReadAllText(FileOf(ListFile)), Json) ?? []).Order(ComikeCircleOrder.Instance)] : [];
        var sources = (from day in Enumerable.Range(1, Info.DayCount) from hall in Info.ListedHalls select (Hall: hall.Key, Day: day)).ToList();
        return [.. sources.AsParallel().AsOrdered()
            .Select(s => FileOf(Comike.CirclesFile(s.Hall, s.Day)) is var path && File.Exists(path) ? Comike.ParseCircles(File.ReadAllText(path), s.Hall, s.Day) : [])
            .SelectMany(list => list)
            .ToList()
            .Concat(OwnCircles())
            .Concat(HasData && Guide.LoadPage(ComikeCompanies.Slug(EventId)) is { } page ? ComikeCompanies.Read(page, Info.DayCount) : [])
            .Order(ComikeCircleOrder.Instance)];
    }
}
