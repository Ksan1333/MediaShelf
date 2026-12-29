using System.IO.Compression;
using System.Net;
using MediaShelf.Remote.Api;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Media;
using MediaShelf.Remote.Security;

namespace MediaShelf.Remote.Tests;

/// <summary>MediaRelay の paths・pairing・db・media・filetimes・zipper・thumbs・lite・net・settings のテストを写したもの。</summary>
internal static class CoreTests
{
    private static readonly TimeZoneInfo Jst = TimeZoneInfo.CreateCustomTimeZone("JST", TimeSpan.FromHours(9), "JST", "JST");

    // ---- パス ----

    [Test]
    public static void SameOrNumberedNames()
    {
        Check.True(RemotePaths.IsSameOrNumbered("a.jpg", "a.jpg"));
        Check.True(RemotePaths.IsSameOrNumbered("A.JPG", "a.jpg"));
        Check.True(RemotePaths.IsSameOrNumbered("a (2).jpg", "a.jpg"));
        Check.True(RemotePaths.IsSameOrNumbered("a (13).jpg", "a.jpg"));
        Check.True(RemotePaths.IsSameOrNumbered("写真 (2)", "写真"));
        Check.False(RemotePaths.IsSameOrNumbered("b.jpg", "a.jpg"));
        Check.False(RemotePaths.IsSameOrNumbered("a (2).png", "a.jpg"));
        Check.False(RemotePaths.IsSameOrNumbered("a ().jpg", "a.jpg"));
        Check.False(RemotePaths.IsSameOrNumbered("a (x).jpg", "a.jpg"));
        Check.False(RemotePaths.IsSameOrNumbered("ab.jpg", "a.jpg"));
    }

    [Test]
    public static void RejectsDangerousSegments()
    {
        foreach (var bad in new[] { "..", ".", "", "a:b", "a\\b", "CON", "con.txt", "LPT1", "x.", "x ", "a*b", ".mediashelf-uploads", ".mediarelay-uploads", "a\u0001" })
            Check.False(RemotePaths.IsValidSegment(bad), $"{bad} は断るべき");
        foreach (var good in new[] { "写真", "2026", "IMG_0001.JPG", ".hidden", "a b", "console" })
            Check.True(RemotePaths.IsValidSegment(good), $"{good} は通すべき");
        Check.Throws<RemotePathException>(() => RemotePaths.Segments("a/../b"));
        Check.Throws<RemotePathException>(() => RemotePaths.Segments("/a"));
        Check.Throws<RemotePathException>(() => RemotePaths.Segments("a//b"));
        Check.Eq(RemotePaths.Segments("").Length, 0);
    }

    [Test]
    public static void ResolveStaysInsideRoot()
    {
        using var t = new TempDir();
        var root = t.Combine("root");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllBytes(Path.Combine(root, "sub", "a.jpg"), [1]);
        File.WriteAllBytes(t.Combine("secret.txt"), [1]);
        RemotePaths.ResolveExisting(root, "sub/a.jpg");
        Check.Eq(Check.Throws<RemotePathException>(() => RemotePaths.ResolveExisting(root, "sub/none.jpg")).Kind, PathErrorKind.NotFound);
        if (!OperatingSystem.IsWindows())
        {
            File.CreateSymbolicLink(Path.Combine(root, "link.txt"), t.Combine("secret.txt"));
            Check.Eq(Check.Throws<RemotePathException>(() => RemotePaths.ResolveExisting(root, "link.txt")).Kind, PathErrorKind.Outside);
            Directory.CreateSymbolicLink(Path.Combine(root, "outdir"), t.Path);
            Check.Eq(Check.Throws<RemotePathException>(() => RemotePaths.ResolveExisting(root, "outdir/secret.txt")).Kind, PathErrorKind.Outside);
        }
    }

    [Test]
    public static void SanitizesNamesWithoutLosingExtension()
    {
        Check.Eq(RemotePaths.SanitizeName("a:b?.jpg"), "a_b_.jpg");
        Check.Eq(RemotePaths.SanitizeName("CON.jpg"), "_CON.jpg");
        Check.Eq(RemotePaths.SanitizeName("  photo.jpg.  "), "photo.jpg");
        Check.Eq(RemotePaths.SanitizeName(""), "file");
        var s = RemotePaths.SanitizeName(new string('あ', 300) + ".jpg");
        Check.True(s.EndsWith(".jpg", StringComparison.Ordinal));
        Check.Eq(s.EnumerateRunes().Count(), 180);
    }

    [Test]
    public static void UniquePathAddsNumbers()
    {
        using var t = new TempDir();
        Check.Eq(RemotePaths.UniquePath(t.Path, "a.jpg"), t.Combine("a.jpg"));
        File.WriteAllBytes(t.Combine("a.jpg"), [1]);
        Check.Eq(RemotePaths.UniquePath(t.Path, "a.jpg"), t.Combine("a (2).jpg"));
        File.WriteAllBytes(t.Combine("a (2).jpg"), [1]);
        Check.Eq(RemotePaths.UniquePath(t.Path, "a.jpg"), t.Combine("a (3).jpg"));
    }

