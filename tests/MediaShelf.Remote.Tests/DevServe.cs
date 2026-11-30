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
        if (!Directory.Exists(photos)) await MakeSamplesAsync(photos, scans);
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
        });
        var st = server.State;
        if (st.Db.Roots().Count == 0)
        {
            st.Db.AddRoot("写真", photos, writable: true);
            st.Db.AddRoot("スキャン", scans, writable: false);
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
}
