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

/// <summary>配置図の飾りの色。</summary>
public enum ComikeMapTone
{
    /// <summary>文字・印。</summary>
    Ink,
    /// <summary>地の色（黒い丸の中の、人の形など）。</summary>
    Ground,
}

/// <summary>配置図の飾り（「Restroom」の文字や印。歩く道はふさがない）。</summary>
public sealed record ComikeMapPicture(ComikeMapTone Tone, IReadOnlyList<IReadOnlyList<MapPoint>> Rings);

/// <summary>ホール 1 枚の配置図（コミケラボの maps の JSON を読んだものか、公式の地図から作ったもの）。</summary>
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

    /// <summary>図の 1 m の長さ（公式の地図から作ったときだけ。机 1 台の長さが 1.8 m）。</summary>
    public double? Meter { get; init; }

    public IReadOnlyList<ComikeMapPicture> Pictures { get; init; } = [];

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
                Items(root, "wc").Select(w => new ComikeMapLabel(new(w[0].GetDouble(), w[1].GetDouble()), 0, w[2].GetString() ?? "")).ToList())
            {
                Meter = root.TryGetProperty("m", out var meter) ? meter.GetDouble() : null,
                Pictures = Items(root, "pic").Select(p => new ComikeMapPicture((ComikeMapTone)p[0].GetInt32(), Rings(p[1]))).ToList(),
            };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException)
        {
            throw new FormatException("配置図の形が違います。", ex);
        }
    }

    /// <summary><see cref="Parse"/> で読める形にする（数は 0.1 まで）。</summary>
    public string ToJson()
    {
        static double Short(double v) => Math.Round(v, 1);
        static double[][] Ring(IReadOnlyList<MapPoint> ring) => [.. ring.Select(p => new[] { Short(p.X), Short(p.Y) })];
        static double[][][] All(IReadOnlyList<IReadOnlyList<MapPoint>> rings) => [.. rings.Select(Ring)];
        var root = new Dictionary<string, object>
        {
            ["vb"] = new[] { Short(View.X), Short(View.Y), Short(View.Width), Short(View.Height) },
            ["S"] = Math.Round(DeskSize, 2),
            ["c"] = Desks.Select(d => new object[] { Short(d.Rect.X), Short(d.Rect.Y), Short(d.Rect.Width), Short(d.Rect.Height), d.Block, d.Number, d.Stacked ? 1 : 0, d.Reversed ? -1 : 1, d.Wall ? 1 : 0, d.OffDays }),
            ["lab"] = Labels.Select(l => new object[] { Short(l.Center.X), Short(l.Center.Y), Short(l.Size), l.Text }),
            ["dk"] = Buildings.Select(All),
            ["gy"] = Structures.Select(All),
            ["ln"] = Lines.Select(l => new object[] { Math.Round(l.Width, 2), Ring(l.Points) }),
            ["wc"] = Toilets.Select(t => new object[] { Short(t.Center.X), Short(t.Center.Y), t.Text }),
            ["pic"] = Pictures.Select(p => new object[] { (int)p.Tone, All(p.Rings) }),
        };
        if (Meter is { } meter)
            root["m"] = Math.Round(meter, 3);
        return JsonSerializer.Serialize(root, Writing);
    }

    static readonly JsonSerializerOptions Writing = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];

    static List<double> Numbers(JsonElement e) => e.EnumerateArray().Select(n => n.GetDouble()).ToList();

    static IReadOnlyList<MapPoint> Points(JsonElement e) => e.EnumerateArray().Select(p => new MapPoint(p[0].GetDouble(), p[1].GetDouble())).ToList();

    /// <summary>輪の組（[[[x, y], …], …]）。輪が 1 つだけで外側の配列がない形（[[x, y], …]）も受け付ける。</summary>
    static IReadOnlyList<IReadOnlyList<MapPoint>> Rings(JsonElement e) =>
        e.GetArrayLength() > 0 && e[0].ValueKind == JsonValueKind.Array && e[0].GetArrayLength() > 0 && e[0][0].ValueKind == JsonValueKind.Number
            ? [Points(e)] : e.EnumerateArray().Select(Points).ToList();
}
