using System.Globalization;
using System.IO.Compression;

namespace MediaShelf.Organizing;

/// <summary>場所の名前（「京都府」「京都市」、「フランス」「パリ」）。</summary>
public sealed record PlaceName(string Area, string Name)
{
    public string Text => $"{Area} {Name}";
}

/// <summary>
/// 緯度経度から市区町村の名前を出す。手元の表（places.tsv.gz。tools/places/build.py で作る）の、いちばん近い代表点の名前なので、
/// 市区町村の境では隣の名前になることがある。外へは問い合わせない。
/// </summary>
public sealed class PlaceNames
{
    /// <summary>いちばん近い代表点がこれより遠ければ、名前を出さない（海の上など）。</summary>
    internal const double MaxKilometers = 100;

    private static readonly Lazy<PlaceNames> _shared = new(static () =>
    {
        using var packed = typeof(PlaceNames).Assembly.GetManifestResourceStream("MediaShelf.places.tsv.gz")!;
        using var text = new StreamReader(new GZipStream(packed, CompressionMode.Decompress));
        return new(text.ReadToEnd());
    });

    private readonly Dictionary<(int Lat, int Lon), List<(double Lat, double Lon, PlaceName Name)>> _cells = [];

    /// <summary>同梱の表（初めて使うときに読む。画面のスレッドでは使わない）。</summary>
    public static PlaceNames Shared => _shared.Value;

    internal PlaceNames(string table)
    {
        var names = new Dictionary<(string, string), PlaceName>();
        foreach (var line in table.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Split('\t') is not [var lat, var lon, var area, var name])
                continue;
            if (!names.TryGetValue((area, name), out var place))
                names[(area, name)] = place = new(area, name);
            var (y, x) = (double.Parse(lat, CultureInfo.InvariantCulture), double.Parse(lon, CultureInfo.InvariantCulture));
            var key = CellOf(y, x);
            if (!_cells.TryGetValue(key, out var cell))
                _cells[key] = cell = [];
            cell.Add((y, x, place));
        }
    }

    public PlaceName? Find(double latitude, double longitude)
    {
        // 緯度 1 度は約 111 km。経度 1 度は北へ行くほど短いので、その分だけ広く見る
        var shrink = Math.Max(Math.Cos(latitude * Math.PI / 180), 0.05);
        var (row, column) = CellOf(latitude, longitude);
        var reach = (int)Math.Ceiling(1 / shrink);
        (double Distance, PlaceName? Name) best = (MaxKilometers / 111.0 * (MaxKilometers / 111.0), null);
        for (var y = row - 1; y <= row + 1; y++)
            for (var x = column - reach; x <= column + reach; x++)
                foreach (var (lat, lon, name) in _cells.GetValueOrDefault((y, (x + 540) % 360 - 180)) ?? [])
                {
                    var across = Math.Abs(lon - longitude);
                    var (dy, dx) = (lat - latitude, Math.Min(across, 360 - across) * shrink);
                    if (dy * dy + dx * dx < best.Distance)
                        best = (dy * dy + dx * dx, name);
                }
        return best.Name;
    }

    private static (int, int) CellOf(double latitude, double longitude) => ((int)Math.Floor(latitude), ((int)Math.Floor(longitude) + 540) % 360 - 180);
}
