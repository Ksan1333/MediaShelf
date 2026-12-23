using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MediaShelf.Collecting;

/// <summary>
/// 即売会 1 回分のデータの置き場所（…\collect\comike\C109）。コミケはコミケラボの配置図とサークルの一覧（JSON）と、保存したサークルカット。
/// ほかの催しは event.json（名前・日付・会場・一覧のページ）と、読んだサークルの一覧（data\circles.json）。
/// コミケラボの URL には回の番号がなく、次の回で中身が変わるので、取ったものをここに残して使う。
/// </summary>
public sealed class ComikeFiles(string root, string eventId, HttpMessageHandler? handler = null)
{
    /// <summary>続けて取りに行くときの間（小さなサイトなので、詰めて取りに行かない）。</summary>
    static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);

    public string EventId { get; } = eventId;

    public string Folder { get; } = Path.Combine(root, eventId);

    public string CutFolder => Path.Combine(Folder, "cuts");

    /// <summary>保存したサークルカット（PNG）の場所。</summary>
    public string CutPath(long circleId) => Path.Combine(CutFolder, $"{circleId}.png");

    public bool HasCut(long circleId) => File.Exists(CutPath(circleId));

    /// <summary>お品書きの画像の置き場所（1 サークルに何枚でも。番号-1.jpg）。</summary>
    public string MenuFolder => Path.Combine(Folder, "menus");

    /// <summary>そのサークルのお品書き（入れた順）。</summary>
    public IReadOnlyList<string> MenusOf(long circleId) => !Directory.Exists(MenuFolder) ? []
        : [.. Directory.EnumerateFiles(MenuFolder, $"{circleId}-*.jpg").Select(p => (Path: p, Number: MenuNumber(p))).Where(m => m.Number > 0).OrderBy(m => m.Number).Select(m => m.Path)];

    /// <summary>次に入れるお品書きの場所。</summary>
    public string NextMenuPath(long circleId) => Path.Combine(MenuFolder, $"{circleId}-{MenusOf(circleId).Select(MenuNumber).DefaultIfEmpty(0).Max() + 1}.jpg");

    static int MenuNumber(string path) => int.TryParse(Path.GetFileNameWithoutExtension(path).Split('-')[^1], out var n) ? n : 0;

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

    /// <summary>サークルの一覧（コミケは配置図も）がそろっているか。</summary>
    public bool HasData => Comike.IsComike(EventId) ? Comike.DataFiles.All(f => File.Exists(FileOf(f.File))) : File.Exists(FileOf(ListFile));

    /// <summary>一覧を取った日時（まだなら null）。</summary>
    public DateTime? FetchedAt => !HasData ? null : Comike.IsComike(EventId) ? Comike.DataFiles.Min(f => File.GetLastWriteTime(FileOf(f.File))) : File.GetLastWriteTime(FileOf(ListFile));

    /// <summary>
    /// コミケラボから、足りないファイル（<paramref name="refresh"/> なら全部）を 1 つずつ取る。読める形か確かめてから置き換えるので、
    /// 途中で失敗しても前のファイルは残る。
    /// </summary>
    /// <exception cref="HttpRequestException">つながらない・サイトがエラーを返した。</exception>
    /// <exception cref="FormatException">中身の形が変わっていて読めない。</exception>
    public async Task FetchAsync(bool refresh, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var files = Comike.DataFiles.Where(f => refresh || !File.Exists(FileOf(f.File))).ToList();
        if (files.Count == 0) return;
        Directory.CreateDirectory(Path.Combine(Folder, "data"));
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(60);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        for (var i = 0; i < files.Count; i++)
        {
            progress?.Report((i, files.Count));
            if (i > 0 && handler is null) await Task.Delay(Pause, ct);
            var (file, url) = files[i];
            using var response = await http.GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) throw new HttpRequestException($"コミケラボにデータがありません（{file}）。次の回の準備中かもしれません。");
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(ct);
            Check(file, json);
            var temp = FileOf(file) + ".new";
            await File.WriteAllTextAsync(temp, json, ct);
            File.Move(temp, FileOf(file), overwrite: true);
        }
        progress?.Report((files.Count, files.Count));
    }

    static void Check(string file, string json)
    {
        try
        {
            if (file.StartsWith("map-", StringComparison.Ordinal)) _ = ComikeMap.Parse(json);
            else _ = Comike.ParseCircles(json, "", 1);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new FormatException($"コミケラボのデータの形が変わったため、読めません（{file}）。", ex);
        }
    }

    /// <summary>ホールの配置図（まだ取っていなければ null）。コミケ以外は、場所の番号から描く。</summary>
    public ComikeMap? LoadMap(string hall) => !Comike.IsComike(EventId) ? hall == ComikeEvent.Whole.Key ? EventMap.Of(LoadCircles()) : null : File.Exists(FileOf(Comike.MapFile(hall))) ? ComikeMap.Parse(File.ReadAllText(FileOf(Comike.MapFile(hall)))) : null;

    /// <summary>その回のすべてのサークル（コミケは約 3 万。まだ取っていないホール・日は飛ばす）。</summary>
    public IReadOnlyList<ComikeCircle> LoadCircles()
    {
        if (!Comike.IsComike(EventId))
            return HasData ? [.. (JsonSerializer.Deserialize<List<ComikeCircle>>(File.ReadAllText(FileOf(ListFile)), Json) ?? []).Order(ComikeCircleOrder.Instance)] : [];
        var sources = (from day in Enumerable.Range(1, Comike.DayCount) from hall in Comike.Halls select (Hall: hall.Key, Day: day)).ToList();
        return [.. sources.AsParallel().AsOrdered()
            .Select(s => FileOf(Comike.CirclesFile(s.Hall, s.Day)) is var path && File.Exists(path) ? Comike.ParseCircles(File.ReadAllText(path), s.Hall, s.Day) : [])
            .SelectMany(list => list)
            .ToList()
            .Order(ComikeCircleOrder.Instance)];
    }
}
