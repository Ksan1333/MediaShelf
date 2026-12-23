using System.Text.Json;

namespace MediaShelf.Collecting;

/// <summary>配置図の上の点。</summary>
public readonly record struct MapPoint(double X, double Y);

/// <summary>配置図の上の四角。</summary>
public readonly record struct MapRect(double X, double Y, double Width, double Height)
{
    public MapPoint Center => new(X + Width / 2, Y + Height / 2);

    public bool Contains(double x, double y) => x >= X && x <= X + Width && y >= Y && y <= Y + Height;
}

/// <summary>配置図の机 1 つ（番号 1 つぶん。左右か上下に a と b を並べる）。</summary>
/// <param name="Stacked">a と b が上下に並ぶ（false は左右）。</param>
/// <param name="Reversed">b が先（上・左）。</param>
/// <param name="Wall">壁のサークルの机（枠を強く描く）。</param>
/// <param name="OffDays">置かない日（「3」など。空なら毎日ある）。</param>
public sealed record ComikeDesk(MapRect Rect, string Block, int Number, bool Stacked, bool Reversed, bool Wall, string OffDays)
{
    public bool IsOn(int day) => !OffDays.Contains((char)('0' + day));

    /// <summary>a・b の側（ab は机の全部）の四角。</summary>
    public MapRect Part(string side)
    {
        if (side is not ("a" or "b")) return Rect;
        var second = side == "b" != Reversed;
        return Stacked
            ? new(Rect.X, Rect.Y + (second ? Rect.Height / 2 : 0), Rect.Width, Rect.Height / 2)
            : new(Rect.X + (second ? Rect.Width / 2 : 0), Rect.Y, Rect.Width / 2, Rect.Height);
    }
}

/// <summary>ブロックの文字（「ア」など）。</summary>
public sealed record ComikeMapLabel(MapPoint Center, double Size, string Text);

/// <summary>仕切りなどの線。</summary>
public sealed record ComikeMapLine(double Width, IReadOnlyList<MapPoint> Points);

/// <summary>ホール 1 枚の配置図（コミケラボの maps の JSON を読んだもの）。</summary>
/// <param name="View">描く範囲。</param>
/// <param name="DeskSize">机の奥行き（番号の文字の大きさの元）。</param>
/// <param name="Buildings">柱・壁（それぞれ 1 つ以上の輪）。</param>
/// <param name="Structures">濃くない構造物。</param>
/// <param name="Toilets">トイレ（Text は f・m）。</param>
public sealed record ComikeMap(MapRect View, double DeskSize, IReadOnlyList<ComikeDesk> Desks, IReadOnlyList<ComikeMapLabel> Labels,
    IReadOnlyList<IReadOnlyList<IReadOnlyList<MapPoint>>> Buildings, IReadOnlyList<IReadOnlyList<IReadOnlyList<MapPoint>>> Structures,
    IReadOnlyList<ComikeMapLine> Lines, IReadOnlyList<ComikeMapLabel> Toilets)
{
    /// <summary>サークルの場所の四角（机 1 つに a・b の 2 サークルなら半分）。その日にない・知らない場所は null。</summary>
    public MapRect? Find(ComikePlace place, int day) =>
        DeskOf(place, day)?.Part(place.Side);

    public ComikeDesk? DeskOf(ComikePlace place, int day)
    {
        var block = HasArea ? place.Area + place.Block : place.Block;
        return Desks.FirstOrDefault(d => d.Number == place.Number && d.Block == block && d.IsOn(day));
    }

    /// <summary>机のブロックの文字に、東・西なども入っている（場所の番号から描いた地図。コミケの配置図は、1 枚が 1 つのホールなので入っていない）。</summary>
    public bool HasArea { get; init; }

    /// <exception cref="FormatException">形が違う。</exception>
    public static ComikeMap Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var view = Numbers(root.GetProperty("vb"));
            return new(new(view[0], view[1], view[2], view[3]), root.GetProperty("S").GetDouble(),
                root.GetProperty("c").EnumerateArray().Select(c => new ComikeDesk(
                    new(c[0].GetDouble(), c[1].GetDouble(), c[2].GetDouble(), c[3].GetDouble()),
                    c[4].GetString() ?? "", c[5].GetInt32(), c[6].GetInt32() != 0, c[7].GetInt32() < 0, c[8].GetInt32() != 0,
                    c.GetArrayLength() > 9 && c[9].ValueKind == JsonValueKind.String ? c[9].GetString()! : "")).ToList(),
                Items(root, "lab").Select(l => new ComikeMapLabel(new(l[0].GetDouble(), l[1].GetDouble()), l[2].GetDouble(), l[3].GetString() ?? "")).ToList(),
                Items(root, "dk").Select(Rings).ToList(), Items(root, "gy").Select(Rings).ToList(),
                Items(root, "ln").Select(l => new ComikeMapLine(l[0].GetDouble(), Points(l[1]))).ToList(),
                Items(root, "wc").Select(w => new ComikeMapLabel(new(w[0].GetDouble(), w[1].GetDouble()), 0, w[2].GetString() ?? "")).ToList());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException)
        {
            throw new FormatException("配置図の形が違います。", ex);
        }
    }

    static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];

    static List<double> Numbers(JsonElement e) => e.EnumerateArray().Select(n => n.GetDouble()).ToList();

    static IReadOnlyList<MapPoint> Points(JsonElement e) => e.EnumerateArray().Select(p => new MapPoint(p[0].GetDouble(), p[1].GetDouble())).ToList();

    /// <summary>輪の組（[[[x, y], …], …]）。輪が 1 つだけで外側の配列がない形（[[x, y], …]）も受け付ける。</summary>
    static IReadOnlyList<IReadOnlyList<MapPoint>> Rings(JsonElement e) =>
        e.GetArrayLength() > 0 && e[0].ValueKind == JsonValueKind.Array && e[0].GetArrayLength() > 0 && e[0][0].ValueKind == JsonValueKind.Number
            ? [Points(e)] : e.EnumerateArray().Select(Points).ToList();
}
