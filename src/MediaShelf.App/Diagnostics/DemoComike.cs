using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.App.Diagnostics;

/// <summary>コミケモードの見本（2026-12-15）。ホールの形・サークル・カット・作品の絵はすべて架空で、外へは取りに行かない。</summary>
public static class DemoComike
{
    const string Event = ComikePage.DefaultEvent;
    const double Desk = 20;

    /// <summary>ホールごとの、ブロックの文字。</summary>
    static readonly (string Hall, string Area, string[] Blocks)[] Halls =
    [
        ("east123", "東", ["カ", "ク", "ウ", "ノ", "タ"]), ("east7", "東", ["K", "A", "U", "N"]),
        ("west12", "西", ["か", "く", "う", "の"]), ("south12", "南", ["k", "a", "u", "n"]),
    ];

    /// <summary>架空の一覧と配置図を置き、お気に入りとカットを入れる。</summary>
    /// <param name="folder">集めるのフォルダー（collect）。</param>
    /// <param name="favorites">お気に入りも入れる（false なら、一覧だけがある状態）。</param>
    public static void Write(Store store, string folder, bool favorites = true)
    {
        var files = new ComikeFiles(Path.Combine(folder, "comike"), Event);
        var data = Path.Combine(files.Folder, "data");
        Directory.CreateDirectory(data);
        foreach (var (hall, area, blocks) in Halls)
        {
            File.WriteAllText(Path.Combine(data, $"map-{hall}.json"), MapOf(area, blocks));
            for (var day = 1; day <= Comike.DayCount; day++)
                File.WriteAllText(Path.Combine(data, $"circles-{hall}-d{day}.json"), CirclesOf(hall, area, blocks, day));
        }
        if (!favorites)
            return;
        var picked = files.LoadCircles().Where((c, i) => (i * 7919L + c.Day * 31) % (c.Hall == "west12" && c.Day == 2 ? 9 : 43) == 0).ToList();
        store.SaveComikeFavorites(Event, picked.Select((c, i) => (c, i % 7 == 0 ? ComikePriority.Must : i % 5 == 3 ? ComikePriority.Maybe : ComikePriority.Want)));
        foreach (var (circle, i) in picked.Select((c, i) => (c, i)))
            if (i % 3 != 2)
                ComikeCuts.Save(files, circle.Id, Cut(circle.Id));
        // お品書き・新刊・サンプルは、入れた人と入れていない人を混ぜる（1 日に 12 人まで。絵を描くのに時間がかかるため）
        foreach (var (circle, i) in picked.GroupBy(c => c.Day).SelectMany(day => day.Take(12).Select((c, i) => (c, i))))
        {
            if (i % 4 != 2)
                ComikeCuts.SavePicture(files, ComikePictureKind.Menu, circle.Id, Picture((int)(circle.Id % 991), 640, 900, "架空のお品書き"));
            if (i % 4 is 0 or 1)
                files.SetSource(ComikeCuts.SavePicture(files, ComikePictureKind.New, circle.Id, Picture((int)(circle.Id % 983), 640, 900, "架空の新刊")), $"https://x.com/fic_{circle.Id}/status/{circle.Id}001");
            for (var n = 0; n < (i % 4 == 0 ? 3 : i % 4 == 3 ? 1 : 0); n++)
                ComikeCuts.SavePicture(files, ComikePictureKind.Sample, circle.Id, Picture((int)(circle.Id % 977) + n * 50, 640, 900, $"架空のサンプル {n + 1}"));
        }
        ComikeCreators.Register(store, Event, store.GetComikeFavorites(Event).Where((_, i) => i % 4 != 0).ToList());
        store.SetComikeMemo(Event, picked[0].Id, "新刊セット（架空）を先に。売り切れが早いので 1 番目に回る");
        foreach (var (circle, i) in picked.GroupBy(c => c.Day).SelectMany(day => day.Take(6).Select((c, i) => (c, i))))
        {
            if (i != 2)
                store.SetComikeBuys(Event, circle.Id, i == 0 ? "✓ 新刊セット 1500\n既刊 ¥700" : i == 3 ? "新刊 500×2\n既刊 A 700\n既刊 B 700\nアクリルスタンド 1,800円" : "新刊 1000");
            if (i == 1)
                store.SetComikeVisited(Event, circle.Id, true);
        }
        store.SetComikePlan(Event, ComikePlan.Budget(1), "10000");
        store.SetComikePlan(Event, ComikePlan.Budget(2), "8000");
        store.SetComikePlan(Event, ComikePlan.Items, "✓ " + ComikePlan.DefaultItems);
    }

