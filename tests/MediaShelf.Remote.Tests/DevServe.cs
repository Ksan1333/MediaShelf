using System.Text.Json.Nodes;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Security;

namespace MediaShelf.Remote.Tests;

/// <summary>
/// 開発用：本物のサーバーを、架空の公開フォルダーとペアリング済みの端末つきで立てる（画面を headless のブラウザーで確かめる）。
/// dotnet run --project tests/MediaShelf.Remote.Tests -- --serve &lt;ポート&gt; &lt;作業フォルダー&gt;
/// 立ち上がると 1 行の JSON（port・token・ownerKey）を出す。ブラウザーは Cookie の ms_token にトークンを入れて開く。
/// </summary>
internal static class DevServe
{
    public static async Task<int> RunAsync(int port, string work)
    {
        Directory.CreateDirectory(work);
        var photos = Path.Combine(work, "写真");
        var scans = Path.Combine(work, "スキャン");
        var drive = Path.Combine(work, "ドライブ");
        if (!Directory.Exists(photos)) await MakeSamplesAsync(photos, scans);
        if (!Directory.Exists(drive)) await MakeDriveAsync(drive, Path.Combine(work, "shelf"));
        var ownerKey = Tokens.NewToken();
        await using var server = RemoteServer.Create(new RemoteOptions
        {
            DataDir = Path.Combine(work, "remote"),
            CacheDir = Path.Combine(work, "cache"),
            OwnerKey = ownerKey,
            Port = port,
            LoopbackOnly = true,
            Version = "0.0.0-dev",
            Shelf = DevShelf.Create(Path.Combine(work, "shelf")),
            Comike = DevComike.Create(Path.Combine(work, "comike")),
            EventGuide = new DevGuide(Path.Combine(work, "guide")),
            Books = new DevBooks(),
        });
        var st = server.State;
        if (st.Db.Roots().Count == 0)
        {
            st.Db.AddRoot("写真", photos, writable: true);
            st.Db.AddRoot("スキャン", scans, writable: false);
            st.Db.AddRoot("架空のドライブ", drive, writable: false);
        }
        var token = Tokens.NewToken();
        st.Db.AddDevice("[端末名]", Tokens.Hash(token));
        await server.StartAsync();
        Console.WriteLine(new JsonObject { ["port"] = server.Port, ["token"] = token, ["ownerKey"] = ownerKey }.ToJsonString());
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
        await done.Task;
        return 0;
    }

