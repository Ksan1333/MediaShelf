using System.IO;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Diagnostics;

/// <summary>
/// サイトとダウンロードの画面の見本（2026-12-16）: 架空の「届いたもの」の記録と絵。外へは取りに行かない。
/// 絵は番号から決まる色の丸と山だけ（<see cref="DemoComike.Picture"/>）。形は、それぞれのサイトでよくある縦横比にする。
/// </summary>
internal static class DemoArrivals
{
    /// <summary>見本の時刻（水曜日の夜）。何度描いても同じ絵になるように決めておく。</summary>
    public static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 16, 21, 40, 0, DateTimeKind.Local));

    /// <summary>見本の時刻で描くのをやめて、本物の時刻に戻す（テストでは、ほかのテストと同じプロセスで描く）。</summary>
    public static IDisposable RestoreClock() => new ClockGuard();

    private sealed class ClockGuard : IDisposable
    {
        public void Dispose() => DownloadDay.Now = () => DateTimeOffset.Now;
    }

    private static readonly string[] Titles =
    [
        "架空の歌 12", "見本の星", "緑の窓辺", "仮の夕凪", "夜の試作", "仮の空模様", "架空都市の朝", "紫の見本帖", "見本のステージ", "図鑑の例", "試作の海",
        "例の海岸", "窓辺の例文", "朝の架空", "砂丘の見本", "図形の標本", "名のない町 3", "下書きの国", "例文日和", "仮の王国 2", "見本市の午後", "架空書房",
    ];

    private static readonly string[] Route = [Sources.Rule34Video, Sources.Hitomi, Sources.Pawchive];

    /// <summary>日ごとの件数（今日から順に。0 は何も届かなかった日）。</summary>
    private static readonly int[] Counts = [7, 34, 61, 18, 12, 25, 0, 28, 14, 16, 9, 11, 22, 10, 9, 33, 17, 20, 24, 13, 8, 12, 0, 31, 15];

    /// <summary>絵を作る件数（新しいものから。画面に入る分だけ）。</summary>
    private const int Pictures = 70;

    /// <summary>届いたものの記録と絵を入れる。</summary>
    /// <param name="database">集めるの DB。</param>
    /// <param name="folder">集めるのフォルダー（collect）。</param>
    public static void Write(string database, string folder)
    {
        DownloadDay.Now = () => Now;
        var clock = new Clock();
        var store = new Store(database, clock);
        store.SetSetting(SettingKeys.SaveFolder, @"D:\架空の保存先");
        var thumbs = new ThumbnailCache(Path.Combine(folder, "thumbs"));
        var made = 0;
        // 新しい日から絵を作り、記録は古い順に入れる（履歴は入れた順に並ぶ）
        var entries = new List<(DateTimeOffset At, string Source, string Id, string Title)>();
        for (var day = 0; day < Counts.Length; day++)
        {
            for (var i = 0; i < Counts[day]; i++)
            {
                var seed = day * 1000 + i;
                var source = Route[(i * 5 + day) % 7 % 3];
                var id = source == Sources.Pawchive ? $"patreon.{100 + i % 9}.{700000 + seed}" : (500000 + seed).ToString();
                var at = Now.Date.AddDays(-day).AddHours(19.5).AddMinutes(i * (day == 0 ? 11 : 150.0 / Counts[day]));
                entries.Add((new DateTimeOffset(at, Now.Offset), source, id, Titles[(i + day * 5) % Titles.Length]));
                if (made++ < Pictures)
                    SavePicture(thumbs, source, id, seed);
            }
        }
        foreach (var (at, source, id, title) in entries.OrderBy(e => e.At))
        {
            clock.At = at;
            store.AddDownloadLog(source, id, title, "https://example.invalid/" + id, $@"D:\架空の保存先\{Sources.DisplayName(source)}\{title}" + (source == Sources.Hitomi ? ".zip" : source == Sources.Pawchive ? ".jpg" : ".mp4"));
        }
        // 動画の長さ・ページ数（本物では、サイトの一覧か、保存したファイルから分かる）
        store.Import(entries.Where(e => e.Source != Sources.Pawchive).Select(e => new CandidateInput
        {
            Source = e.Source,
            ExternalId = e.Id,
            Title = e.Title,
            DurationSeconds = e.Source == Sources.Rule34Video ? 95 + int.Parse(e.Id) * 37 % 900 : null,
            Pages = e.Source == Sources.Hitomi ? 12 + int.Parse(e.Id) * 7 % 60 : null,
        }));
        clock.At = Now.AddDays(-3);
        store.RecordUnavailable(Sources.YouTube, "def", "架空の動画 消えた回", "https://example.invalid/def", null, "動画が削除されています");
        store.RecordUnavailable(Sources.Pawchive, "patreon.1.3003", "架空の投稿 冬の便り", "https://example.invalid/3003", null, "投稿が見つかりません");
    }

    private const string AllArrived = "全部届いた", Paused = "一時停止", Problems = "取れなかったもの", Nothing = "届いたものなし", Searching = "届いたものを検索", Filtering = "届いたものの絞り込み", Blurred = "届いたもののぼかし";

    /// <summary>ダウンロードの欄の見本の様子（--settings-tab に渡す。渡さなければ、保存している途中）。</summary>
    public static IReadOnlyList<string> Scenes { get; } = [AllArrived, Paused, Problems, Nothing, Searching, Filtering, Blurred];

    /// <summary>サイトの絵をぼかす見本か（ほかの見本は、ぼかさない）。</summary>
    public static bool IsBlurred(string? scene) => scene == Blurred;

    /// <summary>ダウンロードの画面を出す前に、これから届くものを足す。</summary>
    public static void Fill(Store store, DownloadService downloads, string folder, string? scene)
    {
        if (scene == Nothing)
        {
            downloads.ClearHistory();
            downloads.ClearUnavailable();
            return;
        }
        // 今夜届いたものに、かかった時間を付ける（残り時間の見込み）
        foreach (var (job, i) in downloads.Jobs.Where(j => j.State == DownloadState.Completed).Take(Counts[0]).Select((j, i) => (j, i)))
            job.StartedAt = job.CompletedAt - TimeSpan.FromSeconds(70 + i * 9);
        foreach (var job in Jobs(folder))
            downloads.Jobs.Insert(0, job);
        if (scene == Paused)
            downloads.SetPaused(Sources.Rule34Video, true);
        if (scene == Problems)
        {
            // 整理でよく消す作者なので止めたもの（2026-12-30）
            foreach (var (id, title) in new[] { ("patreon.1.1", "架空の投稿 春の道"), ("patreon.1.2", "架空の投稿 とても長い題名のときに、どこで切れるかを見るための見本") })
            {
                var stopped = new DownloadJob(Sources.Pawchive, id, "https://example.invalid/" + id, title);
                stopped.StopFor(Often(Sources.Pawchive));
                stopped.CompletedAt = Now;
                downloads.Jobs.Insert(0, stopped);
            }
        }
    }

    private static AuthorVerdict Often(string source) => new(source, "sample", "架空の作者", 7, 1);

    /// <summary>ダウンロードの画面を、見本の様子にする。</summary>
    public static async Task PoseAsync(DownloadsPage page, DownloadService downloads, string? scene)
    {
        page.Watch();
        if (scene == AllArrived)
        {
            foreach (var job in downloads.Jobs.Where(j => j.IsActive || j.State == DownloadState.Failed).ToList())
            {
                (job.Path, job.CompletedAt, job.Error) = ($@"D:\架空の保存先\{job.Title}.mp4", Now, null);
                job.State = DownloadState.Completed;
            }
        }
        if (scene == Searching)
            page.Search.Text = "見本";
        if (scene == Problems)
            page.ShowProblems(true);
        await page.RefreshAsync();
        if (scene == Searching)
            await page.SearchAsync();
        if (scene == Filtering)
            page.SetSite(Sources.Hitomi);
    }

    /// <summary>これから届くもの（保存中・待機中・取れなかったもの）。絵も作る。</summary>
    public static IEnumerable<DownloadJob> Jobs(string folder)
    {
        var thumbs = new ThumbnailCache(Path.Combine(folder, "thumbs"));
        foreach (var (i, source, percent) in new[] { (7, Sources.Pawchive, 64.0), (8, Sources.Rule34Video, 35), (9, Sources.Hitomi, 12), (10, Sources.Hitomi, -1), (11, Sources.Rule34Video, -1), (12, Sources.Pawchive, -2), (13, Sources.Hitomi, -1), (14, Sources.Rule34Video, -1), (15, Sources.Pawchive, -1) })
        {
            var id = source == Sources.Pawchive ? $"patreon.{100 + i}.{800000 + i}" : (800000 + i).ToString();
            SavePicture(thumbs, source, id, 4000 + i * 7);
            var job = new DownloadJob(source, id, "https://example.invalid/" + id, Titles[i])
            {
                AddedAt = Now.AddMinutes(i - 20),
                State = percent > 0 ? DownloadState.Downloading : percent == -2 ? DownloadState.Failed : DownloadState.Waiting,
                Error = percent == -2 ? "接続が切れました（タイムアウト）" : null,
                Thumbnail = thumbs.TryLoad(source, id),
            };
            if (percent > 0)
                job.SetBytes((long)(percent * 1_000_000), 100_000_000);
            yield return job;
        }
    }

    /// <summary>サイトの一覧に並べる架空の作品（保存中・待機中・保存済みと、もう見たものを混ぜる）。絵も作る。</summary>
    public static List<SiteFound> SiteItems(Store store, DownloadService downloads, string source, int seen)
    {
        var items = new List<SiteFound>();
        for (var i = 0; i < 25; i++)
        {
            var id = source == Sources.Pawchive ? $"patreon.{100 + i}.{900000 + i}" : (900000 + i).ToString();
            items.Add(new SiteFound(id, Sources.CanonicalUrl(source, id), Titles[(i * 7 + 3) % Titles.Length] + (i % 6 == 2 ? "　とても長い題名のときに 2 行で切れるかを見るための見本の作品" : ""), "https://example.invalid/" + id, null, source == Sources.Rule34Video ? $"{(i * 7 + 2) % 23}:{(i * 13 + 5) % 60:00}" : null,
                source == Sources.Rule34Video ? null : i % 5 == 4 ? "架空の作者・もうひとりの架空の作者" : "架空の作者", source == Sources.Hitomi ? 18 + i * 37 % 210 : 0, source == Sources.Rule34Video ? null : Now.AddDays(-i * 9)));
            SavePicture(downloads.Thumbs.Browsing, source, id, 6000 + i * 13);
        }
        store.MarkReviewed(source, items.Skip(25 - seen).Select(i => (i.Id, (string?)i.Url, i.Title)));
        foreach (var (at, state, percent) in new[] { (1, DownloadState.Downloading, 64.0), (2, DownloadState.Waiting, -1), (6, DownloadState.Failed, -1), (8, DownloadState.Stopped, -1) })
        {
            var job = new DownloadJob(source, items[at].Id, items[at].Url, items[at].Title) { AddedAt = Now, State = state };
            if (percent > 0)
                job.SetBytes((long)(percent * 1_000_000), 100_000_000);
            if (state == DownloadState.Stopped)
                job.StopFor(Often(source));
            downloads.Jobs.Add(job);
        }
        return items;
    }

    private static void SavePicture(ThumbnailCache thumbs, string source, string id, int seed)
    {
        var (width, height) = source switch
        {
            Sources.Rule34Video => (640, 360),
            Sources.Hitomi => (400, (seed % 7) switch { 0 => 560, 1 => 590, 2 => 280, 3 => 570, 4 => 400, 5 => 530, _ => 225 }),
            _ => (seed % 5) switch { 0 => (400, 500), 1 => (420, 420), 2 => (600, 420), 3 => (400, 640), _ => (400, 480) },
        };
        var path = thumbs.PathFor(source, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new JpegBitmapEncoder { QualityLevel = 88 };
        encoder.Frames.Add(BitmapFrame.Create(DemoComike.Picture(seed * 47 + 11, width, height, null)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    /// <summary>記録に入れる時刻を決められる時計。</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset At { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => At.ToUniversalTime();
    }
}
