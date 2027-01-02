using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Api;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Tests;

/// <summary>PC のフォルダーを見る（2026-12-16 ユーザー希望「PCデータを閲覧したい」）：名前で探す・文字のファイル・書庫を本として開く。名前はすべて架空。</summary>
internal static class FolderTests
{
    private static async Task<(Env Env, string Dev, long Root, DevBooks Books)> StartAsync()
    {
        var (shelfDir, books) = (new TempDir(), new DevBooks());
        var e = await Env.StartAsync((_, o) => Env.With(o, shelf: DevShelf.Create(shelfDir.Path, draw: false), books: books));
        var (root, token) = await e.Setup(writable: false);
        return (e, Env.Dev(token), root, books);
    }

    private static void Put(Env e, string rel, byte[]? bytes = null)
    {
        var path = e.Root.Combine(rel.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes ?? []);
    }

    private static List<JsonNode> Lines(Env.Res r) => [.. r.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)];

    /// <summary>鍵付きのコレクションに入れた作品を、端末に保存したものからも消せるように知らせる（2026-12-20）。</summary>
    [Test]
    public static async Task SavedWorksThatWereLockedAreReported()
    {
        await using var e = await Env.StartAsync((_, o) => Env.With(o, locked: ids => [.. ids.Where(id => id == "b")]));
        var (_, token) = await e.Setup(writable: false);
        var ids = new JsonObject { ["ids"] = new JsonArray("a", "b", "c") };
        var r = await e.Send(Env.Dev(token), "POST", "/api/saved/check", ids);
        Check.Seq(r.Json()["locked"]!.AsArray().Select(x => (string)x!), ["b"]);
        Check.Eq((await e.Send("anon", "POST", "/api/saved/check", (JsonNode)ids.DeepClone())).Status, System.Net.HttpStatusCode.Unauthorized);
    }

    [Test]
    public static async Task ListSaysWhatTheScreenCanOpen()
    {
        var (e, dev, root, _) = await StartAsync();
        await using var __ = e;
        foreach (var name in new[] { "a.mp3", "b.zip", "c.txt", "d.jpg", "e.exe", "f.mp4" }) Put(e, name);
        var r = await e.Get(dev, $"/api/list?root={root}");
        Check.Seq(r.Json()["entries"]!.AsArray().Select(x => $"{(string)x!["name"]!}:{(string)x["kind"]!}:{(string?)x["open"]}"),
            ["a.mp3:file:audio", "b.zip:file:book", "c.txt:file:text", "d.jpg:image:", "e.exe:file:", "f.mp4:video:"]);
        Check.Eq((await e.Get(dev, $"/api/file?root={root}&path=a.mp3")).Header("Content-Type"), "audio/mpeg");
    }

    /// <summary>ハードディスクの 1 つのフォルダーに何万枚もあると、撮影日時を全部読むのに何分もかかる。読めた分だけで一覧を返し、残りは裏で読む。</summary>
    [Test]
    public static async Task ListDoesNotWaitForEveryShootingDate()
    {
        var (e, dev, root, _) = await StartAsync();
        await using var __ = e;
        for (var i = 0; i < 200; i++) Put(e, $"写真/{i:000}.jpg");
        Put(e, "写真/壊れた.jpg");
        for (var i = 0; i < 100; i++) Put(e, $"旅行/{i:000}.mp4");
        Put(e, "ほか/1.jpg");
        var dates = e.Server.State.Dates;
        using var gate = new ManualResetEventSlim();
        var read = 0;
        dates.Wait = TimeSpan.FromMilliseconds(900);
        dates.ReadOne = path =>
        {
            if (!path.Contains("ほか", StringComparison.Ordinal) && Interlocked.Increment(ref read) > 64) gate.Wait();
            return path.EndsWith("壊れた.jpg", StringComparison.Ordinal) ? throw new InvalidOperationException("架空の壊れた写真") : new Taken(1_000, TakenSource.ExifWithOffset);
        };
        async Task<(int All, int Dated, int Left)> List(string dir)
        {
            var r = (await e.Get(dev, $"/api/list?root={root}&path={Env.Enc(dir)}")).Json();
            var entries = r["entries"]!.AsArray();
            var left = (int?)r["datesLeft"] ?? 0;
            Check.Eq(entries.Count(x => x!["takenUnread"] is not null), left);
            return (entries.Count, entries.Count(x => x!["taken"] is not null), left);
        }

        try
        {
            var first = await List("写真");
            Check.Eq((first.All, first.Left), (201, 137), "待つのは少しだけ");
            Check.True(first.Dated is 63 or 64);
            Check.Eq((await List("写真")).Left, 137, "読んでいる途中でもう一度開いても、二重には読まない");
            gate.Set();
            await dates.Working;
            Check.Eq(await List("写真"), (201, 200, 0), "残りは裏で読み終えている。壊れた写真があっても開ける");
            Check.Eq(read, 201);

            gate.Reset();
            read = 0;
            Check.Eq(await List("旅行"), (100, 64, 36));
            var before = dates.Working;
            Check.Eq(await List("ほか"), (1, 1, 0), "ほかのフォルダーを開いたら、そちらを先に読む");
            gate.Set();
            await before;
            Check.True(read is > 64 and <= 68, $"前のフォルダーの続きは、裏で読み続けない（{read}）");
            Check.Eq(await List("旅行"), (100, 100, 0), "次に開いたときに、続きから読む");
            Check.Eq(read, 100);
        }
        finally { gate.Set(); }
    }

    [Test]
    public static async Task FindLooksUnderTheOpenFolder_NearestFirst()
    {
        var (e, dev, root, _) = await StartAsync();
        await using var __ = e;
        Put(e, "マンガ/星図の測量士/第1巻.zip");
        Put(e, "マンガ/星図の測量士/第2巻.zip");
        Put(e, "マンガ/灯台守/第1巻.zip");
        Put(e, "音/星図のうた.mp3");
        Put(e, "星図のメモ.txt");
        Put(e, ".hidden/星図.txt");
        Put(e, "ほか/ＳＴＡＲ map.txt");
        async Task<List<string>> Find(string q, string path = "")
        {
            var r = await e.Get(dev, $"/api/find?root={root}&path={Env.Enc(path)}&q={Env.Enc(q)}");
            Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
            var lines = Lines(r);
            Check.True((bool)lines[^1]["end"]!, "最後の印");
            Check.False((bool)lines[^1]["more"]!);
            return [.. lines.Where(l => l["name"] is not null).Select(l => $"{(string)l["dir"]!}|{(string)l["name"]!}")];
        }

        Check.Seq(await Find("星図"), ["|星図のメモ.txt", "マンガ|星図の測量士", "音|星図のうた.mp3"], "近いフォルダーから。隠しフォルダーは見ない");
        Check.Seq(await Find("星図 1巻"), ["マンガ/星図の測量士|第1巻.zip"], "フォルダーの名前と合わせて探せる");
        Check.Seq(await Find("第1巻", "マンガ/灯台守"), ["マンガ/灯台守|第1巻.zip"], "開いているフォルダーの下だけ");
        Check.Seq(await Find("star MAP"), ["ほか|ＳＴＡＲ map.txt"], "全角・半角と大文字・小文字を区別しない");
        Check.Seq(await Find("ない名前"), []);
        Check.Eq((await e.Get(dev, $"/api/find?root={root}&q=%20")).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Get(dev, $"/api/find?root={root}&path=..&q=a")).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Get("anon", $"/api/find?root={root}&q=a")).Status, HttpStatusCode.Unauthorized);
    }

    /// <summary>ジャンクション（管理者でなくても作れるリンク）は、一覧にも検索にも ZIP にも出さない。</summary>
    [Test]
    public static async Task LinksAreNeitherShownNorFollowed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (e, dev, root, _) = await StartAsync();
        await using var __ = e;
        using var outside = new TempDir();
        File.WriteAllText(outside.Combine("外の手紙.txt"), "外");
        Put(e, "旅行/手紙.txt", "中"u8.ToArray());
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{e.Root.Combine("旅行", "つながり")}\" \"{outside.Path}\"") { CreateNoWindow = true, UseShellExecute = false })!) await mklink.WaitForExitAsync();
        Check.True(Directory.Exists(e.Root.Combine("旅行", "つながり")), "ジャンクションを作れた");
        var list = (await e.Get(dev, $"/api/list?root={root}&path={Env.Enc("旅行")}")).Json();
        Check.Seq(list["entries"]!.AsArray().Select(x => (string)x!["name"]!), ["手紙.txt"]);
        var found = Lines(await e.Get(dev, $"/api/find?root={root}&q={Env.Enc("手紙")}"));
        Check.Seq(found.Where(l => l["name"] is not null).Select(l => (string)l["name"]!), ["手紙.txt"]);
        Directory.Delete(e.Root.Combine("旅行", "つながり"));   // 片付けで外の中身を消さないよう、先にリンクだけを外す
        Check.True(File.Exists(outside.Combine("外の手紙.txt")));
    }

    [Test]
    public static async Task FindStopsWhenThereAreTooMany()
    {
        var (e, dev, root, _) = await StartAsync();
        await using var __ = e;
        for (var i = 0; i < FolderApi.MaxFound + 20; i++) Put(e, $"連番/絵{i:0000}.txt");
        var lines = Lines(await e.Get(dev, $"/api/find?root={root}&q=絵"));
        Check.Eq(lines.Count(l => l["name"] is not null), FolderApi.MaxFound);
        Check.True((bool)lines[^1]["more"]!);
    }

    [Test]
    public static async Task TextIsReadInTheUsualEncodings()
    {
        const string Words = "架空のメモ\n2 行目";
        Check.Eq(TextFile.Decode(Encoding.UTF8.GetBytes(Words), false), Words);
        Check.Eq(TextFile.Decode([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Words)], false), Words);
        Check.Eq(TextFile.Decode([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Words)], false), Words);
        Check.Eq(TextFile.Decode(CodePagesEncodingProvider.Instance.GetEncoding(932)!.GetBytes(Words), false), Words, "Shift_JIS");
        Check.Eq(TextFile.Decode([0x50, 0x4B, 3, 4, 0, 0], false), null, "文字のファイルではない");
        var bytes = Encoding.UTF8.GetBytes("あいう");
        for (var keep = 4; keep <= 5; keep++) Check.Eq(TextFile.Decode(bytes.AsSpan(0, keep), true), "あ", "切れた最後の文字は除く");
        Check.Eq(TextFile.Decode("abc"u8, true), "abc");

        var (e, dev, root, _) = await StartAsync();
        await using var __ = e;
        Put(e, "メモ.txt", Encoding.UTF8.GetBytes(Words));
        Put(e, "長い.log", Encoding.ASCII.GetBytes(new string('a', TextFile.MaxBytes + 10)));
        Put(e, "絵.txt", [1, 0, 2]);
        var r = (await e.Get(dev, $"/api/text?root={root}&path={Env.Enc("メモ.txt")}")).Json();
        Check.Eq(((string)r["text"]!, (bool)r["cut"]!), (Words, false));
        var cut = (await e.Get(dev, $"/api/text?root={root}&path={Env.Enc("長い.log")}")).Json();
        Check.Eq((((string)cut["text"]!).Length, (bool)cut["cut"]!), (TextFile.MaxBytes, true));
        Check.Eq((int)(await e.Get(dev, $"/api/text?root={root}&path={Env.Enc("絵.txt")}")).Status, 422);
    }

    [Test]
    public static async Task BooksOpenInTheSameReaderAsTheShelf()
    {
        var (e, dev, root, books) = await StartAsync();
        await using var __ = e;
        DevBooks.Write(e.Root.Combine("マンガ", "灯台の記録 第1巻.zip"), 3);
        DevBooks.Write(e.Root.Combine("マンガ", "灯台の記録 第2巻.zip"), 4);
        DevBooks.Write(e.Root.Combine("マンガ", "関係のない本.zip"), 5);
        DevBooks.Write(e.Root.Combine("マンガ", "棚の本.zip"), 6);
        Put(e, "マンガ/絵のない書庫.zip", [0x50, 0x4B, 5, 6, .. new byte[18]]);
        books.Works[e.Root.Combine("マンガ", "棚の本.zip")] = "w1";
        async Task<string> Open(string name)
        {
            var r = await e.Get(dev, $"/api/book?root={root}&path={Env.Enc("マンガ/" + name)}");
            Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
            return (string)r.Json()["id"]!;
        }
        string Url(string id, string rest = "") => $"/api/shelf/works/{Env.Enc(id)}{rest}";

        Check.Eq(await Open("棚の本.zip"), "w1", "棚にある本は、続きからとしおりを棚と同じにする");
        books.Volumes[e.Root.Combine("マンガ", "関係のない本.zip")] = ("w2", 40);
        var volume = (await e.Get(dev, $"/api/book?root={root}&path={Env.Enc("マンガ/関係のない本.zip")}&volume=1")).Json();
        Check.Eq(((string?)volume["id"], (int?)volume["page"]), ("w2", 40), "1 冊の中の巻は、その作品のそのページから");
        Check.True((await Open("関係のない本.zip")).StartsWith("file.", StringComparison.Ordinal), "volume を付けない前の端末には、今までどおり");
        var id = await Open("灯台の記録 第1巻.zip");
        var work = (await e.Get(dev, Url(id))).Json();
        Check.Eq(((string)work["title"]!, (int)work["pages"]!, work["prev"]), ("灯台の記録 第1巻", 3, null));
        Check.Eq((string)work["next"]!["label"]!, "第2巻", "同じフォルダーの次の巻");
        var next = (await e.Get(dev, Url((string)work["next"]!["id"]!))).Json();
        Check.Eq(((string)next["title"]!, (string)next["prev"]!["id"]!, next["next"]), ("灯台の記録 第2巻", id, null));
        Check.Eq((int)(await e.Get(dev, Url(id, "/pages"))).Json()["count"]!, 3);
        Check.Eq((await e.Get(dev, Url(id, "/pages/2"))).Header("Content-Type"), "image/jpeg");
        Check.Eq((await e.Get(dev, Url(id, "/pages/3"))).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get(dev, (string)work["cover"]!)).Header("Content-Type"), "image/jpeg");
        Check.Eq((await e.Get(dev, Url(await Open("関係のない本.zip")))).Json()["next"], null, "関係のない本へは移らない");
        Check.Eq((await e.Get(dev, Url(await Open("絵のない書庫.zip")))).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Send(dev, "PUT", Url(id, "/progress"), new JsonObject { ["page"] = 1 })).Status, HttpStatusCode.NotFound, "続きからは端末だけが覚える");

        // ID は誰でも作れるので、公開フォルダーの外は開けない
        using var outside = new TempDir();
        DevBooks.Write(outside.Combine("外.zip"), 2);
        string Forged(long r, string rel) => $"file.{r}.0-0.{Convert.ToBase64String(Encoding.UTF8.GetBytes(rel)).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
        Check.Eq((await e.Get(dev, Url(Forged(root, "マンガ/灯台の記録 第1巻.zip")))).Status, HttpStatusCode.OK, "版が古い ID でも、今のファイルを開く");
        foreach (var bad in new[] { Forged(root, $"../{Path.GetFileName(outside.Path)}/外.zip"), Forged(root, outside.Combine("外.zip")), Forged(root + 1, "マンガ/灯台の記録 第1巻.zip"), "file.", "file.x.y.z", $"file.{root}.0-0.!!!" })
            Check.Eq((await e.Get(dev, Url(bad))).Status, HttpStatusCode.NotFound, bad);
        Check.Eq((await e.Get("anon", Url(id))).Status, HttpStatusCode.Unauthorized);
    }
}