    // ---- ペアリング・つないでよい相手 ----

    [Test]
    public static void PairingCodeWorksOnce()
    {
        var p = new Pairing();
        Check.Eq(p.Check("123456").Kind, PairCheckKind.NoCode);
        var (code, _) = p.NewCode();
        Check.Eq(code.Length, 6);
        Check.Eq(p.Check($"{code[..3]} {code[3..]}").Kind, PairCheckKind.Ok);
        Check.Eq(p.Check(code).Kind, PairCheckKind.NoCode);
    }

    [Test]
    public static void PairingLocksAfterTooManyMistakes()
    {
        var p = new Pairing();
        var (code, _) = p.NewCode();
        var wrong = code == "000000" ? "111111" : "000000";
        for (var left = Pairing.MaxAttempts - 1; left >= 1; left--) Check.Eq(p.Check(wrong), new PairCheck(PairCheckKind.Wrong, left));
        Check.Eq(p.Check(wrong).Kind, PairCheckKind.Locked);
        Check.Eq(p.Check(code).Kind, PairCheckKind.Locked);
        Check.Eq(p.Current(), null);
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T00:00:00Z", global::System.Globalization.CultureInfo.InvariantCulture);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public static void PairingCodeExpires()
    {
        var clock = new FakeClock();
        var p = new Pairing(clock);
        var (code, _) = p.NewCode();
        clock.Now += TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
        Check.Eq(p.Current(), null);
        Check.Eq(p.Check(code).Kind, PairCheckKind.Expired);
    }

    [Test]
    public static void TokensAndHashes()
    {
        var t = Tokens.NewToken();
        Check.Eq(t.Length, 43);
        Check.Eq(Tokens.Hash(t).Length, 64);
        Check.True(Tokens.NewToken() != t);
        Check.True(Tokens.FixedTimeEquals("abc", "abc"));
        Check.False(Tokens.FixedTimeEquals("abc", "abd"));
        Check.False(Tokens.FixedTimeEquals("abc", "ab"));
    }

    [Test]
    public static void LanAndTailscalePeersAreAllowed()
    {
        foreach (var ok in new[] { "127.0.0.1", "192.168.1.20", "10.0.0.5", "172.16.3.4", "169.254.1.1", "::1", "fe80::1", "fd00::1", "::ffff:192.168.1.2" })
        {
            Check.True(PeerRules.IsAllowed(IPAddress.Parse(ok)), ok);
            Check.True(PeerRules.IsLan(IPAddress.Parse(ok)), ok);
        }
        foreach (var ts in new[] { "100.64.0.1", "100.101.102.103", "100.127.255.254", "fd7a:115c:a1e0::1", "::ffff:100.100.1.1" })
        {
            Check.True(PeerRules.IsAllowed(IPAddress.Parse(ts)), ts);
            Check.True(PeerRules.IsTailscale(IPAddress.Parse(ts)), ts);
            Check.False(PeerRules.IsLan(IPAddress.Parse(ts)), $"Tailscale は LAN ではない: {ts}");
        }
        foreach (var ng in new[] { "8.8.8.8", "100.63.255.255", "100.128.0.1", "172.32.0.1", "2001:db8::1", "::ffff:8.8.8.8" })
            Check.False(PeerRules.IsAllowed(IPAddress.Parse(ng)), ng);
        Check.False(PeerRules.IsTailscale(IPAddress.Parse("192.168.1.2")));
        Check.False(PeerRules.IsTailscale(IPAddress.Parse("fd00::1")));
    }

    [Test]
    public static async Task TailscaleRoutesDecideHomeOrAway()
    {
        const string Json = """
            {"Self":{"TailscaleIPs":["100.64.0.1"]},
             "Peer":{
               "nodekey:a":{"TailscaleIPs":["100.101.1.1","fd7a:115c:a1e0::11"],"CurAddr":"192.168.1.23:41641","Online":true},
               "nodekey:b":{"TailscaleIPs":["100.101.1.2"],"CurAddr":"","Relay":"tok"},
               "nodekey:c":{"TailscaleIPs":["100.101.1.3"],"CurAddr":"203.0.113.9:41641"},
               "nodekey:d":{"TailscaleIPs":["100.101.1.4"],"CurAddr":"[fe80::1]:41641"}}}
            """;
        var calls = 0;
        var places = new TailscalePlaces(() => { calls++; return Task.FromResult<string?>(Json); });
        Check.Eq(await places.PlaceOfAsync(IPAddress.Parse("100.101.1.1")), "home", "家の LAN の直接の経路");
        Check.Eq(await places.PlaceOfAsync(IPAddress.Parse("fd7a:115c:a1e0::11")), "home");
        Check.Eq(await places.PlaceOfAsync(IPAddress.Parse("100.101.1.2")), "away", "中継（DERP）");
        Check.Eq(await places.PlaceOfAsync(IPAddress.Parse("100.101.1.3")), "away", "外の回線の直接の経路");
        Check.Eq(await places.PlaceOfAsync(IPAddress.Parse("100.101.1.4")), "home");
        Check.Eq(await places.PlaceOfAsync(IPAddress.Parse("100.101.9.9")), "away", "知らない端末");
        Check.Eq(calls, 1, "30 秒は覚えた答えを使う");
        // 家にいても、つなぎ始めは中継を通る：外出先という答えは長く覚えない
        var time = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Utc);
        var (asked, direct) = (0, false);
        var waking = new TailscalePlaces(() => { asked++; return Task.FromResult<string?>("""{"Peer":{"a":{"TailscaleIPs":["100.101.1.1"],"CurAddr":"@"}}}""".Replace("@", direct ? "192.168.1.20:41641" : "")); }, () => time);
        Check.Eq(await waking.PlaceOfAsync(IPAddress.Parse("100.101.1.1")), "away");
        direct = true;
        Check.Eq((await waking.PlaceOfAsync(IPAddress.Parse("100.101.1.1")), asked), ("away", 1), "続けて聞かれても、2 秒は調べ直さない");
        time = time.AddSeconds(2.5);
        Check.Eq((await waking.PlaceOfAsync(IPAddress.Parse("100.101.1.1")), asked), ("home", 2), "直接の経路が決まったら家");
        time = time.AddSeconds(20);
        Check.Eq((await waking.PlaceOfAsync(IPAddress.Parse("100.101.1.1")), asked), ("home", 2), "家という答えは 30 秒使う");
        var none = new TailscalePlaces(() => Task.FromResult<string?>(null));
        Check.Eq(await none.PlaceOfAsync(IPAddress.Parse("100.101.1.1")), "away", "CLI がなければ外出先とみなす");
    }

