using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>API を通しで確かめる（本物の Kestrel をループバックで立てる）。MediaRelay の api/tests.rs を写したもの。</summary>
internal sealed class Env : IAsyncDisposable
{
    public const string OwnerKey = "test-owner-key";
    public const string Pc = "127.0.0.1";
    public const string Phone = "192.168.1.50";

    public TempDir Data { get; } = new();
    public TempDir Root { get; } = new();
    public RemoteServer Server { get; }
    public HttpClient Http { get; }
    public string? StatusJson { get; set; }

    private Env(Func<Env, RemoteOptions> options)
    {
        Server = RemoteServer.Create(options(this));
        Http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AutomaticDecompression = DecompressionMethods.None, AllowAutoRedirect = false });
    }

    public static async Task<Env> StartAsync(Func<Env, RemoteOptions, RemoteOptions>? tweak = null)
    {
        var e = new Env(env =>
        {
            var o = new RemoteOptions
            {
                DataDir = Path.Combine(env.Data.Path, "remote"),
                CacheDir = Path.Combine(env.Data.Path, "cache"),
                OwnerKey = OwnerKey,
                Port = 0,
                LoopbackOnly = true,
                Version = "9.9.9-test",
                PeerOverride = ctx => IPAddress.TryParse(ctx.Request.Headers["X-Test-Peer"].ToString(), out var ip) ? ip : null,
                TailscaleStatus = () => Task.FromResult(env.StatusJson),
            };
            return tweak is null ? o : tweak(env, o);
        });
        await e.Server.StartAsync();
        e.Http.BaseAddress = new Uri($"http://127.0.0.1:{e.Server.Port}");
        return e;
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await Server.DisposeAsync();
        Data.Dispose();
        Root.Dispose();
    }

    public sealed record Res(HttpStatusCode Status, HttpResponseHeaders Headers, HttpContentHeaders? ContentHeaders, byte[] Body)
    {
        public JsonNode Json() => JsonNode.Parse(Body) ?? throw new AssertFailed($"JSON ではありません: {Encoding.UTF8.GetString(Body)}");
        public string? Header(string k) => Headers.TryGetValues(k, out var v) ? string.Join(", ", v) : ContentHeaders is not null && ContentHeaders.TryGetValues(k, out var c) ? string.Join(", ", c) : null;
        public string Text => Encoding.UTF8.GetString(Body);
    }

    /// <summary>who：owner・anon・token:…・from:IP・from:IP|token:…</summary>
    public async Task<Res> Call(string who, string method, string uri, HttpContent? content = null, params (string K, string V)[] extra)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), uri) { Content = content };
        var peer = Phone;
        foreach (var part in who.Split('|'))
        {
            if (part == "owner") { peer = Pc; req.Headers.Add("Cookie", $"ms_owner={OwnerKey}"); }
            else if (part.StartsWith("token:", StringComparison.Ordinal)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", part[6..]);
            else if (part.StartsWith("from:", StringComparison.Ordinal)) peer = part[5..];
        }
        req.Headers.Add("X-Test-Peer", peer);
        foreach (var (k, v) in extra)
        {
            if (!req.Headers.TryAddWithoutValidation(k, v)) req.Content!.Headers.TryAddWithoutValidation(k, v);
        }
        using var res = await Http.SendAsync(req);
        var body = await res.Content.ReadAsByteArrayAsync();
        return new Res(res.StatusCode, res.Headers, res.Content.Headers, body);
    }

    public Task<Res> Get(string who, string uri, params (string, string)[] extra) => Call(who, "GET", uri, null, extra);

    public Task<Res> Send(string who, string method, string uri, JsonNode body)
        => Call(who, method, uri, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));

    /// <summary>テストの既定に、棚・コミケモード・本の読み方を足したもの。</summary>
    public static RemoteOptions With(RemoteOptions o, IShelf? shelf = null, IComike? comike = null, IBookFiles? books = null, Func<(bool, bool)>? marks = null, Func<IReadOnlyList<string>, IReadOnlyList<string>>? locked = null, IEventGuide? guide = null) => new()
    {
        DataDir = o.DataDir, CacheDir = o.CacheDir, OwnerKey = o.OwnerKey, Port = o.Port, LoopbackOnly = o.LoopbackOnly, Version = o.Version,
        PeerOverride = o.PeerOverride, TailscaleStatus = o.TailscaleStatus, Shelf = shelf, Comike = comike, Books = books, Marks = marks, LockedWorks = locked, EventGuide = guide,
    };

    public static string Dev(string token) => "token:" + token;

    public static string Enc(string s) => Uri.EscapeDataString(s);

    /// <summary>持ち主が公開フォルダーを足し、端末をペアリングする。戻り値は（公開フォルダーの id, トークン）。</summary>
    public async Task<(long Root, string Token)> Setup(bool writable)
    {
        var r = await Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = Root.Path, ["writable"] = writable });
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        var root = (long)r.Json()["id"]!;
        return (root, await PairDevice());
    }

    public async Task<string> PairDevice(string from = Phone)
    {
        var code = (string)(await Send("owner", "POST", "/api/admin/pair-code", new JsonObject())).Json()["code"]!;
        var r = await Send($"from:{from}", "POST", "/api/pair", new JsonObject { ["code"] = code, ["deviceName"] = "[端末名]" });
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        Check.True(r.Header("Set-Cookie")!.Contains("HttpOnly"));
        return (string)r.Json()["token"]!;
    }

    public async Task<JsonNode> UploadWhole(string who, long root, string dir, string name, byte[] data, long modified, long? taken, int chunk)
    {
        var init = await Send(who, "POST", "/api/upload/init", new JsonObject
        {
            ["root"] = root, ["dir"] = dir, ["name"] = name, ["size"] = data.Length, ["sha256"] = Samples.Sha(data), ["modified"] = modified, ["taken"] = taken,
        });
        Check.Eq(init.Status, HttpStatusCode.OK, init.Text);
        var j = init.Json();
        if ((string?)j["status"] == "exists") return j;
        var id = (string)j["id"]!;
        var offset = (int)(long)j["offset"]!;
        while (offset < data.Length)
        {
            var end = Math.Min(offset + chunk, data.Length);
            var r = await Call(who, "PATCH", $"/api/upload/{id}", new ByteArrayContent(data[offset..end]), ("Content-Range", $"bytes {offset}-{end - 1}/{data.Length}"));
            Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
            offset = (int)(long)r.Json()["offset"]!;
        }
        var done = await Call(who, "POST", $"/api/upload/{id}/complete");
        Check.Eq(done.Status, HttpStatusCode.OK, done.Text);
        return done.Json();
    }
}