    /// <summary>コミケ以外の催しの見本。場所の番号だけがある一覧で、地図はそこから描く。</summary>
    public const string OtherEvent = "架空オンリー3";

    public static ComikeEvent Other => new(OtherEvent, [DateOnly.FromDateTime(DateTime.Today).AddDays(40)]) { Name = "架空オンリー 3", Venue = "架空の展示場", Site = "https://example.com/", ListUrl = "https://example.com/circles" };

    /// <summary>もう 1 つの催しを置く（作者・お気に入り・お品書きも少し）。</summary>
    public static void WriteOther(Store store, string folder)
    {
        var files = new ComikeFiles(Path.Combine(folder, "comike"), OtherEvent);
        var circles = new List<ComikeCircle>();
        foreach (var block in "ABCDEFGH")
            for (var n = 1; n <= 40; n++)
                foreach (var side in new[] { "a", "b" })
                {
                    var i = circles.Count;
                    circles.Add(new(70_000_000 + i, 1, ComikeEvent.Whole.Key, $"{block}{n:00}{side}", $"架空サークル{i}", i % 9 == 0 ? "" : $"架空の作者{i}", "") { X = i % 4 == 0 ? null : $"fic_other_{i}" });
                }
        files.SaveCircles(Other with { ListedAt = DateTimeOffset.Now, CircleCount = circles.Count }, circles);
        store.SaveComikeFavorites(OtherEvent, circles.Where((_, i) => i % 37 == 5).Select((c, i) => (c, (ComikePriority)(i % 3 + 1))));
        foreach (var c in circles.Where((c, i) => i % 41 == 7 && c.Author.Length > 0 && c.X is not null))
            store.SaveCreator(null, new CreatorDraft(c.Author, null, false, [], [CreatorAccounts.Parse($"https://x.com/{c.X}")!]));
        foreach (var c in circles.Where((_, i) => i % 74 == 5))
            ComikeCuts.SavePicture(files, ComikePictureKind.Menu, c.Id, Picture((int)(c.Id % 997), 900, 1270, "架空のお品書き"));
    }

    /// <summary>作品のサムネイルの代わりの絵（外へ取りに行かない）。</summary>
    public static ComikeThumbnails Thumbnails(ComikeFiles files) => new(work => Task.FromResult<ImageSource?>(Picture(Seed(work.Url), 200, 200, null)));

    static string MapOf(string area, string[] blocks)
    {
        var desks = new List<object[]>();
        var labels = new List<object[]>();
        for (var b = 0; b < blocks.Length; b++)
        {
            var top = 150 + b * 130.0;
            for (var n = 1; n <= 48; n++)
            {
                // 2 列を背中合わせに置き、真ん中に通路をあける。上の段は右から左へ番号が続く
                var upper = n > 24;
                var column = upper ? 48 - n : n - 1;
                desks.Add([140 + column * 40 + (column >= 12 ? 90 : 0), upper ? top : top + Desk, 40, Desk, blocks[b], n, 0, upper ? -1 : 1, 0, ""]);
            }
            labels.Add([665, top + Desk, 40, blocks[b]]);
        }
        double height = 150 + blocks.Length * 130 + 60, width = 1330;
        double[][] Box(double x, double y, double w, double h) => [[x, y], [x + w, y], [x + w, y + h], [x, y + h]];
        var walls = new List<double[][]> { Box(20, 20, width - 40, 10), Box(20, 20, 10, height - 40), Box(width - 30, 20, 10, height - 40), Box(20, height - 30, 500, 10), Box(760, height - 30, width - 790, 10) };
        for (var i = 0; i < 4; i++)
            walls.Add(Box(120 + i * 350, 90, 22, 22));
        return JsonSerializer.Serialize(new
        {
            vb = new[] { 0, 0, width, height }, S = Desk, L = 40, area, c = desks, lab = labels, dk = walls, gy = Array.Empty<object>(),
            ln = new object[] { new object[] { 3, new[] { new[] { 640.0, height - 25 }, new[] { 640.0, height - 60 } } } },
            wc = new object[] { new object[] { 80, height - 60, "f" } },
        });
    }

