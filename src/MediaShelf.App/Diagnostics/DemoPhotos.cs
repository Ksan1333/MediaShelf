using System.Globalization;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Remote.Files;

namespace MediaShelf.App.Diagnostics;

/// <summary>写真の流れと地図の見本（場所と日付はすべて作りもの。カメラの記録は、ファイルの名前から作って渡す）。</summary>
internal static class DemoPhotos
{
    private const string Folder = @"60_picture\@camera\架空の写真";

    /// <summary>何日前に、どこで、何枚撮ったか。</summary>
    private static readonly (int DaysAgo, int Days, int Count, double Lat, double Lon)[] Trips =
    [
        (1, 1, 5, 35.68, 139.76), (24, 2, 9, 35.01, 135.77), (95, 3, 14, 43.06, 141.35), (130, 1, 4, 35.69, 139.70),
        (365, 2, 8, 34.69, 135.50), (500, 4, 32, 26.21, 127.68), (1096, 2, 7, 38.26, 140.87),
    ];

    /// <summary>走査の前に呼ぶ（絵のファイルを足す）。</summary>
    public static void AddFiles(string root)
    {
        var seed = 300;
        foreach (var (daysAgo, days, count, lat, lon) in Trips)
            for (var i = 0; i < count; i++)
            {
                var at = DateTime.Now.Date.AddDays(-daysAgo + i * days / count).AddHours(9 + i % 9).AddMinutes(i * 7 % 60);
                var name = string.Create(CultureInfo.InvariantCulture, $"IMG_{at:yyyyMMddHHmm}_{(lat + Math.Sin(i * 2.4) * 0.03) * 10000:0}_{(lon + Math.Cos(i * 2.4) * 0.04) * 10000:0}.jpg");
                DemoLibrary.AddImage(root, Path.Combine(Folder, name), i % 4 == 3 ? 480 : 640, i % 4 == 3 ? 640 : 480, seed++);
            }
    }

    /// <summary>走査のあとに呼ぶ。</summary>
    public static void Read(LibraryService library)
    {
        library.PhotoReader = path => Path.GetFileNameWithoutExtension(path).Split('_') is ["IMG", var at, var lat, var lon]
            && DateTime.TryParseExact(at, "yyyyMMddHHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var taken)
            ? new(true, taken, new GeoPoint(int.Parse(lat, CultureInfo.InvariantCulture) / 10000.0, int.Parse(lon, CultureInfo.InvariantCulture) / 10000.0)) : default;
        library.ReadPhotos(library.FindUnreadPhotos());
    }
}