    // ---- DB ----

    [Test]
    public static void RootsDevicesAndCache()
    {
        using var db = RemoteDb.OpenInMemory();
        var id = db.AddRoot("写真", "/data/photos", true);
        Check.Eq(db.Roots().Count, 1);
        Check.True(db.UpdateRoot(id, "写真2", false));
        var r = db.Root(id)!;
        Check.Eq((r.Name, r.Writable), ("写真2", false));
        var dev = db.AddDevice("[端末名]", "hash1");
        Check.True(db.DeviceByToken("hash1") is not null);
        db.SetDeviceRevoked(dev, true);
        Check.True(db.DeviceByToken("hash1") is null);
        var row = new CacheRow(10, 20, 30, "exif", null);
        db.PutCache(id, "a/b.jpg", row);
        Check.Eq(db.Cache(id, "a/b.jpg"), row);
        var row2 = row with { Sha256 = "ff" };
        db.PutCache(id, "a/b.jpg", row2);
        Check.Eq(db.Cache(id, "a/b.jpg"), row2);
        db.PutCache(id, [("a/c.jpg", row), ("a/b.jpg", row)]);
        Check.Eq((db.Cache(id, "a/b.jpg"), db.Cache(id, "a/c.jpg")), (row, row));
        db.RemoveRoot(id);
        Check.True(db.Cache(id, "a/b.jpg") is null);
    }

    [Test]
    public static void CacheIsPrunedOldestFirst()
    {
        using var db = RemoteDb.OpenInMemory();
        var row = new CacheRow(1, 2, null, null, null);
        for (var i = 0; i < 5; i++) db.PutCache(1, $"{i}.jpg", row);
        Check.Eq(db.PruneCache(10), 0);
        Check.Eq(db.PruneCache(3), 2);
        Check.True(db.Cache(1, "0.jpg") is null);
        Check.True(db.Cache(1, "1.jpg") is null);
        Check.True(db.Cache(1, "4.jpg") is not null);
    }

    [Test]
    public static void HistoryIsNewestFirst()
    {
        using var db = RemoteDb.OpenInMemory();
        foreach (var name in new[] { "1.jpg", "2.jpg" }) db.AddHistory(new NewHistory(1, "[端末名]", "up", name, null, null, "saved", null));
        Check.Eq(db.History(10)[0].Name, "2.jpg");
    }

    [Test]
    public static void DbOnDiskKeepsData()
    {
        using var t = new TempDir();
        var p = t.Combine("remote.db");
        using (var db = RemoteDb.Open(p)) db.AddRoot("写真", "/x", false);
        using (var db = RemoteDb.Open(p)) Check.Eq(db.Roots()[0].Name, "写真");
        Check.True(SqliteConnection.Version >= 3_008_000, $"SQLite の版 {SqliteConnection.Version}");
    }