    /// <summary>架空の写真・動画（ffmpeg で描いた絵。EXIF の撮影日時を入れる）。</summary>
    private static async Task MakeSamplesAsync(string photos, string scans)
    {
        var trip = Path.Combine(photos, "2026-08 海辺の旅");
        Directory.CreateDirectory(Path.Combine(trip, "連写"));
        Directory.CreateDirectory(Path.Combine(photos, "スマホから"));
        Directory.CreateDirectory(Path.Combine(scans, "説明書"));
        var ff = Samples.Ffmpeg;
        string[] colors = ["0x5B8DB8", "0xD98E5A", "0x6BAA75", "0xB57BB0", "0xC9A23F", "0x4F9C9C", "0xC76B6B", "0x7C83C9"];
        for (var i = 1; i <= 12; i++)
        {
            var name = $"IMG_{2100 + i:0000}.JPG";
            var p = Path.Combine(trip, name);
            byte[] jpg;
            if (ff is not null)
            {
                var tmp = p + ".tmp.jpg";
                await Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", $"color=c={colors[i % colors.Length]}:s=1200x900", "-vf", "drawbox=x=780:y=120:w=200:h=200:color=white@0.6:t=fill,drawbox=x=0:y=600:w=1200:h=300:color=black@0.15:t=fill", "-frames:v", "1", "-q:v", "4", tmp], TimeSpan.FromSeconds(30));
                var raw = File.ReadAllBytes(tmp);
                File.Delete(tmp);
                var tiff = Samples.Tiff($"2026:08:{10 + i / 4:00} {9 + i:00}:15:00", "+09:00");
                var len = (ushort)(2 + 6 + tiff.Length);
                jpg = [.. raw[..2], 0xFF, 0xE1, (byte)(len >> 8), (byte)len, .. "Exif\0\0"u8.ToArray(), .. tiff, .. raw[2..]];
            }
            else jpg = Samples.JpegWithExif($"2026:08:{10 + i / 4:00} {9 + i:00}:15:00", "+09:00");
            File.WriteAllBytes(p, jpg);
            FileTimes.Write(p, null, DateTimeOffset.Parse($"2026-08-{10 + i / 4:00}T{9 + i:00}:20:00+09:00", System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds());
        }
        for (var i = 1; i <= 3; i++) File.WriteAllBytes(Path.Combine(trip, "連写", $"BURST_{i}.JPG"), Samples.JpegWithExif("2026:08:12 15:00:00", "+09:00"));
        if (ff is not null)
            await Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", "testsrc=size=640x360:rate=24:duration=3", "-pix_fmt", "yuv420p", Path.Combine(trip, "IMG_2120.MOV.mp4")], TimeSpan.FromSeconds(60));
        File.WriteAllText(Path.Combine(photos, "撮り方のメモ.txt"), "架空のメモです。\n");
        File.WriteAllText(Path.Combine(scans, "説明書", "電気ケトル.txt"), "架空の説明書です。\n");
    }

    /// <summary>いろいろな種類のファイルがまざったドライブの見本（漫画の書庫・音声・文字・開けないもの・深いフォルダー・たくさんの絵）。</summary>
    private static async Task MakeDriveAsync(string drive, string shelf)
    {
        byte[][] pages = [.. Enumerable.Range(0, 6).Select(i => Path.Combine(shelf, $"page{i}.jpg")).Where(File.Exists).Select(File.ReadAllBytes)];
        void Book(string rel, int count) => DevBooks.Write(Path.Combine(drive, rel), count, pages.Length == 0 ? null : i => pages[i % pages.Length]);
        Book(@"マンガ\灯台工房\灯台の記録 第1巻.zip", 12);
        Book(@"マンガ\灯台工房\灯台の記録 第2巻.zip", 14);
        Book(@"マンガ\灯台工房\灯台の記録 第3巻.zip", 9);
        Book(@"マンガ\月面書房\第七書架の司書 設定画集（架空のとても長い名前の本・特装版）.zip", 20);
        var voice = Path.Combine(drive, "音", "波の音と灯台");
        Directory.CreateDirectory(voice);
        if (Samples.Ffmpeg is { } ff)
        {
            foreach (var (name, hz, seconds) in new[] { ("01 はじめに.mp3", 330, 8), ("02 夜の海.mp3", 262, 20), ("03 朝のひかり.mp3", 392, 12) })
                await Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", $"sine=frequency={hz}:duration={seconds}", "-q:a", "9", Path.Combine(voice, name)], TimeSpan.FromSeconds(60));
            await Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", "color=c=0x4F6D8C:s=600x600", "-frames:v", "1", Path.Combine(voice, "ジャケット.jpg")], TimeSpan.FromSeconds(30));
            Directory.CreateDirectory(Path.Combine(drive, "動画"));
            await Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", "testsrc=size=640x360:rate=24:duration=4", "-pix_fmt", "yuv420p", Path.Combine(drive, "動画", "試し撮り.mkv")], TimeSpan.FromSeconds(60));
        }
        File.WriteAllText(Path.Combine(voice, "台本.txt"), string.Join("\n", Enumerable.Range(1, 60).Select(i => $"{i}. 架空の台本の {i} 行目です。波の音が聞こえます。")));
        File.WriteAllText(Path.Combine(drive, "読んでね.txt"), "架空のドライブの見本です。\n");
        File.WriteAllBytes(Path.Combine(drive, "道具.exe"), [0x4D, 0x5A, 0, 0]);
        // たくさんの絵があるフォルダー（一覧の重さを見る）
        var many = Directory.CreateDirectory(Path.Combine(drive, "素材", "連番")).FullName;
        for (var i = 1; i <= 3000; i++) File.WriteAllBytes(Path.Combine(many, $"sozai_{i:0000}.jpg"), Samples.TinyJpeg);
        for (var i = 1; i <= 60; i++) Directory.CreateDirectory(Path.Combine(drive, "素材", $"架空の素材集 {i:00}", "中身"));
    }
}
