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
            for (var day = 1; day <= files.Info.DayCount; day++)
                File.WriteAllText(Path.Combine(data, $"circles-{hall}-d{day}.json"), CirclesOf(hall, area, blocks, day));
        }
        new EventGuideFiles(Path.Combine(folder, "event-guide")).SavePage(Companies());
        if (!favorites)
            return;
        var all = files.LoadCircles();
        var picked = all.Where(c => !ComikeCompanies.IsCompany(c)).Where((c, i) => (i * 7919L + c.Day * 31) % (c.Hall == "west12" && c.Day == 2 ? 9 : 43) == 0).ToList();
        store.SaveComikeFavorites(Event, picked.Select((c, i) => (c, i % 7 == 0 ? ComikePriority.Must : i % 5 == 3 ? ComikePriority.Maybe : ComikePriority.Want)));
        foreach (var (circle, i) in picked.Select((c, i) => (c, i)))
            if (i % 3 != 2)
                ComikeCuts.Save(files, circle.Id, Cut(circle.Id));
        // お品書きと新刊は、入れた人と入れていない人を混ぜる（1 日に 12 人まで。絵を描くのに時間がかかるため）。前に「サンプル」として入れた絵がある人も 4 人に 1 人
        foreach (var (circle, i) in picked.GroupBy(c => c.Day).SelectMany(day => day.Take(12).Select((c, i) => (c, i))))
        {
            if (i % 4 != 2)
                ComikeCuts.SavePicture(files, ComikePictureKind.Menu, circle.Id, MenuPicture((int)(circle.Id % 991)));
            if (i % 4 is 0 or 1)
                files.SetSource(ComikeCuts.SavePicture(files, ComikePictureKind.New, circle.Id, Picture((int)(circle.Id % 983), 640, 900, "架空の新刊")), $"https://x.com/fic_{circle.Id}/status/{circle.Id}001");
            for (var n = 0; n < (i % 4 == 0 ? 3 : i % 4 == 3 ? 1 : 0); n++)
                ComikeCuts.SavePicture(files, i % 4 == 0 ? ComikePictureKind.New : ComikePictureKind.Sample, circle.Id, Picture((int)(circle.Id % 977) + n * 50, 640, 900, $"架空のサンプル {n + 1}"));
        }
        ComikeCreators.Register(store, Event, store.GetComikeFavorites(Event).Where((_, i) => i % 4 != 0).ToList());
        store.SetComikeMemo(Event, picked[0].Id, "新刊セット（架空）を先に。売り切れが早いので 1 番目に回る");
        foreach (var (circle, i) in picked.GroupBy(c => c.Day).SelectMany(day => day.Take(6).Select((c, i) => (c, i))))
        {
            if (i != 2)
                store.SetComikeBuys(Event, circle.Id, i switch { 0 => "✓ 買えた 1500円", 1 => "✕ 買えなかった", 3 => "〒 委託あり", 4 => "✓ 買えた", _ => "✓✕〒 委託あり" });
            if (i != 2)
                store.SetComikeVisited(Event, circle.Id, true);
        }
        store.SaveComikeFavorites(Event, all.Where(ComikeCompanies.IsCompany).Where((c, i) => c.Day == 1 && i % 9 == 1).Select((c, i) => (c, i == 0 ? ComikePriority.Must : ComikePriority.Want)));
    }

    /// <summary>架空の企業ブースの一覧（お役立ち情報に保存したページと同じ形）。</summary>
    static GuidePage Companies()
    {
        string[] names = ["架空出版", "架空ゲームス", "星見レコード（架空）", "架空ホビー", "月影アニメーション（架空）", "架空文具", "架空カードゲーム", "架空ボイス"];
        string[] halls = ["西3ホール", "西4ホール", "西3・4ホール", "南1・2ホール"];
        static GuideBlock Line(string kind, string text, string? url = null) => new(kind) { Runs = [new(text, url)] };
        return new(ComikeCompanies.Slug(Event), "https://example.com/booths", "企業ブース一覧（架空）", null, [.. Enumerable.Range(0, 24).Select(i => new GuideBlock(GuideKinds.Card)
        {
            Ids = [$"c109-booth-fic-{i}"],
            Blocks =
            [
                Line(GuideKinds.Heading, i < names.Length ? names[i] : $"{names[i % names.Length]} {i / names.Length + 1}"),
                Line(GuideKinds.Text, $"{halls[i % halls.Length]}・{1100 + i * 11}番"),
                Line(GuideKinds.Text, "物販・ノベルティ"),
                Line(GuideKinds.Text, $"関連作品 架空の物語 {i + 1}／架空の冒険"),
                new(GuideKinds.Fold) { Blocks = [Line(GuideKinds.Item, "公式X（架空）", $"https://x.com/fic_booth{i}")] },
            ],
        })]);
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

    /// <summary>コミケラボの一覧がない回（公式の地図と、自分で入れたサークル）。</summary>
    public const string NextEvent = "C110";

    /// <summary>次の回に、架空のホールの配置図とサークルを入れる。</summary>
    public static void WriteNext(Store store, string folder)
    {
        var files = new ComikeFiles(Path.Combine(folder, "comike"), NextEvent);
        files.SaveMaps([("west12", OfficialDraft().Map)]);
        (string Text, ComikePriority Mark)[] notices = [("土 西い12a 架空サークル", ComikePriority.Must), ("土 西う31b 架空の海", ComikePriority.Want), ("土 西か05a 架空工房", ComikePriority.Want),
            ("土 西き40b 架空の庭", ComikePriority.Maybe), ("土 西け17a 架空の森", ComikePriority.Must), ("土 西あ23a 架空の壁", ComikePriority.Must), ("土 西こ28b 架空書店", ComikePriority.Want), ("日 西お09a 架空の朝", ComikePriority.Want)];
        var circles = files.AddCircles(notices.Select(n => ComikeNotices.Read(n.Text, files.Info)[0].ToCircle(NextEvent)));
        store.SaveComikeFavorites(NextEvent, circles.Select((c, i) => (c, notices[i].Mark)));
    }

    /// <summary>会場の地図の見本を 2 枚入れる（架空の建物と道）。</summary>
    public static ComikeFiles WriteVenue(string folder)
    {
        var files = new ComikeFiles(Path.Combine(folder, "comike"), NextEvent);
        files.SetSource(ComikeCuts.SaveVenue(files, VenuePicture("架空のホール間の地図（1 日目）", [new(250, 420), new(250, 620), new(700, 620), new(700, 420)])), "https://x.com/fic_guide/status/2211700000000000000");
        files.SetSource(ComikeCuts.SaveVenue(files, VenuePicture("架空の入場の列", [new(120, 700), new(980, 700), new(980, 560)])), null);
        return files;
    }

    static BitmapSource VenuePicture(string title, Point[] way)
    {
        const int width = 1100, height = 780;
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            static FormattedText Text(string text, double size) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Yu Gothic UI Semibold"), size, Brushes.Black, 1);
            d.DrawRectangle(Brushes.WhiteSmoke, null, new Rect(0, 0, width, height));
            d.DrawText(Text(title, 40), new Point(40, 30));
            foreach (var (name, x, color) in new[] { ("架空の東館", 120.0, Color.FromRgb(0xC8, 0xDC, 0xF0)), ("架空の西館", 570, Color.FromRgb(0xF0, 0xDC, 0xC8)) })
            {
                d.DrawRectangle(new SolidColorBrush(color), new Pen(Brushes.DimGray, 3), new Rect(x, 180, 400, 240));
                d.DrawText(Text(name, 34), new Point(x + 110, 275));
            }
            var pen = new Pen(Brushes.Crimson, 12) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Triangle };
            foreach (var (from, to) in way.Zip(way.Skip(1)))
                d.DrawLine(pen, from, to);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>公式の地図から読んだ見本（架空のホール。確かめる所が 2 つ）。</summary>
    public static ComikeMapDraft OfficialDraft()
    {
        const double Wide = 12, Long = 8.6, Aisle = 17;
        var (desks, labels) = (new List<ComikeDesk>(), new List<ComikeMapLabel>());
        void Wall(int from, int count, double x, double y, double dx, double dy)
        {
            for (var i = 0; i < count; i++)
                desks.Add(new(new(x + dx * i, y + dy * i, dx == 0 ? 7.6 : 11.4, dx == 0 ? 11.4 : 7.6), "あ", from + i, dx == 0, dx + dy < 0, true, ""));
        }
        foreach (var (block, i) in "いうえおかきくけこさ".Select((c, i) => (c.ToString(), i)))
        {
            var (seam, y, n) = (640 - i * 54 - i / 3 * 16, 96.0, 24);
            for (var row = 0; row < n; row++, y += Long)
            {
                if (row == 9)
                    labels.Add(new(new(seam, y + Aisle / 2), 11, block));
                if (row is 9 or 18)
                    y += Aisle;
                desks.Add(new(new(seam, y, Wide, Long), block, n - row, true, true, false, block == "さ" ? "2" : ""));
                desks.Add(new(new(seam - Wide, y, Wide, Long), block, n + 1 + row, true, false, false, block == "さ" ? "2" : ""));
            }
        }
        Wall(1, 16, 180, 388, 11.4, 0);
        Wall(17, 12, 400, 388, 11.4, 0);
        Wall(29, 9, 700, 350, 0, -11.4);
        Wall(41, 8, 700, 200, 0, -11.4);
        Wall(49, 14, 620, 48, -11.4, 0);
        Wall(63, 12, 390, 48, -11.4, 0);
        labels.Add(new(new(684, 246), 12, "あ"));
        labels.Add(new(new(372, 372), 12, "あ"));
        IReadOnlyList<IReadOnlyList<MapPoint>> Box(double x, double y, double w, double h) => [[new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)]];
        var pillars = Enumerable.Range(0, 5).SelectMany(i => new[] { Box(112 + i * 140, 74, 6, 6), Box(112 + i * 140, 360, 6, 6) });
        var map = new ComikeMap(new(40, 10, 700, 420), Long, desks, labels,
            [.. pillars, Box(50, 30, 6, 130), Box(50, 220, 6, 190), Box(50, 406, 690, 6), Box(734, 30, 6, 380), Box(470, 30, 60, 30)], [Box(64, 30, 60, 24), Box(240, 20, 90, 20)], [], []) { Meter = Long / 1.8 };
        return new(map, [new(MapDoubtKind.Number, "あ", 41, 8, new(700, 120, 8, 92)), new(MapDoubtKind.Block, "お", 0, 48, new(450, 96, 24, 242))], 0.97);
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
                    var who = day == 3 && rows.Count % 40 == 6 ? id - 10_000 : id; // 2 日目にも出ている人
                    var works = Enumerable.Range(0, (int)(id % 7)).Select(w => new object[] { "p", $"img/2026/01/02/03/04/05/{id * 10 + w}_p0", id % 5 == 0 ? 1 : 0, "" }).ToList();
                    if (id % 7 == 5)
                        works.Add(["melon", $"https://example.com/melon/{id}.jpg", 0, $"https://www.melonbooks.co.jp/detail/detail.php?product_id={id}"]); // 通販にも出している人
                    rows.Add([id, $"架空サークル{who % 100_000}", who % 9 == 0 ? "" : $"架空の作者{who % 100_000}", $"{area}{block}{n:00}{side}", GenreOf(id, day), id % 5 == 0 ? 2 : 0,
                        id % 4 == 0 ? 0 : id.ToString(CultureInfo.InvariantCulture), works, id % 6 == 0 ? new object[] { new object[] { $"{id}001", $"fic_{id}" } } : Array.Empty<object>(),
                        $"fic_{who}", id % 3 == 0 ? new object[] { $"RG{id % 1_000_000:000000}", 0 } : Array.Empty<object>(), 0, 0, Array.Empty<object>(), 0, 0,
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

    /// <summary>架空のお品書きに書いてあるもの。</summary>
    internal static readonly (string Name, int Price)[] MenuItems = [("架空の新刊", 500), ("新刊セット", 1500), ("既刊総集編", 1000), ("アクリルスタンド", 1800)];

    /// <summary>品物の名前と値段を並べた、架空のお品書き。</summary>
    static BitmapSource MenuPicture(int seed)
    {
        const int width = 900, height = 1270;
        var visual = new DrawingVisual();
        using (var d = visual.RenderOpen())
        {
            static FormattedText Text(string text, double size) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Yu Gothic UI Semibold"), size, Brushes.Black, 1);
            d.DrawImage(Picture(seed, width, height, null), new Rect(0, 0, width, height));
            d.DrawRectangle(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)), null, new Rect(50, 50, width - 100, height - 100));
            d.DrawText(Text("お品書き", 72), new Point(300, 90));
            foreach (var ((name, price), i) in MenuItems.Select((m, i) => (m, i)))
            {
                var yen = Text(price.ToString("N0", CultureInfo.InvariantCulture) + "円", 46);
                d.DrawText(Text(name, 46), new Point(110, 290 + i * 210));
                d.DrawText(yen, new Point(width - 110 - yen.Width, 290 + i * 210));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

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