    static string CirclesOf(string hall, string area, string[] blocks, int day)
    {
        var rows = new List<object[]>();
        var first = 90_000_000L + Array.FindIndex(Halls, h => h.Hall == hall) * 100_000 + day * 10_000;
        foreach (var block in blocks)
            for (var n = 1; n <= 48; n++)
                foreach (var side in n % 11 == 0 ? new[] { "ab" } : ["a", "b"])
                {
                    var id = first + rows.Count;
                    var works = Enumerable.Range(0, (int)(id % 7)).Select(w => new object[] { "p", $"img/2026/01/02/03/04/05/{id * 10 + w}_p0", id % 5 == 0 ? 1 : 0, "" }).ToArray();
                    rows.Add([id, $"架空サークル{id % 100_000}", id % 9 == 0 ? "" : $"架空の作者{id % 100_000}", $"{area}{block}{n:00}{side}", GenreOf(id, day), id % 5 == 0 ? 2 : 0,
                        id % 4 == 0 ? 0 : id.ToString(CultureInfo.InvariantCulture), works, id % 6 == 0 ? new object[] { new object[] { $"{id}001", $"fic_{id}" } } : Array.Empty<object>(),
                        $"fic_{id}", id % 3 == 0 ? new object[] { $"RG{id % 1_000_000:000000}", 0 } : Array.Empty<object>(), 0, 0, Array.Empty<object>(), 0, 0,
                        id % 4 == 1 ? new[] { id % 7 % Originals.Length, id % 11 % Originals.Length }.Distinct().ToArray() : Array.Empty<object>()]);
                }
        return JsonSerializer.Serialize(new { genres = Genres, origins = Originals, rows });
    }

    /// <summary>ジャンル（コミケと同じく、ふつうは 1 日にまとめて置く）と原作。原作は架空。</summary>
    static readonly string[] Genres = ["創作(少年)", "ゲーム(その他)", "架空の作品", "アニメ(その他)", "音楽", "コスプレ", "評論・情報", "鉄道・旅行", "創作(少女)", "歴史", "学漫"];

    static readonly string[] Originals = ["架空の学園", "空想の旅人", "見本の戦記", "架空の魔法使い", "星の見本市", "見本アイドル", "架空の探偵"];

    static long GenreOf(long id, int day) => day == 1 ? id % 13 < 9 ? id % 3 : 3 + id % 2 : 5 + (long)Math.Sqrt(id % 36);

    static BitmapSource Cut(long id) => Picture((int)(id % int.MaxValue), 360, 511, "架空のカット");

    static int Seed(string text) => text.Aggregate(17, (h, c) => unchecked(h * 31 + c)) & int.MaxValue;

    /// <summary>番号から決まる色の、丸と山の絵。</summary>
    internal static BitmapSource Picture(int seed, int width, int height, string? text)
    {
        static Color Tone(int seed, double light)
        {
            var hue = seed % 360 / 60.0;
            double Channel(double shift) => Math.Clamp(Math.Abs((hue + shift) % 6 - 3) - 1, 0, 1);
            byte Mix(double v) => (byte)(255 * (light * 0.55 + v * light * 0.45));
            return Color.FromRgb(Mix(Channel(0)), Mix(Channel(4)), Mix(Channel(2)));
        }
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            d.DrawRectangle(new LinearGradientBrush(Tone(seed, 1), Tone(seed + 40, 0.75), 90), null, new Rect(0, 0, width, height));
            d.DrawEllipse(new SolidColorBrush(Tone(seed + 180, 0.95)), null, new Point(width * (0.3 + seed % 5 * 0.1), height * 0.32), width * 0.16, width * 0.16);
            var hill = Geometry.Parse(string.Create(CultureInfo.InvariantCulture, $"M0,{height} L0,{height * 0.72} L{width * 0.35},{height * 0.5} L{width * 0.6},{height * 0.7} L{width * 0.8},{height * 0.58} L{width},{height * 0.74} L{width},{height} Z"));
            d.DrawGeometry(new SolidColorBrush(Tone(seed + 120, 0.5)), null, hill);
            if (text is not null)
            {
                d.DrawRectangle(null, new Pen(Brushes.Black, 4), new Rect(2, 2, width - 4, height - 4));
                var label = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Yu Gothic UI"), 34, Brushes.White, 1);
                d.DrawText(label, new Point((width - label.Width) / 2, height * 0.8));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
