using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace MediaShelf.Remote;

/// <summary>管理 API が断ったとき（理由の文はそのまま画面に出せる日本語）。</summary>
public sealed class RemoteAdminException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// PC の持ち主として管理 API（/api/admin/*）を呼ぶ（MediaShelf 本体の「スマホから見る」の窓が使う）。
/// ループバックの 127.0.0.1 に、持ち主の鍵の Cookie（ms_owner）を付けて送る。持ち主の鍵は、サーバーと同じプロセスの中でだけ持つ。
/// </summary>
public sealed class RemoteAdminClient : IDisposable
{
    private readonly HttpClient _http;

    public RemoteAdminClient(int port, string ownerKey, HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseCookies = false, UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Add("Cookie", $"{RemoteState.OwnerCookie}={ownerKey}");
    }

    public Task<JsonObject> StateAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Get, "api/admin/state", null, ct);
    public Task<JsonObject> TailscaleAsync(bool fresh, CancellationToken ct = default) => SendAsync(HttpMethod.Get, fresh ? "api/admin/tailscale?fresh=1" : "api/admin/tailscale", null, ct);
    public Task<JsonObject> NewPairCodeAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/admin/pair-code", new JsonObject(), ct);
    public Task<JsonObject> CancelPairCodeAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Delete, "api/admin/pair-code", null, ct);

    public Task<JsonObject> AddRootAsync(string path, string? name, bool writable, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Post, "api/admin/roots", new JsonObject { ["path"] = path, ["name"] = name, ["writable"] = writable }, ct);

    public Task<JsonObject> UpdateRootAsync(long id, string? name, bool? writable, CancellationToken ct = default)
    {
        var body = new JsonObject();
        if (name is not null) body["name"] = name;
        if (writable is not null) body["writable"] = writable;
        return SendAsync(HttpMethod.Patch, $"api/admin/roots/{id}", body, ct);
    }

    public Task<JsonObject> RemoveRootAsync(long id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"api/admin/roots/{id}", null, ct);
    public Task<JsonObject> SetDeviceRevokedAsync(long id, bool revoked, CancellationToken ct = default) =>
        SendAsync(HttpMethod.Patch, $"api/admin/devices/{id}", new JsonObject { ["revoked"] = revoked }, ct);
    public Task<JsonObject> RemoveDeviceAsync(long id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"api/admin/devices/{id}", null, ct);
    public Task<JsonObject> HistoryAsync(int limit, CancellationToken ct = default) => SendAsync(HttpMethod.Get, $"api/admin/history?limit={limit}", null, ct);
    public Task<JsonObject> PauseAsync(bool paused, CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/admin/pause", new JsonObject { ["paused"] = paused }, ct);
    public Task<JsonObject> SettingsAsync(JsonObject changes, CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/admin/settings", changes, ct);
    public Task<JsonObject> AutostartAsync(bool enabled, CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/admin/autostart", new JsonObject { ["enabled"] = enabled }, ct);
    public Task<JsonObject> PickFolderAsync(CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/admin/pick-folder", new JsonObject(), ct);
    public Task<JsonObject> OpenAsync(long root, string path, CancellationToken ct = default) => SendAsync(HttpMethod.Post, "api/admin/open", new JsonObject { ["root"] = root, ["path"] = path }, ct);

    private async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body is not null)
            req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, ct); }
        catch (HttpRequestException e) { throw new RemoteAdminException(0, "unreachable", $"サーバーにつながりません（{e.Message}）"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new RemoteAdminException(0, "timeout", "サーバーが応答しません"); }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonNode? node = null;
            try { node = text.Length == 0 ? null : JsonNode.Parse(text); }
            catch (System.Text.Json.JsonException) { }
            if (res.IsSuccessStatusCode) return node as JsonObject ?? new JsonObject();
            var code = node?["error"]?.GetValue<string>() ?? res.StatusCode.ToString();
            var message = node?["message"]?.GetValue<string>() ?? $"失敗しました（{(int)res.StatusCode}）";
            throw new RemoteAdminException((int)res.StatusCode, code, message);
        }
    }

    public void Dispose() => _http.Dispose();
}
