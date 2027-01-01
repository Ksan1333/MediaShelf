using System.Globalization;
using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>
/// コミケラボの一覧がない回（C110 から）の、自分で入れたサークル（data\circles.json）と、公式の地図から作った配置図（data\map-ホール.json）。2027-01-01 ユーザー希望。
/// 約 3 万サークルの一覧はログインの要るカタログにしかないので、行きたいサークルだけを入れる。C109 にも、一覧にないサークルを足せる。
/// </summary>
public sealed partial class ComikeFiles
{
    /// <summary>コミケラボの一覧と配置図がそろっているか（C109 まで）。</summary>
    public bool HasWholeList => Comike.IsComike(EventId) && KnowsHalls && Comike.DataFiles(Info).All(f => File.Exists(FileOf(f)));

    /// <summary>公式の地図から配置図を作る回か（C110 から）。C109 までの配置図は、コミケラボの一覧とそろっているときだけ使う。</summary>
    public bool TakesOfficialMap => Comike.IsComike(EventId) && int.Parse(EventId.AsSpan(1), CultureInfo.InvariantCulture) >= 110;

    /// <summary>自分で入れたサークルか、公式の地図から作った配置図があるか。</summary>
    bool HasOwn => HasOwnCircles || TakesOfficialMap && Maps.Count > 0;

    bool HasOwnCircles => File.Exists(FileOf(ListFile));

    bool HasMap(string hall) => File.Exists(FileOf(Comike.MapFile(hall)));

    /// <summary>配置図のあるホール。</summary>
    public IReadOnlyList<ComikeHall> Maps => [.. Comike.AllHalls.Where(h => HasMap(h.Key))];

    IEnumerable<string> DataPaths => Maps.Select(h => FileOf(Comike.MapFile(h.Key))).Append(FileOf(ListFile)).Where(File.Exists);

    /// <summary>公式の地図から作った配置図を保存する（同じホールは置き換える）。</summary>
    public void SaveMaps(IEnumerable<(string Hall, ComikeMap Map)> maps)
    {
        Directory.CreateDirectory(Path.Combine(Folder, "data"));
        foreach (var (hall, map) in maps)
            Replace(FileOf(Comike.MapFile(hall)), map.ToJson());
        KeepHalls(ReadOwn());
    }

    /// <summary>
    /// 行きたいサークルを足す。同じ日の同じ場所か、同じ番号のものがあれば、番号（印・買えた記録・メモの鍵）はそのままで、書いてある欄だけを新しくする。
    /// 返すのは、足したか直したサークル（ホールは、配置図にブロックがある所）。
    /// </summary>
    public IReadOnlyList<ComikeCircle> AddCircles(IEnumerable<ComikeCircle> added)
    {
        var (all, places) = (ReadOwn(), HallsOfBlocks());
        var touched = new List<ComikeCircle>();
        // 番号を、カタログの一覧にあるものと重ねない
        var listed = HasWholeList ? ReadCircles().ToLookup(c => (c.Day, c.Place)) : null;
        foreach (var circle in added.Select(c => c with { Place = Comike.PlaceText(c.Place) ?? "" }).Where(c => c.Place.Length > 0))
        {
            if (listed?[(circle.Day, circle.Place)].FirstOrDefault() is { } known && all.All(c => c.Id != known.Id))
            {
                touched.Add(known); // もう一覧にある
                continue;
            }
            var at = all.FindIndex(c => c.Id == circle.Id || c.Day == circle.Day && c.Place == circle.Place);
            var next = at < 0 ? circle : circle with
            {
                Id = all[at].Id, Name = Or(circle.Name, all[at].Name), Author = Or(circle.Author, all[at].Author), Genre = Or(circle.Genre, all[at].Genre),
                X = circle.X ?? all[at].X, Pixiv = circle.Pixiv ?? all[at].Pixiv, Url = circle.Url ?? all[at].Url, Dlsite = all[at].Dlsite, Fanza = all[at].Fanza,
            };
            next = next with { Hall = HallOf(next.Place, places) };
            if (at < 0) all.Add(next);
            else all[at] = next;
            touched.Add(next);
        }
        Directory.CreateDirectory(Path.Combine(Folder, "data"));
        Replace(FileOf(ListFile), JsonSerializer.Serialize(all, Json));
        KeepHalls(all);
        return touched;

        static string Or(string now, string before) => now.Length > 0 ? now : before;
    }

    /// <summary>自分で入れたサークルを、一覧から消す（印・メモは、お気に入りのほうにある）。</summary>
    public void RemoveOwn(long circleId)
    {
        var all = ReadOwn();
        if (all.RemoveAll(c => c.Id == circleId) == 0)
            return;
        Replace(FileOf(ListFile), JsonSerializer.Serialize(all, Json));
        KeepHalls(all);
    }

    public bool IsOwn(long circleId) => Comike.IsComike(EventId) && ReadOwn().Exists(c => c.Id == circleId);

    List<ComikeCircle> ReadOwn() => HasOwnCircles ? JsonSerializer.Deserialize<List<ComikeCircle>>(File.ReadAllText(FileOf(ListFile)), Json) ?? [] : [];

    /// <summary>自分で入れたサークル。ホールは、あとから配置図を作っても合うように、読むたびに決める。</summary>
    IEnumerable<ComikeCircle> OwnCircles()
    {
        if (ReadOwn() is not { Count: > 0 } own)
            return [];
        var places = HallsOfBlocks();
        return own.Select(c => c with { Hall = HallOf(c.Place, places) });
    }

    /// <summary>「東ア」→「east123」。</summary>
    Dictionary<string, string> HallsOfBlocks()
    {
        var halls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var hall in Maps)
        {
            try
            {
                foreach (var block in ComikeMap.Parse(File.ReadAllText(FileOf(Comike.MapFile(hall.Key)))).Desks.Select(d => hall.Area + d.Block).Distinct())
                    halls.TryAdd(block, hall.Key);
            }
            catch (FormatException) { } // 壊れた配置図のブロックは、地区のまとまりに出る
        }
        return halls;
    }

    /// <summary>その場所のホール。どの配置図にもないブロックは、「東」「西」「南」のまとまりにする。</summary>
    static string HallOf(string text, Dictionary<string, string> places) => ComikePlace.Parse(text) is not { } place ? ""
        : places.GetValueOrDefault(place.Area + place.Block) ?? Comike.AreaHall(place.Area).Key;

    /// <summary>使うホールを event.json に覚える（配置図のあるホールと、配置図にないブロックのまとまり）。</summary>
    void KeepHalls(List<ComikeCircle> own)
    {
        if (HasWholeList)
            return;
        var places = HallsOfBlocks();
        var used = own.Select(c => HallOf(c.Place, places)).Concat(Maps.Select(h => h.Key)).ToHashSet();
        SaveInfo(Info with { HallKeys = string.Join(',', Comike.AllHalls.Select(h => h.Key).Where(used.Contains)) });
    }
}