    // ---- 撮影日時 ----

    [Test]
    public static void KindsAndMime()
    {
        Check.Eq(MediaInfo.KindOf("A.JPG"), MediaKind.Image);
        Check.Eq(MediaInfo.KindOf("b.heic"), MediaKind.Image);
        Check.Eq(MediaInfo.KindOf("c.mp4"), MediaKind.Video);
        Check.Eq(MediaInfo.KindOf("d.txt"), MediaKind.File);
        Check.Eq(MediaInfo.MimeOf("e.HEIC"), "image/heic");
        Check.True(MediaInfo.NeedsConversion("x.heic"));
        Check.False(MediaInfo.NeedsConversion("x.jpg"));
    }

    private static Taken? TakenOf(string name, byte[] bytes)
    {
        using var t = new TempDir();
        var p = t.Combine(name);
        File.WriteAllBytes(p, bytes);
        return MediaInfo.ReadTaken(p, Jst);
    }

    [Test]
    public static void ExifWithOffset()
    {
        var t = TakenOf("a.jpg", Samples.JpegWithExif("2026:11:18 21:52:03", "+01:00"))!.Value;
        Check.Eq(t.Source, TakenSource.ExifWithOffset);
        Check.Eq(DateTimeOffset.FromUnixTimeMilliseconds(t.AtMs).ToString("u"), "2026-11-18 20:52:03Z");
    }

    [Test]
    public static void ExifWithoutOffsetUsesLocal()
    {
        var t = TakenOf("a.jpg", Samples.JpegWithExif("2026:11:18 21:52:03", null))!.Value;
        Check.Eq(t.Source, TakenSource.ExifAssumedLocal);
        Check.Eq(DateTimeOffset.FromUnixTimeMilliseconds(t.AtMs).ToString("u"), "2026-11-18 12:52:03Z");
    }

    [Test]
    public static void ExifInHeicPngWebpAndTiff()
    {
        const string Want = "2024-05-01 01:00:00Z";
        foreach (var (name, bytes) in new[]
        {
            ("a.heic", Samples.HeicWithExif("2024:05:01 10:00:00", "+09:00")),
            ("a.png", Samples.PngWithExif("2024:05:01 10:00:00", "+09:00")),
            ("a.webp", Samples.WebpWithExif("2024:05:01 10:00:00", "+09:00")),
            ("a.tif", Samples.Tiff("2024:05:01 10:00:00", "+09:00")),
        })
        {
            var t = TakenOf(name, bytes);
            Check.True(t is not null, $"{name} の日時を読めない");
            Check.Eq(DateTimeOffset.FromUnixTimeMilliseconds(t!.Value.AtMs).ToString("u"), Want, name);
        }
    }

    [Test]
    public static void NoExifMeansNone()
    {
        Check.Eq(TakenOf("a.jpg", Samples.TinyJpeg), null);
        Check.Eq(TakenOf("broken.heic", "not really heic at all"u8.ToArray()), null);
        Check.Eq(TakenOf("empty.jpg", []), null);
    }

    [Test]
    public static void Mp4CreationTime()
    {
        var t = TakenOf("v.mp4", Samples.Mp4WithCreated(1_795_006_323))!.Value;
        Check.Eq(t.Source, TakenSource.QuickTime);
        Check.Eq(t.AtMs, 1_795_006_323_000L);
        // mvhd に 0（日時なし）を書く機種がある
        var bytes = Samples.Mp4WithCreated(0);
        var n = bytes.Length;
        Array.Clear(bytes, n - 96, 4);
        Check.Eq(TakenOf("z.mp4", bytes), null);
    }

    // ---- 日時の読み書き ----

    [Test]
    public static void WindowsTicksMatchKnownValues()
    {
        Check.Eq(FileTimes.WindowsTicks(0), 116_444_736_000_000_000UL);
        Check.Eq(FileTimes.WindowsTicks(1_795_006_323_500), 1_795_006_323_500UL * 10_000 + 116_444_736_000_000_000UL);
    }

    [Test]
    public static void ModifiedRoundTrips()
    {
        using var t = new TempDir();
        var f = t.Combine("a.bin");
        File.WriteAllBytes(f, [1]);
        FileTimes.Write(f, 1_600_000_000_000, 1_600_000_123_000);
        Check.Eq(FileTimes.Read(f).Modified, 1_600_000_123_000L);
        if (FileTimes.CanWriteCreated) Check.Eq(FileTimes.Read(f).Created, 1_600_000_000_000L);
    }

    // ---- ZIP ----