internal static class ApiTests
{
    [Test]
    public static async Task OutsideLanAndUnpairedAreRefused()
    {
        await using var e = await Env.StartAsync();
        Check.Eq((await e.Get("from:8.8.8.8", "/api/ping")).Status, HttpStatusCode.Forbidden);
        Check.Eq((await e.Get("from:8.8.8.8", "/")).Status, HttpStatusCode.Forbidden);
        Check.Eq((await e.Get("from:100.128.0.1", "/api/ping")).Status, HttpStatusCode.Forbidden, "100.64.0.0/10 の外");
        Check.Eq((await e.Get("from:100.101.102.103", "/api/ping")).Status, HttpStatusCode.OK, "Tailscale からはつながる");
        Check.Eq((await e.Get("from:100.101.102.103", "/api/roots")).Status, HttpStatusCode.Unauthorized);
        var ping = (await e.Get("anon", "/api/ping")).Json();
        Check.Eq((string?)ping["app"], "MediaShelf");
        Check.True(ping["now"] is not null, "PC の時刻（時計のずれを直すため）");
        Check.Eq((await e.Get("anon", "/api/roots")).Status, HttpStatusCode.Unauthorized);
        Check.Eq((await e.Get(Env.Dev("nope"), "/api/roots")).Status, HttpStatusCode.Unauthorized);
        // 持ち主の Cookie でも、LAN の別の機械からなら持ち主ではない
        var r = await e.Get("anon", "/api/admin/state", ("Cookie", $"ms_owner={Env.OwnerKey}"));
        Check.Eq(r.Status, HttpStatusCode.Forbidden);
        Check.Eq((await e.Get("owner", "/api/admin/state")).Status, HttpStatusCode.OK);
        // 画面は鍵なしで返す（中で /api/me を見てペアリングの画面を出す）
        var page = await e.Get("anon", "/");
        Check.Eq(page.Status, HttpStatusCode.OK);
        Check.True(page.Header("Content-Security-Policy")!.Contains("default-src 'self'"));
        Check.True(page.Text.Contains("MediaShelf Go"), "埋め込んだ画面");
        Check.Eq((await e.Get("anon", "/gallery")).Status, HttpStatusCode.OK, "拡張子のない道は index.html");
        var script = await e.Get("anon", "/js/main.js");
        Check.Eq(script.Header("Content-Type"), "text/javascript; charset=utf-8");
        // 端末は画面のファイルを 1 つずつ確かめず、sw.js が変わったときに、1 つにまとめた shell.js で入れ直す：版の印が入り、部品がどれも、PC から直に返すものと同じ中身で入っていること
        var marks = System.Text.RegularExpressions.Regex.Matches((await e.Get("anon", "/sw.js")).Text, @"'(js/box\.js|shell\.js)\?v=([0-9a-f]{16})'");
        Check.Eq(marks.Count, 2, "版の印");
        var bundle = await e.Get("anon", $"/shell.js?v={marks[0].Groups[2].Value}");
        Check.Eq((bundle.Header("Content-Type"), bundle.Header("Cache-Control")), ("text/javascript; charset=utf-8", "max-age=31536000, immutable"));
        Check.Eq((await e.Get("anon", "/shell.js?v=kakuu")).Header("Cache-Control"), "no-cache", "ほかの版の印では、覚えさせない");
        const string start = "self.msgoShell = ";
        Check.True(bundle.Text.StartsWith(start, StringComparison.Ordinal), "まとめたものの形");
        var files = JsonNode.Parse(bundle.Text[start.Length..].TrimEnd().TrimEnd(';'))!.AsObject();
        Check.Eq((string?)files["index.html"]!["text"], page.Text);
        Check.Eq((string?)files["index.html"]!["head"]!["Content-Security-Policy"], page.Header("Content-Security-Policy"));
        foreach (var name in typeof(RemoteServer).Assembly.GetManifestResourceNames().Select(n => n.Replace('\\', '/')).Where(n => n.StartsWith("web/js/", StringComparison.Ordinal)).Select(n => n[4..]))
        {
            Check.Eq((string?)files[name]?["text"], (await e.Get("anon", $"/{name}")).Text, $"shell.js の {name}");
            Check.True(page.Text.Contains($"\"{name}\""), $"index.html に {name}（一度に取りに行くため）");
        }
        // 変わっていなければ中身を送らない
        var same = await e.Get("anon", "/js/main.js", ("If-None-Match", script.Header("ETag")!));
        Check.Eq(same.Status, HttpStatusCode.NotModified);
        Check.Eq((await e.Get("anon", "/js/main.js", ("If-None-Match", "W/\"kakuu\""))).Status, HttpStatusCode.OK);
        Check.Eq((await e.Get("anon", "/nothing.js")).Status, HttpStatusCode.NotFound);
        var nf = await e.Get("anon", "/api/nothing");
        Check.Eq((nf.Status, (string?)nf.Json()["error"]), (HttpStatusCode.NotFound, "not_found"));
        Check.Eq(page.Header("X-Frame-Options"), "DENY");
    }

    [Test]
    public static async Task PairingCodesAreChecked()
    {
        await using var e = await Env.StartAsync();
        var r = await e.Send("anon", "POST", "/api/pair", new JsonObject { ["code"] = "123456" });
        Check.Eq((string?)r.Json()["error"], "no_code");
        var code = (string)(await e.Send("owner", "POST", "/api/admin/pair-code", new JsonObject())).Json()["code"]!;
        var wrong = code == "000000" ? "111111" : "000000";
        r = await e.Send("anon", "POST", "/api/pair", new JsonObject { ["code"] = wrong });
        Check.Eq((r.Status, (string?)r.Json()["error"]), (HttpStatusCode.BadRequest, "wrong_code"));
        r = await e.Send("anon", "POST", "/api/pair", new JsonObject { ["code"] = code, ["deviceName"] = "[端末名]" });
        var token = (string)r.Json()["token"]!;
        r = await e.Send("anon", "POST", "/api/pair", new JsonObject { ["code"] = code });
        Check.Eq((string?)r.Json()["error"], "no_code", "1 回使ったコードは使えない");
        var me = (await e.Get(Env.Dev(token), "/api/me")).Json();
        Check.Eq(((bool?)me["owner"], (string?)me["deviceName"], (string?)me["place"]), (false, "[端末名]", "home"));
        Check.True(me["wake"] is JsonArray);
        Check.Eq(((bool?)me["ratings"], (bool?)me["bookmarks"]), (false, false), "PC の設定が読めなければ、★としおりは出さない");
        // Cookie でも通る
        Check.Eq((await e.Get("anon", "/api/me", ("Cookie", $"ms_token={token}"))).Status, HttpStatusCode.OK);
        // 接続を解除すると、登録も消える
        r = await e.Call(Env.Dev(token), "POST", "/api/logout");
        Check.True(r.Header("Set-Cookie")!.Contains("Max-Age=0"));
        Check.Eq((await e.Get(Env.Dev(token), "/api/me")).Status, HttpStatusCode.Unauthorized);
        Check.Eq(((JsonArray)(await e.Get("owner", "/api/admin/state")).Json()["devices"]!).Count, 0);
        token = await e.PairDevice();
        var id = (long)(await e.Get("owner", "/api/admin/state")).Json()["devices"]![0]!["id"]!;
        await e.Send("owner", "PATCH", $"/api/admin/devices/{id}", new JsonObject { ["revoked"] = true });
        Check.Eq((await e.Get(Env.Dev(token), "/api/me")).Status, HttpStatusCode.Unauthorized, "無効にすると通らない");
    }

