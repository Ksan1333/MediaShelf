using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;

namespace MediaShelf.Remote.Tests;

/// <summary>ほかのアプリの受け口（2026-12-19）。本体の代わりに、頼まれたことを覚えるだけのものを使う。</summary>
internal static class AppDoorTests
{
    private sealed class FakeDesk : IDesk
    {
        public List<DeskRequest> Asked { get; } = [];

        public DeskReply? Answer { get; set; } = new(200, new JsonObject { ["id"] = "abc" });

        public Task<DeskReply?> CallAsync(DeskRequest request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request);
            return Task.FromResult(Answer);
        }
    }

    private static async Task<JsonObject> WaitAsync(string file, Func<JsonObject, bool> ready)
    {
        for (var i = 0; i < 500; i++)
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file)) is JsonObject json && ready(json)) return json;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { }
            await Task.Delay(20);
        }
        throw new InvalidOperationException("受け口が開きません");
    }

    private static async Task<(HttpStatusCode Status, JsonObject Json)> SendAsync(string url, string token, HttpMethod method, string path, string? body = null, Action<HttpRequestMessage>? change = null)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(method, url + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        change?.Invoke(request);
        using var reply = await http.SendAsync(request);
        return (reply.StatusCode, JsonNode.Parse(await reply.Content.ReadAsStringAsync()) as JsonObject ?? []);
    }

    [Test]
    public static async Task OnlyAppsWithTheKeyOnThisPcCanAsk()
    {
        var dir = Directory.CreateTempSubdirectory("ms-door-").FullName;
        var file = Path.Combine(dir, "create", AppDoor.FileName);
        try
        {
            var desk = new FakeDesk();
            await using (var door = new AppDoor(file, desk, TimeSpan.FromMilliseconds(20)))
            {
                door.Start();
                await Task.Delay(100);
                Check.Eq((door.Url, File.Exists(file)), ("", false), "設定が OFF なら開かない");

                AppDoor.Set(file, true);
                var opened = await WaitAsync(file, j => (string?)j["url"] is { Length: > 0 });
                var (url, token) = ((string)opened["url"]!, (string)opened["token"]!);
                Check.Eq(new Uri(url).Host, "127.0.0.1", "ほかの PC からは見えない所だけで待ち受ける");

                const string body = """{"app":"Sample App","prompt":"a lighthouse"}""";
                Check.Eq((await SendAsync(url, "wrong", HttpMethod.Post, "/api/app/generate", body)).Status, HttpStatusCode.Unauthorized);
                Check.Eq((await SendAsync(url, token, HttpMethod.Post, "/api/app/generate", body, r => r.Headers.Add("Origin", "http://example.test"))).Status, HttpStatusCode.Forbidden, "ブラウザーのページ");
                Check.Eq((await SendAsync(url, token, HttpMethod.Post, "/api/app/generate", body, r => r.Headers.Host = "example.test")).Status, HttpStatusCode.Forbidden, "名前を 127.0.0.1 に向けたページ");
                Check.Eq((await SendAsync(url, token, HttpMethod.Post, "/api/app/generate", "not json")).Status, HttpStatusCode.BadRequest);
                Check.Eq(desk.Asked.Count, 0, "本体には何も渡らない");

                var made = await SendAsync(url, token, HttpMethod.Post, "/api/app/generate", body);
                Check.Eq((made.Status, (string?)made.Json["id"]), (HttpStatusCode.OK, "abc"));
                await SendAsync(url, token, HttpMethod.Get, "/api/app/jobs/abc");
                await SendAsync(url, token, HttpMethod.Delete, "/api/app/jobs/abc");
                await SendAsync(url, token, HttpMethod.Get, "/api/app/models");
                Check.Eq(string.Join(",", desk.Asked.Select(a => a.Op)), "create-app-start,create-app-state,create-app-cancel,create-app-models");
                Check.Eq((string?)desk.Asked[1].Args["id"], "abc");

                desk.Answer = null;
                Check.Eq((await SendAsync(url, token, HttpMethod.Get, "/api/app/models")).Status, HttpStatusCode.ServiceUnavailable, "本体を起こしている途中");
                desk.Answer = new DeskReply(422, new JsonObject { ["message"] = "架空の理由" });
                var refused = await SendAsync(url, token, HttpMethod.Get, "/api/app/models");
                Check.Eq(((int)refused.Status, (string?)refused.Json["message"]), (422, "架空の理由"));

                AppDoor.Set(file, false);
                for (var i = 0; i < 500 && door.Url.Length > 0; i++) await Task.Delay(20);
                Check.Eq((door.Url, File.Exists(file)), ("", false), "OFF にすると閉じて、鍵も残らない");

                AppDoor.Set(file, true);
                var again = await WaitAsync(file, j => (string?)j["url"] is { Length: > 0 });
                Check.True((string)again["token"]! != token, "ON にし直すと、前の鍵は使えない");
            }
            var closed = await WaitAsync(file, _ => true);
            Check.Eq((string?)closed["url"], "", "サーバーを止めたら、つなぐ先を残さない");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