    [Test]
    public static async Task ZipWritesFilesWithTimes()
    {
        using var t = new TempDir();
        var a = t.Combine("a.jpg");
        File.WriteAllBytes(a, "AAAA"u8.ToArray());
        var b = t.Combine("b.bin");
        File.WriteAllBytes(b, Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray());
        var items = new[]
        {
            new ZipItem(a, "a.jpg", 1_795_006_323_000, 1_700_000_000_000),
            new ZipItem(a, "a.jpg", 1_795_006_323_000, null),
            new ZipItem(b, "旅行/b.bin", 1_700_000_000_000, null),
        };
        var ms = new MemoryStream();
        var written = await ZipStreamWriter.WriteAsync(items, ms);
        Check.Eq(written, ms.Length);
        ms.Position = 0;
        using var z = new ZipArchive(ms, ZipArchiveMode.Read);
        Check.Seq(z.Entries.Select(e => e.FullName), ["a.jpg", "a (2).jpg", "旅行/b.bin"]);
        var e0 = z.Entries[0];
        var local = DateTimeOffset.FromUnixTimeMilliseconds(1_795_006_323_000).ToLocalTime();
        Check.Eq((e0.LastWriteTime.Year, e0.LastWriteTime.Month, e0.LastWriteTime.Day, e0.LastWriteTime.Hour, e0.LastWriteTime.Minute),
            (local.Year, local.Month, local.Day, local.Hour, local.Minute));
        using (var s = z.Entries[2].Open())
        {
            var back = new MemoryStream();
            s.CopyTo(back);
            Check.True(back.ToArray().SequenceEqual(File.ReadAllBytes(b)), "中身が同じ");
        }
        Check.Eq(z.Entries[2].Crc32, CrcOf(File.ReadAllBytes(b)));
        // NTFS の日時欄（作成日時）が入っている
        var raw = ms.ToArray();
        Check.True(IndexOf(raw, [0x0a, 0x00, 0x20, 0x00]) > 0, "NTFS の日時欄");
    }

