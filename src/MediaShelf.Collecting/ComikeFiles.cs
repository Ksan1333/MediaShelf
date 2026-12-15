using System.Net;

namespace MediaShelf.Collecting;

/// <summary>
/// コミケ 1 回分のデータの置き場所（…\collect\comike\C109）。コミケラボの配置図とサークルの一覧（JSON）と、保存したサークルカット。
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

    /// <summary>作品のサムネイルの置き場所。</summary>
    public string ThumbFolder => Path.Combine(Folder, "thumbs");

    string FileOf(string name) => Path.Combine(Folder, "data", name);

    /// <summary>配置図とサークルの一覧がそろっているか。</summary>
    public bool HasData => Comike.DataFiles.All(f => File.Exists(FileOf(f.File)));

    /// <summary>コミケラボから取った日時（まだなら null）。</summary>
    public DateTime? FetchedAt => HasData ? Comike.DataFiles.Min(f => File.GetLastWriteTime(FileOf(f.File))) : null;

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

    /// <summary>ホールの配置図（まだ取っていなければ null）。</summary>
    public ComikeMap? LoadMap(string hall) => File.Exists(FileOf(Comike.MapFile(hall))) ? ComikeMap.Parse(File.ReadAllText(FileOf(Comike.MapFile(hall)))) : null;

    /// <summary>その回のすべてのサークル（約 3 万。まだ取っていないホール・日は飛ばす）。</summary>
    public IReadOnlyList<ComikeCircle> LoadCircles()
    {
        var sources = (from day in Enumerable.Range(1, Comike.DayCount) from hall in Comike.Halls select (Hall: hall.Key, Day: day)).ToList();
        return [.. sources.AsParallel().AsOrdered()
            .Select(s => FileOf(Comike.CirclesFile(s.Hall, s.Day)) is var path && File.Exists(path) ? Comike.ParseCircles(File.ReadAllText(path), s.Hall, s.Day) : [])
            .SelectMany(list => list)
            .ToList()
            .Order(ComikeCircleOrder.Instance)];
    }
}