    [Test]
    public static async Task RootsAreValidated()
    {
        await using var e = await Env.StartAsync();
        Check.Eq((await e.Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = "relative/dir" })).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = "/" })).Status, HttpStatusCode.BadRequest);
        var r = await e.Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = e.Server.State.Options.DataDir });
        Check.Eq(r.Status, HttpStatusCode.BadRequest, "データの場所は公開できない");
        var ok = await e.Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = e.Root.Path, ["name"] = "写真" });
        Check.Eq((ok.Status, (string?)ok.Json()["name"], (bool?)ok.Json()["writable"]), (HttpStatusCode.OK, "写真", false));
        Check.Eq((await e.Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = e.Root.Path })).Status, HttpStatusCode.Conflict);
        var token = await e.PairDevice();
        Check.Eq((await e.Send(Env.Dev(token), "POST", "/api/admin/roots", new JsonObject { ["path"] = "/tmp" })).Status, HttpStatusCode.Forbidden, "端末からは使えない");
    }

    [Test]
    public static async Task FoldersCanBeCreatedInWritableRoots()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(true);
        var dev = Env.Dev(token);
        JsonObject Mk(string dir, string name) => new() { ["root"] = root, ["dir"] = dir, ["name"] = name };
        var r = await e.Send(dev, "POST", "/api/folder", Mk("", "旅行 2026"));
        Check.Eq((r.Status, (string?)r.Json()["status"], (string?)r.Json()["path"]), (HttpStatusCode.OK, "created", "旅行 2026"));
        Check.True(Directory.Exists(e.Root.Combine("旅行 2026")));
        r = await e.Send(dev, "POST", "/api/folder", Mk("旅行 2026", "1日目"));
        Check.Eq((string?)r.Json()["path"], "旅行 2026/1日目");
        r = await e.Send(dev, "POST", "/api/folder", Mk("旅行 2026", "1日目"));
        Check.Eq((r.Status, (string?)r.Json()["status"]), (HttpStatusCode.OK, "exists"));
        foreach (var bad in new[] { "a/b", "..", ".hidden", "con", "末尾.", "a:b", "" })
            Check.Eq((await e.Send(dev, "POST", "/api/folder", Mk("", bad))).Status, HttpStatusCode.BadRequest, bad);
        Check.Eq((await e.Send(dev, "POST", "/api/folder", Mk("..", "x"))).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Send(dev, "POST", "/api/folder", Mk("ない", "x"))).Status, HttpStatusCode.NotFound);
        File.WriteAllBytes(e.Root.Combine("memo.txt"), [1]);
        Check.Eq((await e.Send(dev, "POST", "/api/folder", Mk("", "memo.txt"))).Status, HttpStatusCode.Conflict);
    }

    [Test]
    public static async Task FoldersCannotBeCreatedInReadOnlyRoots()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        var r = await e.Send(Env.Dev(token), "POST", "/api/folder", new JsonObject { ["root"] = root, ["name"] = "x" });
        Check.Eq(r.Status, HttpStatusCode.Forbidden);
        Check.False(Directory.Exists(e.Root.Combine("x")));
    }

    /// <summary>PC で文字に起こした動画は、字幕（WebVTT）を取れる（2026-12-21）。起こしていなければ 404、ペアリングしていなければ断る。</summary>
    [Test]
    public static async Task TranscriptsComeAsSubtitles()
    {
        var shelf = DevShelf.Create(Path.Combine(Path.GetTempPath(), "ms-sub-" + Guid.NewGuid().ToString("N")), draw: false);
        shelf.Spoken["clip.mp4"] = [new(1_000, 2_500, "今日は架空の島に来ています"), new(3_723_000, 3_723_000, "矢印 --> は入れない")];
        await using var e = await Env.StartAsync((env, o) => Env.With(o, shelf));
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        File.WriteAllBytes(e.Root.Combine("clip.mp4"), Samples.Mp4WithCreated(1_714_521_600));
        File.WriteAllBytes(e.Root.Combine("other.mp4"), Samples.Mp4WithCreated(1_714_521_600));

        var r = await e.Get(dev, $"/api/subtitles?root={root}&path=clip.mp4");
        Check.Eq(r.Status, HttpStatusCode.OK);
        Check.True(r.Header("Content-Type")!.StartsWith("text/vtt", StringComparison.Ordinal));
        Check.Eq(Encoding.UTF8.GetString(r.Body), "WEBVTT\n\n00:00:01.000 --> 00:00:02.500\n今日は架空の島に来ています\n\n01:02:03.000 --> 01:02:04.000\n矢印 → は入れない\n\n");
        Check.Eq((await e.Get(dev, $"/api/subtitles?root={root}&path=other.mp4")).Status, HttpStatusCode.NotFound);
        // 「<」から後ろが印と読まれて消えないように
        Check.Eq(Api.TransferApi.WebVtt([new(0, 2000, "<笑> 朝 & 夕方")]), "WEBVTT\n\n00:00:00.000 --> 00:00:02.000\n&lt;笑> 朝 &amp; 夕方\n\n");
        // 短い文を伸ばすのは、次の文が始まるまで
        Check.Eq(Api.TransferApi.WebVtt([new(0, 300, "あ"), new(600, 900, "い")]), "WEBVTT\n\n00:00:00.000 --> 00:00:00.600\nあ\n\n00:00:00.600 --> 00:00:01.600\nい\n\n");
        Check.Eq((await e.Get(dev, $"/api/subtitles?root={root}&path={Env.Enc("../x.mp4")}")).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Get("token:nothing", $"/api/subtitles?root={root}&path=clip.mp4")).Status, HttpStatusCode.Unauthorized);

        // フォルダーの検索は、起こした文（セリフ）にも当たる。どこで言ったかを付ける
        Directory.CreateDirectory(e.Root.Combine("旅"));
        File.Move(e.Root.Combine("clip.mp4"), e.Root.Combine("旅", "clip.mp4"));
        var found = Encoding.UTF8.GetString((await e.Get(dev, $"/api/find?root={root}&path=&q={Env.Enc("架空の島")}")).Body)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).Where(n => n["said"] is not null).ToList();
        Check.Eq(found.Count, 1);
        Check.Eq(((string?)found[0]["name"], (string?)found[0]["dir"], (double?)found[0]["at"]), ("clip.mp4", "旅", 1.0));
    }

    /// <summary>音声の画面：いっしょに見られる台本・行の時刻・片側だけの音・「両方から出す」（2026-12-23）。公開フォルダーの外のものは出さない。</summary>
    [Test]
    public static async Task AudioScreen_ScriptsAndSides()
    {
        var shelf = DevShelf.Create(Path.Combine(Path.GetTempPath(), "ms-audio-" + Guid.NewGuid().ToString("N")), draw: false);
        await using var e = await Env.StartAsync((env, o) => Env.With(o, shelf));
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        Directory.CreateDirectory(e.Root.Combine("架空の朗読", "mp3"));
        foreach (var (name, text) in new[] { ("架空の朗読/mp3/01 左.mp3", "x"), ("架空の朗読/mp3/02 両方.mp3", "x"), ("架空の朗読/mp3/01 左.lrc", "[00:01.00]あ"), ("架空の朗読/台本.txt", "一行目\n\n三行目"), ("架空の朗読/絵.png", "x"), ("ほかの作品.txt", "見せない") })
            File.WriteAllText(e.Root.Combine(name.Split('/')), text);
        string At(string api, string name, string more = "") => $"/api/{api}?root={root}&path={Env.Enc(name)}{more}";
        async Task<JsonNode> Json(string uri) => JsonNode.Parse((await e.Get(dev, uri)).Body)!;
        string[] Names(JsonNode about) => [.. about["scripts"]!.AsArray().Select(s => (string)s!["path"]!)];

        // 作品のフォルダーが分からなければ、曲と同じフォルダーだけ
        Check.Eq(string.Join('|', Names(await Json(At("audio", "架空の朗読/mp3/01 左.mp3")))), "架空の朗読/mp3/01 左.lrc");
        shelf.Album = e.Root.Combine("架空の朗読");
        var about = await Json(At("audio", "架空の朗読/mp3/01 左.mp3"));
        Check.Eq(string.Join('|', Names(about)), "架空の朗読/mp3/01 左.lrc|架空の朗読/台本.txt");
        Check.Eq((bool)about["both"]!, false);
        // 作品のフォルダーが公開フォルダーより上なら、公開フォルダーの中だけ
        shelf.Album = Path.GetDirectoryName(e.Root.Combine("架空の朗読"))!;
        Check.True(Names(await Json(At("audio", "架空の朗読/mp3/01 左.mp3"))).All(n => !n.Contains("..", StringComparison.Ordinal)));

        var script = await Json(At("audio/script", "架空の朗読/mp3/01 左.mp3", $"&script={Env.Enc("架空の朗読/台本.txt")}"));
        Check.Eq(script["lines"]!.AsArray().Count, 3);
        Check.Eq(((double?)script["starts"]![0], (double?)script["starts"]![1], (double?)script["starts"]![2]), (0.0, null, 3.0));
        var other = await Json(At("audio/script", "架空の朗読/mp3/02 両方.mp3", $"&script={Env.Enc("架空の朗読/台本.txt")}"));
        Check.Eq((other["starts"] is null, (string?)other["why"]), (true, "no_words"));
        Check.Eq((await e.Get(dev, At("audio/script", "架空の朗読/mp3/01 左.mp3", $"&script={Env.Enc("../x.txt")}"))).Status, HttpStatusCode.BadRequest);
        Check.Eq((string?)script["script"], "架空の朗読/台本.txt");

        // 1 つの台本に何曲分も入っている：ほかの曲が読む行も分かる（端末は、その行を押すとその曲へ移る）
        shelf.Album = e.Root.Combine("架空の朗読");
        File.WriteAllText(e.Root.Combine("架空の朗読", "全部.txt"), "01:一\n01:二\n02:三\n02:四\n03:五");
        var others = (await Json(At("audio/script/others", "架空の朗読/mp3/01 左.mp3", $"&script={Env.Enc("架空の朗読/全部.txt")}")))["tracks"]!.AsArray();
        Check.Eq(others.Count, 1);
        Check.Eq((string?)others[0]!["path"], "架空の朗読/mp3/02 両方.mp3");
        Check.Eq(others[0]!["starts"]!.ToJsonString(), "[[3,2],[4.5,3]]");
        Check.Eq((await e.Get(dev, At("audio/script/others", "架空の朗読/mp3/01 左.mp3", $"&script={Env.Enc("../x.txt")}"))).Status, HttpStatusCode.BadRequest);

        // 曲ごとに台本が分かれている：前の曲の台本を頼んでも、best=1 なら今の曲に合うものを返す。付けなければ、頼まれたまま
        File.Delete(e.Root.Combine("架空の朗読", "全部.txt"));
        File.WriteAllText(e.Root.Combine("架空の朗読", "朗読 一.txt"), "01:一\n01:二\n（02:の前）");
        File.WriteAllText(e.Root.Combine("架空の朗読", "朗読 二.txt"), "02:三\n02:四");
        File.Delete(e.Root.Combine("架空の朗読", "台本.txt"));
        async Task<(string?, bool)> Followed(string more) { var r = await Json(At("audio/script", "架空の朗読/mp3/02 両方.mp3", $"&script={Env.Enc("架空の朗読/朗読 一.txt")}{more}")); return ((string?)r["script"], r["starts"] is not null); }
        Check.Eq(await Followed("&best=1"), ("架空の朗読/朗読 二.txt", true));
        Check.Eq(await Followed(""), ("架空の朗読/朗読 一.txt", false));

        Check.Eq((string?)(await Json(At("audio/side", "架空の朗読/mp3/01 左.mp3")))["side"], "left");
        Check.True((await Json(At("audio/side", "架空の朗読/mp3/02 両方.mp3")))["side"] is null);
        Check.Eq((await e.Send(dev, "POST", "/api/audio/side", new JsonObject { ["root"] = root, ["path"] = "架空の朗読/mp3/01 左.mp3", ["both"] = true })).Status, HttpStatusCode.OK);
        Check.True((bool)(await Json(At("audio", "架空の朗読/mp3/01 左.mp3")))["both"]!);
        Check.Eq((await e.Send(dev, "POST", "/api/audio/side", new JsonObject { ["root"] = root, ["path"] = "架空の朗読/mp3/01 左.mp3" })).Status, HttpStatusCode.BadRequest);
        foreach (var api in new[] { "audio", "audio/side" })
            Check.Eq((await e.Get("token:nothing", At(api, "架空の朗読/mp3/01 左.mp3"))).Status, HttpStatusCode.Unauthorized);
    }

    [Test]
    public static async Task BrowseDownloadAndZipKeepDates()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        var jpg = Samples.JpegWithExif("2024:05:01 10:00:00", "+09:00");
        Directory.CreateDirectory(e.Root.Combine("旅行"));
        File.WriteAllBytes(e.Root.Combine("旅行", "IMG_0001.jpg"), jpg);
        File.WriteAllBytes(e.Root.Combine("clip.mp4"), Samples.Mp4WithCreated(1_714_521_600));
        File.WriteAllBytes(e.Root.Combine(".hidden"), [1]);
        const long Modified = 1_700_000_000_000;
        FileTimes.Write(e.Root.Combine("旅行", "IMG_0001.jpg"), null, Modified);

        var roots = (await e.Get(dev, "/api/roots")).Json();
        Check.True(roots["roots"]![0]!["path"] is null, "端末には PC の場所を見せない");

        var top = (await e.Get(dev, $"/api/list?root={root}&path=")).Json();
        Check.Seq(((JsonArray)top["entries"]!).Select(v => (string)v!["name"]!), ["旅行", "clip.mp4"]);
        Check.Eq((long?)top["entries"]![1]!["taken"], 1_714_521_600_000L);
        Check.Eq((string?)top["entries"]![1]!["takenSource"], "quicktime");

        var sub = (await e.Get(dev, $"/api/list?root={root}&path={Env.Enc("旅行")}")).Json();
        var photo = sub["entries"]![0]!;
        Check.Eq((string?)photo["kind"], "image");
        Check.Eq((long?)photo["taken"], 1_714_525_200_000L, "2024-05-01 10:00:00 +09:00");
        Check.Eq((long?)photo["modified"], Modified);
        var again = (await e.Get(dev, $"/api/list?root={root}&path={Env.Enc("旅行")}")).Json();
        Check.Eq((long?)again["entries"]![0]!["taken"], (long?)photo["taken"], "2 回目はキャッシュから");

        // 選んだフォルダーとその下の動画（2026-12-01。Pocket の「動画」の「PC」）
        Directory.CreateDirectory(e.Root.Combine("旅行", "海"));
        File.WriteAllBytes(e.Root.Combine("旅行", "海", "波.mp4"), Samples.Mp4WithCreated(1_714_521_600));
        var vids = (await e.Get(dev, $"/api/videos?f={root}:")).Json();
        Check.Seq(((JsonArray)vids["items"]!).Select(v => ((string)v!["dir"]!, (string)v["name"]!)), [("", "clip.mp4"), ("旅行/海", "波.mp4")]);
        Check.Eq((long?)vids["items"]![1]!["taken"], 1_714_521_600_000L);
        var only = (await e.Get(dev, $"/api/videos?f={root}:{Env.Enc("旅行")}&f={root}:{Env.Enc("旅行/海")}")).Json();
        Check.Eq(((JsonArray)only["items"]!).Count, 1, "重なったフォルダーの動画は 1 回だけ");
        Check.Eq((await e.Get(dev, "/api/videos")).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Get(dev, $"/api/videos?f={root}:{Env.Enc("..")}")).Status, HttpStatusCode.BadRequest);
        File.Delete(e.Root.Combine("旅行", "海", "波.mp4"));
        Directory.Delete(e.Root.Combine("旅行", "海"));

        foreach (var bad in new[] { "..", "../x", "旅行/..", "C:", "a\\b", ".mediashelf-uploads" })
            Check.Eq((await e.Get(dev, $"/api/list?root={root}&path={Env.Enc(bad)}")).Status, HttpStatusCode.BadRequest, bad);
        Check.Eq((await e.Get(dev, $"/api/list?root={root}&path=nothing")).Status, HttpStatusCode.NotFound);

        // ダウンロード：中身はそのまま、日時は見出しで
        var rel = Env.Enc("旅行/IMG_0001.jpg");
        var r = await e.Get(dev, $"/api/file?root={root}&path={rel}&dl=1");
        Check.Eq(r.Status, HttpStatusCode.OK);
        Check.True(r.Body.SequenceEqual(jpg), "中身はそのまま");
        Check.Eq(r.Header("Content-Type"), "image/jpeg");
        Check.True(r.Header("Content-Disposition")!.StartsWith("attachment;", StringComparison.Ordinal));
        Check.Eq(r.Header("X-MediaRelay-Modified"), "1700000000000");
        Check.Eq(r.Header("X-MediaRelay-Taken"), "1714525200000");
        // 続きから（Range）
        r = await e.Get(dev, $"/api/file?root={root}&path={rel}", ("Range", "bytes=2-5"));
        Check.Eq(r.Status, HttpStatusCode.PartialContent);
        Check.True(r.Body.SequenceEqual(jpg[2..6]));
        // 履歴には保存の 1 回だけ
        var h = (await e.Get("owner", "/api/admin/history")).Json();
        Check.Eq(((JsonArray)h["items"]!).Count, 1);
        Check.Eq(((string?)h["items"]![0]!["direction"], (string?)h["items"]![0]!["status"]), ("down", "sent"));

        if (Samples.Ffmpeg is not null)
        {
            r = await e.Get(dev, $"/api/thumb?root={root}&path={rel}&size=64");
            Check.Eq((r.Status, r.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"));
            Check.Eq((r.Body[0], r.Body[1]), ((byte)0xFF, (byte)0xD8));
        }

        // ZIP：フォルダーごと。中の日時が元のまま
        var form = new FormUrlEncodedContent([new("root", root.ToString()), new("paths", new JsonArray("旅行", "clip.mp4").ToJsonString())]);
        r = await e.Call(dev, "POST", "/api/zip", form);
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        Check.Eq(r.Header("Content-Type"), "application/zip");
        using var z = new ZipArchive(new MemoryStream(r.Body));
        Check.Seq(z.Entries.Select(x => x.FullName).Order(StringComparer.Ordinal), ["clip.mp4", "旅行/IMG_0001.jpg"]);
        var f = z.GetEntry("旅行/IMG_0001.jpg")!;
        using (var s = f.Open())
        {
            var back = new MemoryStream();
            s.CopyTo(back);
            Check.True(back.ToArray().SequenceEqual(jpg));
        }
        var local = DateTimeOffset.FromUnixTimeMilliseconds(Modified).ToLocalTime();
        Check.Eq((f.LastWriteTime.Year, f.LastWriteTime.Month, f.LastWriteTime.Day, f.LastWriteTime.Hour, f.LastWriteTime.Minute), (local.Year, local.Month, local.Day, local.Hour, local.Minute));
    }

    [Test]
    public static async Task UploadsKeepDatesResumeAndDedupe()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(true);
        var dev = Env.Dev(token);
        var jpg = Samples.JpegWithExif("2024:05:01 10:00:00", "+09:00");
        const long Modified = 1_714_600_000_123;

        var r = await e.UploadWhole(dev, root, "スマホ/Camera", "IMG_0001.jpg", jpg, Modified, 1, 100);
        Check.Eq((string?)r["status"], "saved");
        Check.Eq((string?)r["path"], "スマホ/Camera/IMG_0001.jpg");
        Check.Eq((long?)r["taken"], 1_714_525_200_000L, "作成日時は EXIF の撮影日時（スマホが送った撮影日時より、ファイルの中を信じる）");
        var saved = e.Root.Combine("スマホ", "Camera", "IMG_0001.jpg");
        Check.True(File.ReadAllBytes(saved).SequenceEqual(jpg), "中身は変えない");
        var t = FileTimes.Read(saved);
        Check.Eq(t.Modified, Modified, "更新日時は元のまま");
        if (FileTimes.CanWriteCreated) Check.Eq(t.Created, 1_714_525_200_000L);
        var top = (await e.Get(dev, $"/api/list?root={root}&path=")).Json();
        Check.Eq(((JsonArray)top["entries"]!).Count, 1, "受信用の隠しフォルダーは一覧に出ない");

        r = await e.UploadWhole(dev, root, "スマホ/Camera", "IMG_0001.jpg", jpg, Modified, null, 100);
        Check.Eq(((string?)r["status"], (string?)r["name"]), ("exists", "IMG_0001.jpg"), "同じ名前で同じ中身は、もう一度送らない");
        r = await e.UploadWhole(dev, root, "スマホ/Camera", "IMG_0001 copy.jpg", jpg, Modified, null, 100);
        Check.Eq(((string?)r["status"], (string?)r["name"]), ("saved", "IMG_0001 copy.jpg"), "名前が違えばその名前で保存する");

        var other = "not a photo, just bytes"u8.ToArray();
        r = await e.UploadWhole(dev, root, "スマホ/Camera", "IMG_0001.jpg", other, 1_600_000_000_000, 1_599_000_000_000, 1 << 20);
        Check.Eq((string?)r["name"], "IMG_0001 (2).jpg", "別の中身で同じ名前なら連番");
        Check.Eq((long?)r["taken"], 1_599_000_000_000L, "EXIF がなければ、スマホが送った撮影日時");

        // 途中から続ける
        var data = Enumerable.Range(0, 10_000).SelectMany(i => BitConverter.GetBytes((uint)i)).ToArray();
        JsonObject Init() => new() { ["root"] = root, ["dir"] = "", ["name"] = "big.bin", ["size"] = data.Length, ["sha256"] = Samples.Sha(data), ["modified"] = 1_650_000_000_000L };
        var a = (await e.Send(dev, "POST", "/api/upload/init", Init())).Json();
        Check.Eq((string?)a["status"], "new");
        var id = (string)a["id"]!;
        var p = await e.Call(dev, "PATCH", $"/api/upload/{id}", new ByteArrayContent(data[..1000]), ("Content-Range", $"bytes 0-999/{data.Length}"));
        Check.Eq((long?)p.Json()["offset"], 1000L);
        p = await e.Call(dev, "PATCH", $"/api/upload/{id}", new ByteArrayContent(data[..10]), ("Content-Range", $"bytes 0-9/{data.Length}"));
        Check.Eq((p.Status, (long?)p.Json()["offset"]), (HttpStatusCode.Conflict, 1000L), "位置が違うと 409 と今の位置");
        p = await e.Call(dev, "PATCH", $"/api/upload/{id}", new ByteArrayContent(data[1000..1010]), ("Content-Range", $"bytes 1000-1999/{data.Length}"));
        Check.Eq((p.Status, (long?)p.Json()["offset"]), (HttpStatusCode.BadRequest, 1000L), "宣言より短い本文は捨てて、位置は戻る");
        Check.Eq((await e.Call(dev, "POST", $"/api/upload/{id}/complete")).Status, HttpStatusCode.Conflict, "終わる前に complete すると 409");
        var b = (await e.Send(dev, "POST", "/api/upload/init", Init())).Json();
        Check.Eq(((string?)b["status"], (string?)b["id"], (long?)b["offset"]), ("resume", id, 1000L));
        var token2 = await e.PairDevice();
        Check.Eq((await e.Call(Env.Dev(token2), "POST", $"/api/upload/{id}/complete")).Status, HttpStatusCode.NotFound, "別の端末からは見えない");
        r = await e.UploadWhole(dev, root, "", "big.bin", data, 1_650_000_000_000, null, 4096);
        Check.Eq((string?)r["status"], "saved");
        Check.True(File.ReadAllBytes(e.Root.Combine("big.bin")).SequenceEqual(data));

        // 中身が壊れていたら保存しない
        var bad = (await e.Send(dev, "POST", "/api/upload/init", new JsonObject { ["root"] = root, ["name"] = "x.bin", ["size"] = 3, ["sha256"] = Samples.Sha("abc"u8.ToArray()), ["modified"] = 0 })).Json();
        var bid = (string)bad["id"]!;
        await e.Call(dev, "PATCH", $"/api/upload/{bid}", new ByteArrayContent("abd"u8.ToArray()), ("Content-Range", "bytes 0-2/3"));
        var c = await e.Call(dev, "POST", $"/api/upload/{bid}/complete");
        Check.Eq((c.Status, (string?)c.Json()["error"]), ((HttpStatusCode)422, "hash_mismatch"));
        Check.False(File.Exists(e.Root.Combine("x.bin")));

        var h = (await e.Get("owner", "/api/admin/history")).Json();
        Check.Seq(((JsonArray)h["items"]!).Select(v => (string)v!["status"]!), ["failed", "saved", "saved", "saved", "exists", "saved"]);
    }

    [Test]
    public static async Task ReadOnlyRootsAndPause()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        var r = await e.Send(dev, "POST", "/api/upload/init", new JsonObject { ["root"] = root, ["name"] = "a.jpg", ["size"] = 1, ["sha256"] = Samples.Sha("a"u8.ToArray()), ["modified"] = 0 });
        Check.Eq(r.Status, HttpStatusCode.Forbidden);
        await e.Send("owner", "POST", "/api/admin/pause", new JsonObject { ["paused"] = true });
        r = await e.Get(dev, "/api/roots");
        Check.Eq((r.Status, (string?)r.Json()["error"]), (HttpStatusCode.ServiceUnavailable, "paused"));
        Check.Eq((bool?)(await e.Get("anon", "/api/ping")).Json()["paused"], true);
        Check.Eq((await e.Get("owner", "/api/roots")).Status, HttpStatusCode.OK, "PC の持ち主は一時停止中でも使える");
        await e.Send("owner", "POST", "/api/admin/pause", new JsonObject { ["paused"] = false });
        Check.Eq((await e.Get(dev, "/api/roots")).Status, HttpStatusCode.OK);
    }

    [Test]
    public static async Task FullSizeChunksAreAccepted()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(true);
        var data = Enumerable.Range(0, 9 * 1024 * 1024 + 7).Select(i => (byte)(i % 251)).ToArray();
        var r = await e.UploadWhole(Env.Dev(token), root, "", "video.mp4", data, 1_650_000_000_000, null, 8 * 1024 * 1024);
        Check.Eq((string?)r["status"], "saved");
        Check.Eq(new FileInfo(e.Root.Combine("video.mp4")).Length, (long)data.Length);
    }

    [Test]
    public static async Task TailscaleCanBrowseButPairsOnlyOnTheLan()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        File.WriteAllBytes(e.Root.Combine("a.txt"), "hello"u8.ToArray());
        const string Ts = "from:100.101.102.103";
        Check.Eq((await e.Get($"{Ts}|token:{token}", $"/api/list?root={root}&path=")).Status, HttpStatusCode.OK, "外（Tailscale）からも使える");
        var me = (await e.Get($"{Ts}|token:{token}", "/api/me")).Json();
        Check.True(me.AsObject().ContainsKey("tailscale"));
        Check.Eq((string?)me["place"], "away", "経路が分からなければ外出先");
        var code = (string)(await e.Send("owner", "POST", "/api/admin/pair-code", new JsonObject())).Json()["code"]!;
        var r = await e.Send(Ts, "POST", "/api/pair", new JsonObject { ["code"] = code, ["deviceName"] = "[端末名]" });
        Check.Eq((r.Status, (string?)r.Json()["error"]), (HttpStatusCode.Forbidden, "pair_lan_only"));
        // tailscale serve（HTTPS）を通ると PC の中から（ループバックで）届くので、ペアリングできる。持ち主にはならない
        r = await e.Send("from:127.0.0.1", "POST", "/api/pair", new JsonObject { ["code"] = code, ["deviceName"] = "[端末名]" });
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        var t2 = (string)r.Json()["token"]!;
        Check.Eq((await e.Get($"from:127.0.0.1|token:{t2}", "/api/admin/state")).Status, HttpStatusCode.Forbidden);
        var st = (await e.Get("owner", "/api/admin/state")).Json();
        Check.True(st.AsObject().ContainsKey("tailscale"));
        var ts = (await e.Get("owner", "/api/admin/tailscale")).Json();
        Check.Eq((string?)ts["serveCommand"], $"tailscale serve --bg {RemoteSettings.DefaultPort}");
    }

    [Test]
    public static async Task PlaceFollowsTheTailscaleRoute()
    {
        await using var e = await Env.StartAsync();
        var token = await e.PairDevice();
        e.StatusJson = """{"Peer":{"k1":{"TailscaleIPs":["100.101.1.1"],"CurAddr":"192.168.1.23:41641"},"k2":{"TailscaleIPs":["100.101.1.2"],"CurAddr":""}}}""";
        async Task<string?> Place(string who, params (string, string)[] h) => (string?)(await e.Get($"{who}|token:{token}", "/api/me", h)).Json()["place"];
        Check.Eq(await Place("from:192.168.1.50"), "home", "家の LAN から直接");
        // iPhone は tailscale serve を通す：ループバックに見え、X-Forwarded-For に端末の Tailscale のアドレス
        Check.Eq(await Place("from:127.0.0.1", ("X-Forwarded-For", "100.101.1.1")), "home", "家の Wi-Fi（経路が LAN）");
        Check.Eq(await Place("from:127.0.0.1", ("X-Forwarded-For", "100.101.1.2")), "away", "中継（外出先）");
        Check.Eq(await Place("from:100.101.1.1"), "home", "Android が Tailscale のアドレスで直接");
        Check.Eq(await Place("from:127.0.0.1", ("Tailscale-User-Login", "someone@example.com")), "away", "送り元が分からない tailscale serve");
        Check.Eq(await Place("from:127.0.0.1"), "home", "PC 自身");
    }

    [Test]
    public static async Task ThumbnailsAndPreviewsSaveData()
    {
        if (Samples.Ffmpeg is null) { Console.WriteLine("    （ffmpeg がないので確かめない）"); return; }
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        var big = (await Samples.NoisyJpegAsync(1600, 1200))!;
        Check.True(big.Length > 400 * 1024, $"{big.Length}");
        File.WriteAllBytes(e.Root.Combine("big.jpg"), big);
        var small = Samples.JpegWithExif("2024:05:01 10:00:00", "+09:00");
        File.WriteAllBytes(e.Root.Combine("small.jpg"), small);

        var r = await e.Get(dev, $"/api/thumb?root={root}&path=big.jpg&size=240&v=1-2");
        Check.Eq(r.Status, HttpStatusCode.OK);
        Check.True(r.Header("Cache-Control")!.Contains("immutable"));
        var etag = r.Header("ETag")!;
        var again = await e.Get(dev, $"/api/thumb?root={root}&path=big.jpg&size=240&v=1-2", ("If-None-Match", etag));
        Check.Eq((again.Status, again.Body.Length), (HttpStatusCode.NotModified, 0));
        var plain = await e.Get(dev, $"/api/thumb?root={root}&path=big.jpg&size=240");
        Check.True(plain.Header("Cache-Control") is { } cc && cc.Contains("private") && cc.Contains("max-age=86400") && !cc.Contains("immutable"), plain.Header("Cache-Control"));
        var rough = await e.Get(dev, $"/api/thumb?root={root}&path=big.jpg&size=240&q=50");
        Check.True(rough.Header("ETag") != etag);
        Check.True(rough.Body.Length < plain.Body.Length, $"{rough.Body.Length} < {plain.Body.Length}");

        r = await e.Get(dev, $"/api/preview?root={root}&path=big.jpg&size=800&q=75");
        Check.Eq((r.Status, r.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"));
        Check.True(r.Body.Length < big.Length / 3, $"{r.Body.Length} / {big.Length}");
        Check.Eq(Samples.JpegSize(r.Body), (800, 600));
        Check.True((await e.Get(dev, $"/api/preview?root={root}&path=small.jpg&size=800")).Body.SequenceEqual(small), "小さいファイルは縮めずにそのまま");
        Check.True((await e.Get(dev, $"/api/preview?root={root}&path=big.jpg")).Body.SequenceEqual(big), "size がなければ元のファイル");
        Check.True((await e.Get(dev, $"/api/file?root={root}&path=big.jpg&dl=1")).Body.SequenceEqual(big), "保存は元のまま");
    }

    [Test]
    public static async Task ListsAreGzippedAndAnswer304WhenUnchanged()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        for (var i = 0; i < 40; i++) File.WriteAllText(e.Root.Combine($"メモ {i:000}.txt"), $"{i}");
        var jpg = Enumerable.Range(0, 50_000).Select(i => (byte)(i * 7)).ToArray();
        File.WriteAllBytes(e.Root.Combine("photo.jpg"), jpg);
        var uri = $"/api/list?root={root}&path=";
        var r = await e.Get(dev, uri, ("Accept-Encoding", "gzip"));
        Check.Eq(r.Status, HttpStatusCode.OK);
        Check.Eq(r.Header("Content-Encoding"), "gzip");
        using var gz = new GZipStream(new MemoryStream(r.Body), CompressionMode.Decompress);
        var plain = new MemoryStream();
        gz.CopyTo(plain);
        var v = JsonNode.Parse(plain.ToArray())!;
        Check.Eq(((JsonArray)v["entries"]!).Count, 41);
        Check.True(r.Body.Length < plain.Length / 2, $"{r.Body.Length} / {plain.Length}");
        var etag = r.Header("ETag")!;
        Check.True(etag.StartsWith("W/", StringComparison.Ordinal));
        r = await e.Get(dev, uri, ("If-None-Match", etag), ("Accept-Encoding", "gzip"));
        Check.Eq((r.Status, r.Body.Length), (HttpStatusCode.NotModified, 0));
        File.WriteAllBytes(e.Root.Combine("new.txt"), [1]);
        r = await e.Get(dev, uri, ("If-None-Match", etag));
        Check.Eq(r.Status, HttpStatusCode.OK);
        Check.Eq(((JsonArray)r.Json()["entries"]!).Count, 42);
        r = await e.Get(dev, $"/api/file?root={root}&path=photo.jpg", ("Accept-Encoding", "gzip"));
        Check.Eq((r.Header("Content-Encoding"), r.Body.Length), ((string?)null, jpg.Length), "写真は縮めない");
        r = await e.Get(dev, $"/api/file?root={root}&path=photo.jpg", ("Accept-Encoding", "gzip"), ("Range", "bytes=0-99"));
        Check.Eq((r.Status, r.Header("Content-Encoding"), r.Body.Length), (HttpStatusCode.PartialContent, (string?)null, 100));
        r = await e.Get("anon", "/js/main.js", ("Accept-Encoding", "gzip"));
        Check.Eq(r.Header("Content-Encoding"), "gzip", "画面（JS）は縮める");
    }

    [Test]
    public static async Task LiteVideosNeedAVideoAndAreNotReadyAtFirst()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        File.WriteAllBytes(e.Root.Combine("clip.mp4"), Samples.Mp4WithCreated(1_714_521_600));
        File.WriteAllBytes(e.Root.Combine("a.txt"), [1]);
        Check.Eq((await e.Send(dev, "POST", "/api/lite", new JsonObject { ["root"] = root, ["path"] = "a.txt" })).Status, HttpStatusCode.BadRequest);
        var r = await e.Get(dev, $"/api/lite?root={root}&path=clip.mp4");
        Check.Eq((r.Status, (string?)r.Json()["error"]), (HttpStatusCode.NotFound, "not_ready"));
        r = await e.Send(dev, "POST", "/api/lite", new JsonObject { ["root"] = root, ["path"] = "clip.mp4" });
        Check.Eq(r.Status, HttpStatusCode.OK);
        Check.True((string?)r.Json()["status"] is "working" or "failed", r.Text);
        Check.Eq((await e.Get("anon", $"/api/lite?root={root}&path=clip.mp4")).Status, HttpStatusCode.Unauthorized);
        // wav・flac の曲も頼める（mp3 は、もう軽いので断る）
        File.WriteAllBytes(e.Root.Combine("a.wav"), [1, 2, 3]);
        File.WriteAllBytes(e.Root.Combine("a.mp3"), [1, 2, 3]);
        Check.Eq((await e.Get(dev, $"/api/lite?root={root}&path=a.wav")).Status, HttpStatusCode.NotFound);
        r = await e.Send(dev, "POST", "/api/lite", new JsonObject { ["root"] = root, ["path"] = "a.wav" });
        Check.True(r.Status == HttpStatusCode.OK && (string?)r.Json()["status"] is "working" or "failed", r.Text);
        Check.Eq((await e.Send(dev, "POST", "/api/lite", new JsonObject { ["root"] = root, ["path"] = "a.mp3" })).Status, HttpStatusCode.BadRequest);
    }

    /// <summary>スマホは、保存したファイル・続きの位置を「番号とパス」で覚えている。</summary>
    [Test]
    public static async Task RemovedFolderNumberIsNotReused_AndItsUnfinishedUploadsAreDeleted()
    {
        await using var e = await Env.StartAsync();
        var (root, token) = await e.Setup(true);
        var init = (await e.Send(Env.Dev(token), "POST", "/api/upload/init", new JsonObject { ["root"] = root, ["name"] = "x.bin", ["size"] = 3, ["sha256"] = Samples.Sha("abc"u8.ToArray()), ["modified"] = 0 })).Json();
        var id = (string)init["id"]!;
        Check.True(File.Exists(Path.Combine(e.Root.Path, RemotePaths.UploadDir, id + ".part")));
        Check.Eq((await e.Send("owner", "DELETE", $"/api/admin/roots/{root}", new JsonObject())).Status, HttpStatusCode.OK);
        Check.False(Directory.Exists(Path.Combine(e.Root.Path, RemotePaths.UploadDir)));
        Check.True(e.Server.State.Db.Upload(id) is null);
        using var other = new TempDir();
        var added = (await e.Send("owner", "POST", "/api/admin/roots", new JsonObject { ["path"] = other.Path })).Json();
        Check.True((long)added["id"]! > root, added.ToJsonString());
    }

    [Test]
    public static async Task StaleUploadsAreCleanedAtStart()
    {
        using var keep = new TempDir();
        string? id = null;
        await using (var e = await Env.StartAsync((env, o) => o))
        {
            var (root, token) = await e.Setup(true);
            var init = (await e.Send(Env.Dev(token), "POST", "/api/upload/init", new JsonObject { ["root"] = root, ["name"] = "x.bin", ["size"] = 3, ["sha256"] = Samples.Sha("abc"u8.ToArray()), ["modified"] = 0 })).Json();
            id = (string)init["id"]!;
            Check.True(File.Exists(Path.Combine(e.Root.Path, RemotePaths.UploadDir, id + ".part")));
            var u = e.Server.State.Db.Upload(id)!;
            e.Server.State.Db.RemoveUpload(id);
            e.Server.State.Db.AddUpload(u with { CreatedAt = 1 });
            Maintenance.CleanupStaleUploads(e.Server.State);
            Check.True(e.Server.State.Db.Upload(id) is null);
            Check.False(File.Exists(Path.Combine(e.Root.Path, RemotePaths.UploadDir, id + ".part")));
        }
    }
}