    private static uint CrcOf(byte[] b)
    {
        var c = new Crc32();
        c.Append(b);
        return c.Value;
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= hay.Length; i++)
            if (hay.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    [Test]
    public static void Crc32KnownValue() => Check.Eq(CrcOf("123456789"u8.ToArray()), 0xCBF43926u);

    // ---- サムネイル・低画質版 ----

    [Test]
    public static void JpegQualityMapsToFfmpegQscale()
    {
        Check.Eq(Thumbs.FfmpegQscale(Thumbs.DefaultQuality), 4, "前の版と同じ");
        Check.Eq(Thumbs.FfmpegQscale(70), 7);
        Check.Eq(Thumbs.FfmpegQscale(100), 2);
        Check.Eq(Thumbs.FfmpegQscale(1), 22);
    }

    [Test]
    public static async Task MakesAndReusesAThumbnail()
    {
        if (Samples.Ffmpeg is null) { Console.WriteLine("    （ffmpeg がないので確かめない）"); return; }
        using var t = new TempDir();
        var src = t.Combine("big.jpg");
        File.WriteAllBytes(src, (await Samples.NoisyJpegAsync(1200, 800))!);
        var thumbs = new Thumbs(t.Combine("thumbs"));
        var outPath = await thumbs.GetAsync(src, 320, Thumbs.DefaultQuality, Samples.Ffmpeg);
        Check.Eq(Samples.JpegSize(File.ReadAllBytes(outPath)), (320, 213));
        Check.Eq(await thumbs.GetAsync(src, 320, Thumbs.DefaultQuality, Samples.Ffmpeg), outPath);
        var rough = await thumbs.GetAsync(src, 320, 60, Samples.Ffmpeg);
        Check.True(rough != outPath);
        Check.True(new FileInfo(rough).Length <= new FileInfo(outPath).Length);
    }

    [Test]
    public static async Task HeicWithoutFfmpegIsAnError()
    {
        using var t = new TempDir();
        var src = t.Combine("a.heic");
        File.WriteAllBytes(src, "not really heic"u8.ToArray());
        var thumbs = new Thumbs(t.Combine("thumbs"));
        try
        {
            await thumbs.GetAsync(src, 320, Thumbs.DefaultQuality, null);
            throw new AssertFailed("例外が出るはず");
        }
        catch (ThumbnailException) { }
    }

    [Test]
    public static void PruneRemovesLeastRecentlyUsedFirst()
    {
        using var t = new TempDir();
        var dir = t.Combine("thumbs");
        Check.Eq(Thumbs.PruneDir(dir, 10, 5, ".part.jpg"), 0);
        var sub = Path.Combine(dir, "ab");
        Directory.CreateDirectory(sub);
        var baseTime = DateTime.UtcNow - TimeSpan.FromDays(10);
        for (var i = 0; i < 4; i++)
        {
            var p = Path.Combine(sub, $"{i}.jpg");
            File.WriteAllBytes(p, new byte[100]);
            File.SetLastWriteTimeUtc(p, baseTime + TimeSpan.FromMinutes(i));
        }
        var part = Path.Combine(sub, "x.part.jpg");
        File.WriteAllBytes(part, new byte[10]);
        File.SetLastWriteTimeUtc(part, baseTime);
        Thumbs.TouchIfOld(Path.Combine(sub, "0.jpg"));
        Check.Eq(Thumbs.PruneDir(dir, 1000, 300, ".part.jpg"), 1, "上限の中なら作りかけだけ消す");
        Check.False(File.Exists(part));
        Check.Eq(Thumbs.PruneDir(dir, 350, 200, ".part.jpg"), 2);
        Check.True(File.Exists(Path.Combine(sub, "0.jpg")) && File.Exists(Path.Combine(sub, "3.jpg")));
        Check.False(File.Exists(Path.Combine(sub, "1.jpg")) || File.Exists(Path.Combine(sub, "2.jpg")));
    }

    [Test]
    public static void FfmpegOutputIsParsed()
    {
        Check.Eq(LiteVideos.ParseDurationUs("  Duration: 00:01:23.45, start: 0.000000, bitrate: 17000 kb/s"), 83_450_000L);
        Check.Eq(LiteVideos.ParseDurationUs("  Duration: N/A, bitrate: N/A"), null);
        Check.Eq(LiteVideos.ParseDurationUs("Stream #0:0: Video: hevc"), null);
        Check.Eq(LiteVideos.ParseOutTimeUs("out_time_us=1500000"), 1_500_000L);
        Check.Eq(LiteVideos.ParseOutTimeUs("out_time_ms=2000000"), 2_000_000L);
        Check.Eq(LiteVideos.ParseOutTimeUs("out_time_us=N/A"), null);
        Check.Eq(LiteVideos.ParseOutTimeUs("progress=continue"), null);
        Check.Eq(LiteVideos.ParseFrames("frame=0"), 0L);
        Check.Eq(LiteVideos.ParseFrames("frame=42"), 42L);
        Check.Eq(LiteVideos.ParseFrames("fps=0.00"), null);
        Check.Eq(Ffmpeg.ParseVersion("ffmpeg version 7.1-full_build-www.gyan.dev Copyright (c) 2000-2024"), "7.1-full_build-www.gyan.dev");
        Check.Eq(Ffmpeg.ParseVersion("something else"), "something else");
    }

    [Test]
    public static void LiteWithoutFfmpegFailsWithAMessage()
    {
        using var t = new TempDir();
        var src = t.Combine("clip.mp4");
        File.WriteAllBytes(src, "not really a video"u8.ToArray());
        var lite = new LiteVideos(t.Combine("lite"));
        var s = lite.StartOrStatus(src, null);
        Check.True(s is LiteStatus.Failed f && f.Message.Contains("ffmpeg"), $"{s}");
        Check.Eq(lite.ReadyPath(src), null);
    }

    [Test]
    public static async Task MakesALiteVideoWhenFfmpegIsPresent()
    {
        if (Samples.Ffmpeg is not { } ff) { Console.WriteLine("    （ffmpeg がないので確かめない）"); return; }
        using var t = new TempDir();
        var src = t.Combine("tall.mp4");
        var err = await Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", "testsrc=size=1080x1920:rate=30:duration=2", "-f", "lavfi", "-i", "sine=duration=2", "-shortest", "-pix_fmt", "yuv420p", src], TimeSpan.FromSeconds(60));
        if (err is not null) { Console.WriteLine($"    （テスト用の動画を作れない: {err}）"); return; }
        var lite = new LiteVideos(t.Combine("lite"));
        var status = lite.StartOrStatus(src, ff);
        for (var i = 0; i < 600 && status is LiteStatus.Working; i++)
        {
            await Task.Delay(100);
            status = lite.StartOrStatus(src, ff);
        }
        Check.True(status is LiteStatus.Ready { Size: > 0 }, $"{status}");
        var outPath = lite.ReadyPath(src)!;
        var probe = System.Diagnostics.Process.Start(Ffmpeg.Command(ff, ["-hide_banner", "-i", outPath]))!;
        var info = await probe.StandardError.ReadToEndAsync();
        await probe.WaitForExitAsync();
        Check.True(info.Contains("720x1280"), info);
        Check.True(info.Contains("h264"), info);
    }

    /// <summary>wav の軽い版（2026-12-24）: 続けて頼んだ曲を、前の曲をやめずに全部作る。元の 5 分の 1 より小さい M4A になる。</summary>
    [Test]
    public static async Task MakesLiteSoundsWithoutDroppingTheOthers()
    {
        Check.True(LiteSounds.IsFor("a.WAV") && LiteSounds.IsFor("a.flac") && !LiteSounds.IsFor("a.mp3") && !LiteSounds.IsFor("a.mp4"), "wav と flac だけ");
        using var t = new TempDir();
        var broken = t.Combine("broken.wav");
        File.WriteAllBytes(broken, "not a sound"u8.ToArray());
        var lite = new LiteSounds(t.Combine("lite-sounds"));
        Check.True(lite.StartOrStatus(broken, null) is LiteStatus.Failed f && f.Message.Contains("ffmpeg"), "ffmpeg がない");
        if (Samples.Ffmpeg is not { } ff) { Console.WriteLine("    （ffmpeg がないので確かめない）"); return; }
        var tracks = Enumerable.Range(1, 4).Select(i => t.Combine($"{i}.wav")).ToList();
        foreach (var (track, i) in tracks.Select((x, i) => (x, i)))
            Check.Eq(await Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", $"sine=frequency={440 + i}:duration=20:sample_rate=96000", "-ac", "2", "-c:a", "pcm_s24le", track], TimeSpan.FromMinutes(1)), null);
        async Task<LiteStatus> Make(string track)
        {
            var status = lite.StartOrStatus(track, ff);
            for (var i = 0; i < 600 && status is LiteStatus.Working; i++)
            {
                await Task.Delay(50);
                status = lite.StartOrStatus(track, ff);
            }
            return status;
        }
        var made = await Task.WhenAll(tracks.Select(Make));
        Check.True(made.All(s => s is LiteStatus.Ready { Size: > 0 } r && r.Size * 5 < new FileInfo(tracks[0]).Length), string.Join("・", made.Select(s => $"{s}")));
        Check.True(tracks.All(track => lite.ReadyPath(track)!.EndsWith(".m4a", StringComparison.Ordinal)), "できた場所");
        Check.True(await Make(broken) is LiteStatus.Failed, "読めない曲");
        Check.Eq(Directory.GetFiles(lite.Dir, "*.part.m4a", SearchOption.AllDirectories).Length, 0);
        Thumbs.ForgetAll(t.Path, [tracks[0]]); // 鍵をかけた作品のものは消す
        Check.True(lite.ReadyPath(tracks[0]) is null && lite.ReadyPath(tracks[1]) is not null, "消したもの");
    }

    // ---- 設定 ----

    /// <summary>作り直せるものの片付けが、5 つの置き場所のどれにも届く。</summary>
    [Test]
    public static async Task CachesAreTrimmed()
    {
        await using var e = await Env.StartAsync();
        var st = e.Server.State;
        var dirs = new[] { (st.Thumbs.Dir, ".part.jpg"), (ShelfApi.PageSourceDir(st), ".part"), (Path.Combine(st.Options.CacheDir, "lite"), ".part.mp4"), (Path.Combine(st.Options.CacheDir, "lite-sounds"), ".part.m4a") };
        foreach (var (dir, part) in dirs)
        {
            Directory.CreateDirectory(Path.Combine(dir, "ab"));
            foreach (var name in new[] { "古い" + part, "作っている" + part, "できた.jpg" }) File.WriteAllBytes(Path.Combine(dir, "ab", name), [1]);
            foreach (var name in new[] { "古い" + part, "できた.jpg" }) File.SetLastWriteTimeUtc(Path.Combine(dir, "ab", name), DateTime.UtcNow.AddDays(-3));
        }
        Maintenance.TrimCaches(st);
        foreach (var (dir, part) in dirs)
            Check.Seq(Directory.GetFiles(Path.Combine(dir, "ab")).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal), new[] { "できた.jpg", "作っている" + part }.Order(StringComparer.Ordinal), dir);
    }

    /// <summary>同じ絵を同時に頼まれても、どれにも同じ絵を返す（作りかけのファイルを取り合わない）。</summary>
    [Test]
    public static async Task SamePictureAskedTwiceAtOnceIsMadeSafely()
    {
        using var t = new TempDir();
        var src = t.Combine("a.jpg");
        File.WriteAllBytes(src, [1, 2, 3]);
        var thumbs = new Thumbs(t.Combine("thumbs"), new SlowResizer());
        for (var size = 100; size < 110; size++)
        {
            var px = size;
            var paths = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => thumbs.GetAsync(src, px, 82, null))));
            Check.Eq(paths.Distinct().Count(), 1);
            Check.Eq(new FileInfo(paths[0]).Length, SlowResizer.Bytes);
        }
        await using var e = await Env.StartAsync();
        var st = e.Server.State;
        for (var page = 0; page < 20; page++)
        {
            var (key, bytes) = ($"本|1|{page}", new byte[300_000 + page]);
            var paths = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => ShelfApi.Materialize(st, key, bytes))));
            Check.Eq(paths.Distinct().Count(), 1);
            Check.Eq(new FileInfo(paths[0]).Length, bytes.Length);
        }
        Check.Eq(Directory.EnumerateFiles(t.Path, "*.part*", SearchOption.AllDirectories).Concat(Directory.EnumerateFiles(st.Options.CacheDir, "*.part*", SearchOption.AllDirectories)).Count(), 0, "作りかけは残らない");
    }

    private sealed class SlowResizer : IImageResizer
    {
        public const int Bytes = 5000;
        public bool CanRead(string fileName) => true;
        public async Task<bool> TryMakeJpegAsync(string src, string outJpeg, int maxPx, int quality, CancellationToken ct)
        {
            await using var f = new FileStream(outJpeg, FileMode.Create, FileAccess.Write, FileShare.None);
            for (var i = 0; i < 5; i++) { await f.WriteAsync(new byte[Bytes / 5], ct); await Task.Delay(2, ct); }
            return true;
        }
    }

    [Test]
    public static void SettingsRoundTripAndFillMissingKeys()
    {
        using var t = new TempDir();
        var s = new RemoteSettings { Port = 9000, ServerName = "テスト", FfmpegPath = "C:/ff/ffmpeg.exe", Paused = true };
        s.Save(t.Path);
        Check.Eq(RemoteSettings.Load(t.Path), s);
        File.WriteAllText(t.Combine("settings.json"), """{"port": 7000}""");
        var loaded = RemoteSettings.Load(t.Path);
        Check.Eq(loaded.Port, 7000);
        Check.False(loaded.Paused);
        File.WriteAllText(t.Combine("settings.json"), "{broken");
        Check.Eq(RemoteSettings.Load(t.Path).Port, RemoteSettings.DefaultPort);
    }

    [Test]
    public static void DeviceNamesAreCleaned()
    {
        Check.Eq(Api.PairApi.CleanDeviceName("  Galaxy \u0007 S24  "), "Galaxy  S24");
        Check.Eq(Api.PairApi.CleanDeviceName(""), "名前のない端末");
        Check.Eq(Api.PairApi.CleanDeviceName(new string('x', 100)).Length, 40);
    }

    [Test]
    public static void ContentDispositionKeepsJapaneseNames()
    {
        var v = Api.TransferApi.ContentDisposition("attachment", "旅行 1.jpg");
        Check.Eq(v, "attachment; filename=\"__ 1.jpg\"; filename*=UTF-8''%E6%97%85%E8%A1%8C%201.jpg");
    }

    [Test]
    public static void ContentRangeIsParsed()
    {
        Check.Eq(Api.UploadApi.ParseContentRange("bytes 0-9/20"), (0L, 9L, 20L));
        Check.Eq(Api.UploadApi.ParseContentRange("bytes 10-20/20"), null);
        Check.Eq(Api.UploadApi.ParseContentRange("bytes */20"), null);
    }

    [Test]
    public static void SameContentUnderAnotherNameIsNotTreatedAsExisting()
    {
        using var t = new TempDir();
        using var db = RemoteDb.OpenInMemory();
        var body = "same bytes"u8.ToArray();
        File.WriteAllBytes(t.Combine("20250723_212250.jpg"), body);
        var sha = Samples.Sha(body);
        var size = body.Length;
        Check.Eq(Api.UploadApi.FindSame(db, 1, "", t.Path, "20241006_034302.jpg", size, sha, Jst), null);
        Check.Eq(Api.UploadApi.FindSame(db, 1, "", t.Path, "20250723_212250.jpg", size, sha, Jst), "20250723_212250.jpg");
        File.WriteAllBytes(t.Combine("a (2).jpg"), body);
        Check.Eq(Api.UploadApi.FindSame(db, 1, "", t.Path, "a.jpg", size, sha, Jst), "a (2).jpg");
        var other = Samples.Sha("other bytes!"u8.ToArray());
        Check.Eq(Api.UploadApi.FindSame(db, 1, "", t.Path, "20250723_212250.jpg", size, other, Jst), null);
    }

    [Test]
    public static void DriveRootsExceptSystemDriveAreAllowed()
    {
        Check.False(Api.AdminApi.DriveRootAllowed('C', null), "C ドライブは断る");
        Check.False(Api.AdminApi.DriveRootAllowed('c', "D:"), "Windows が D でも C は断る");
        Check.False(Api.AdminApi.DriveRootAllowed('D', "D:"), "Windows の入ったドライブは断る");
        Check.False(Api.AdminApi.DriveRootAllowed('d', " d: "));
        Check.True(Api.AdminApi.DriveRootAllowed('E', "C:"));
        Check.True(Api.AdminApi.DriveRootAllowed('e', null));
        Check.Eq(Api.AdminApi.DriveLetter(@"E:\"), 'E');
        Check.Eq(Api.AdminApi.DriveLetter(@"\\?\e:\写真"), 'E');
        Check.Eq(Api.AdminApi.DriveLetter(@"\\server\share\a"), null);
    }
}
