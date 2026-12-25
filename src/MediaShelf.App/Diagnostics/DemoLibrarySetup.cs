using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Diagnostics;

/// <summary>「はじめの準備（試し）」の見本。フォルダーも作品もすべて架空で、ディスクには何も作らない。</summary>
internal static class DemoLibrarySetup
{
    private static readonly string[] Folders = [@"E:\作品", @"D:\写真", @"C:\ダウンロード"];

    /// <summary>ここまでに登録した作品は、もう確かめたことにする（「増えた分」の見本）。</summary>
    private static readonly DateTime Seen = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <param name="grows">前に確かめたあとに増えた作品も入れる。</param>
    public static LibrarySetupViewModel Create(IDialogService dialogs, bool grows = false)
    {
        var rows = new Dictionary<string, WorkRow>();
        WorkSummary[] library = [Work(@"E:\", "見本.mp4", Seen, 0) with { CreatedAt = Seen }];
        return new LibrarySetupViewModel(new LibrarySetupHost(dialogs, () => [], () => library, work => rows.TryGetValue(work.Id, out var row) ? row : rows[work.Id] = Row(work),
            (_, _, _) => Task.CompletedTask, (folder, _, _) => [.. Files(folder).Select((f, i) => Work(folder, f.Path, f.Date, i)), .. grows ? New(folder).Select((p, i) => Work(folder, p, Seen, i) with { CreatedAt = Seen.AddDays(1) }) : []], _ => { }, null,
            () => ([new("dojin", "同人誌", MediaKind.Manga), new("show", "アニメ", MediaKind.Video), new("fan", "ファンサイト", null), new("book", "商業誌", MediaKind.Manga), new("picture", "画像", MediaKind.Image, true), new("video", "動画", MediaKind.Video, true), new("audio", "音声", MediaKind.Audio, true)],
                [new(@"E:\作品\漫画", "dojin"), new(@"E:\作品\アニメ", "show")]), new DemoSplitReader()));
    }

    public static async Task ShowAsync(LibrarySetupViewModel setup, string dialog)
    {
        await setup.ShowAsync();
        await setup.AddAsync(Folders);
        setup.GoTo(dialog switch
        {
            "setup-skips" => LibrarySetupStep.Skips,
            "setup-names" => LibrarySetupStep.Names,
            "setup-kinds" => LibrarySetupStep.Kinds,
            "setup-split" or "setup-split-start" or "setup-split-reading" or "setup-split-part" or "setup-split-result" => LibrarySetupStep.Splits,
            "setup-check" or "setup-check-rest" or "setup-check-shape" => LibrarySetupStep.Check,
            "setup-result" or "setup-inside" or "setup-kind" or "setup-grown" or "setup-grown-only" => LibrarySetupStep.Result,
            _ => LibrarySetupStep.Folders,
        });
        if (dialog == "setup-kinds")
            foreach (var name in new[] { "旅の写真", "見本の種類" })
                await setup.AddKindAsync(name);
        if (dialog == "setup-grown-only")
            setup.ToggleNewCommand.Execute(null);
        if (dialog == "setup-check-shape")
        {
            foreach (var more in setup.Parts.OfType<SetupMoreRow>().SkipLast(1).ToList())
                more.Toggle.Execute(null);
            setup.Parts.OfType<SetupQuestionRow>().First(r => r.Title.Contains("散歩", StringComparison.Ordinal)).Ways[2].Choose.Execute(null);
            await setup.Working;
        }
        if (dialog == "setup-check-rest")
        {
            setup.OpenRest();
            setup.Parts.OfType<SetupQuestionRow>().First().Ways[1].Choose.Execute(null);
            await setup.Working;
        }
        if (dialog == "setup-names")
            setup.Names.Last(n => n.Title.Contains("漫画", StringComparison.Ordinal)).Look.Execute(null);
        if (dialog.StartsWith("setup-split", StringComparison.Ordinal))
            await SplitAsync(setup, dialog);
        if (dialog == "setup-kind")
            setup.KindFilters[1].Choose.Execute(null);
        if (dialog == "setup-inside")
            await setup.OpenCardCommand.ExecuteAsync(setup.Cards.First(c => c.Bundle is { Items.Count: > 5 }));
    }

    private static async Task SplitAsync(LibrarySetupViewModel setup, string dialog)
    {
        if (dialog == "setup-split-start")
        {
            await setup.AddKindAsync("旅の写真"); // 自分で足した種類は、ここでも名前を変えられる
            setup.KindRows.First(r => r.Title.Contains("散歩", StringComparison.Ordinal)).Ways.First(w => w.Label == "旅の写真").Choose.Execute(null);
            await setup.Working;
        }
        setup.SplitKinds.First(k => k.Title == "同人誌").Look.Execute(null);
        await setup.Working;
        if (dialog == "setup-split-start")
            return;
        async Task Toggle(string label)
        {
            setup.SplitChoices.SelectMany(g => g.Ways).First(w => w.Label == label).Choose.Execute(null);
            await setup.Working;
        }
        await Toggle("ページ数");
        await Toggle("エロかどうか");
        if (dialog == "setup-split")
        {
            await Toggle("名前の言葉");
            setup.SplitRows[^1].NewWord = "小さな本";
            setup.SplitRows[^1].AddWord.Execute(null);
            await setup.Working;
        }
        if (dialog == "setup-split-reading")
            setup.SplitRows[1].Read.Execute(null);
        if (dialog == "setup-split-part")
        {
            setup.SplitRows[1].Shares[1].Look.Execute(null);
            setup.Cards[1].Fix!.Ways[0].Choose.Execute(null);
        }
        if (dialog == "setup-split-result")
        {
            setup.GoTo(LibrarySetupStep.Result);
            setup.KindFilters.First(k => k.Label.StartsWith("同人誌", StringComparison.Ordinal)).Choose.Execute(null);
        }
    }

    private static IEnumerable<(string Path, DateTime Date)> Files(string folder)
    {
        var day = new DateTime(2026, 8, 3);
        IEnumerable<(string, DateTime)> Many(int count, Func<int, string> path, DateTime? date = null) => Enumerable.Range(1, count).Select(i => (path(i), (date ?? day).AddHours(-i)));
        return folder switch
        {
            @"E:\作品" =>
            [
                .. new[] { "架空の絵描き", "仮名の書き手", "見本の工房" }.SelectMany((a, n) => Many(12 - n * 3, i => $@"漫画\artist_{a}\{a}の本 {i:00}.zip")),
                .. new[] { "青い鳥の会", "朝顔工房", "雨の日文庫", "つばめ堂", "丸い月" }.SelectMany((a, n) => Many(3 + n, i => $@"漫画\{a}\{a}の小さな本 {i:00}{(n % 2 == 0 ? " [DL版]" : "")}.zip")),
                .. Many(2, i => $@"漫画\朝顔工房\架空の長い本 {i:00}.zip"),
                .. Many(4, i => $@"漫画\@@商業\架空の単行本 {i:00}.zip"),
                .. Many(9, i => $@"漫画\つばめ堂\fantia\投稿の絵 {i:00}.jpg"),
                .. Many(6, i => $@"漫画\artist_見本の工房\fan\お礼の絵 {i:00}.jpg"),
                .. new[] { "架空の絵描き", "見本の工房", "例の画房" }.SelectMany((a, n) => Many(7 + n, i => $@"イラスト\artist_{a}\{a}の絵 {i:00}.jpg")),
                .. new[] { "風景", "工作", "乗り物", "料理" }.SelectMany((g, n) => Many(2 + n, i => $@"動画\genre={g}\{g}の記録 第{"一二三四五六"[i - 1]}夜.mp4")),
                .. new[] { "星の駅", "海の塔", "森の市", "空の井戸" }.SelectMany(s => Many(6, i => $@"アニメ\推し_{s}\{s} {i:00}.mkv")),
                .. new[] { "みなとの灯台", "雪の日の朝", "山小屋の一日", "夜汽車の旅", "海辺の朝" }.Select((t, i) => ($@"録りだめ\{t}.mp4", day.AddDays(-i))),
            ],
            @"D:\写真" =>
            [
                .. new[] { (2026, 7, "島めぐり", 41), (2026, 3, "焼き物の教室", 18), (2025, 2, "雪まつり", 26), (2025, 10, "紅葉の山", 33), (2024, 5, "森の散歩", 15), (2024, 11, "港の朝市", 22) }
                    .SelectMany(e => Many(e.Item4, i => $@"{e.Item1}\{e.Item1}-{e.Item2:00}-08 {e.Item3}\IMG_{i:0000}.jpg", new DateTime(e.Item1, e.Item2, 8))),
                .. Enumerable.Range(0, 1240).Select(i => ($@"散歩の記録\IMG_{i:0000}.jpg", new DateTime(2024, 1, 1, 9, 0, 0).AddDays(i * i / 1600.0))),
                .. Many(60, i => $@".thumbnails\{i}.jpg"),
                .. Many(9, i => $@"書類の控え\紙{i}.jpg"),
                .. Many(4, i => $@"控え\古い紙{i}.jpg"),
            ],
            _ =>
            [
                .. Many(12, i => $"夜の観測所 {i:00}.mp4"),
                .. Many(3, i => $"[例の漫画家] 雨の図書館 {i}.zip"),
                .. Many(48, i => $"IMG_{i:0000}.jpg", new DateTime(2026, 8, 20)),
                .. Many(33, i => $"IMG_9{i:000}.jpg", new DateTime(2026, 7, 20)),
                ("ひとりごと.mp3", day),
            ],
        };
    }

    /// <summary>あとから増えた作品（今までの人・新しい人・新しいできごと・迷う所）。</summary>
    private static IEnumerable<string> New(string folder) => folder switch
    {
        @"E:\作品" =>
        [
            @"漫画\artist_架空の絵描き\架空の絵描きの本 13.zip", @"漫画\artist_架空の絵描き\架空の絵描きの本 14.zip", @"漫画\朝顔工房\朝顔工房の小さな本 05.zip",
            .. Enumerable.Range(1, 3).Select(i => $@"漫画\artist_例の新人\例の新人の本 {i:00}.zip"), @"もらいもの\霧の港.mp4", @"もらいもの\丘の風車.mp4", @"もらいもの\古い時計.mp4",
        ],
        @"D:\写真" => [.. Enumerable.Range(1, 24).Select(i => $@"2026\2026-08-30 花火の夜\IMG_{i:0000}.jpg")],
        _ => [],
    };

    private static WorkSummary Work(string folder, string path, DateTime date, int index)
    {
        var kind = Path.GetExtension(path) switch { ".mp4" or ".mkv" => MediaKind.Video, ".mp3" => MediaKind.Audio, ".zip" => MediaKind.Manga, _ => MediaKind.Image };
        var full = Path.Combine(folder, path);
        return new WorkSummary(full, "demo", full, WorkUnit.File, kind, Path.GetFileNameWithoutExtension(path), AgeRating.General, false, null, Availability.Online, 1_000_000 + index, date.ToUniversalTime())
        {
            Facts = kind == MediaKind.Image ? [new NameFact(NameFields.ShotAt, date.ToString("s", System.Globalization.CultureInfo.InvariantCulture), "demo")] : [],
        };
    }

    private static WorkRow Row(WorkSummary work)
    {
        var row = new WorkRow(work, "見本", RootState.Online);
        if (work.Kind != MediaKind.Audio)
            row.SetThumbnail(Picture(work.SourcePath));
        return row;
    }

    /// <summary>名前から色と形を決めた、架空の絵。</summary>
    private static BitmapSource Picture(string name)
    {
        var seed = name.Aggregate(17, (h, c) => unchecked(h * 31 + c)) & 0x7FFFFFFF;
        var random = new Random(seed);
        Color[] skies = [Color.FromRgb(0x1F, 0x2F, 0x57), Color.FromRgb(0x8C, 0xC6, 0xD8), Color.FromRgb(0xF0, 0xA3, 0x6B), Color.FromRgb(0xBF, 0xD8, 0xC2), Color.FromRgb(0x4A, 0x3F, 0x5C), Color.FromRgb(0xE9, 0xDC, 0xC9)];
        Color[] hills = [Color.FromRgb(0x2E, 0x4A, 0x7D), Color.FromRgb(0x2F, 0x7E, 0x9B), Color.FromRgb(0x2F, 0x6B, 0x4F), Color.FromRgb(0xA6, 0x5A, 0x3A), Color.FromRgb(0x5B, 0x6E, 0x4F)];
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(new SolidColorBrush(skies[random.Next(skies.Length)]), null, new Rect(0, 0, 320, 220));
            draw.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xFF, 0xE9, 0xB0)), null, new Point(random.Next(40, 280), random.Next(35, 90)), 22, 22);
            for (var i = 0; i < 3; i++)
                draw.DrawEllipse(new SolidColorBrush(hills[random.Next(hills.Length)]), null, new Point(random.Next(0, 320), 230), random.Next(90, 190), random.Next(50, 110));
        }
        var bitmap = new RenderTargetBitmap(320, 220, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
