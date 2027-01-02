using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.App.Collect;

namespace MediaShelf.App.Create;

/// <summary>Venice に頼めなかった（文は、そのまま画面に出す）。</summary>
internal sealed class VeniceException(string message) : Exception(message);

/// <summary>Venice で選べる、文章のモデル。</summary>
/// <param name="IsPrivate">送った内容を残さないモデルか（そうでなければ、名前を隠して別の会社のモデルへ送る）。</param>
/// <param name="Input">送る 100 万トークンの値段（ドル）。</param>
internal sealed record VeniceModel(string Id, string Name, bool IsPrivate, bool IsUncensored, bool HasSchema, double? Input, double? Output, bool IsDefault);

/// <summary>
/// Venice（https://venice.ai。文章を考える AI の API）とのやりとり（2027-01-02 ユーザー「生成のプロンプトを考えるのを、venice apiと連携して任せたい」）。
/// 鍵は Windows の資格情報マネージャーに置き、送り先は Venice だけ。送るのは、画面で頼んだときと、「よい！」の題名を付けるときだけ。
/// </summary>
internal sealed class VeniceClient(Func<string?> key, HttpMessageHandler? handler = null) : IDisposable
{
    /// <summary>資格情報マネージャーでの名前。</summary>
    public const string KeyName = "MediaShelf/VeniceApiKey";

    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All })
    {
        BaseAddress = new Uri("https://api.venice.ai/api/v1/"), Timeout = TimeSpan.FromSeconds(150), MaxResponseContentBufferSize = 8 << 20,
    };

    public static VeniceClient Stored() => new(() => CredentialStore.Read(KeyName));

    public void Dispose() => _http.Dispose();

    /// <summary>鍵が使えるかを確かめ、残高を短い文で返す（文章は送らない）。</summary>
    public async Task<string> CheckAsync(CancellationToken cancel = default)
    {
        var data = (await SendAsync(HttpMethod.Get, "api_keys/rate_limits", null, cancel))["data"] as JsonObject;
        if (data?["accessPermitted"] is JsonValue allowed && allowed.TryGetValue<bool>(out var ok) && !ok)
            throw new VeniceException("鍵は正しいのですが、今は使えません（残高がないか、止められています）");
        var left = (data?["balances"] as JsonObject)?.Select(b => Number(b.Value) is { } n ? $"{b.Key} {n.ToString("0.##", CultureInfo.InvariantCulture)}" : "").Where(t => t.Length > 0).ToList() ?? [];
        return left.Count > 0 ? $"使えます（残高 {string.Join("・", left)}）" : "使えます";
    }

    /// <summary>文章のモデルの一覧。送った内容を残さないものを先に、安い順。</summary>
    public async Task<List<VeniceModel>> ModelsAsync(CancellationToken cancel = default)
    {
        var list = await SendAsync(HttpMethod.Get, "models?type=text", null, cancel);
        string? usual = null;
        try { usual = Text((await SendAsync(HttpMethod.Get, "models/traits?type=text", null, cancel))["data"]?["default"]); }
        catch (VeniceException) { } // おすすめが分からなくても選べる
        return [.. (list["data"] as JsonArray ?? []).OfType<JsonObject>().Select(m => (Id: Text(m["id"]), Spec: m["model_spec"] as JsonObject)).Where(m => m.Id is { Length: > 0 } && !Flag(m.Spec?["offline"]))
            .Select(m => new VeniceModel(m.Id!, Text(m.Spec?["name"]) is { Length: > 0 } name ? name : m.Id!, Text(m.Spec?["privacy"]) == "private", Flag(m.Spec?["uncensored"]),
                Flag(m.Spec?["capabilities"]?["supportsResponseSchema"]), Number(m.Spec?["pricing"]?["input"]?["usd"]), Number(m.Spec?["pricing"]?["output"]?["usd"]), m.Id == usual))
            .OrderByDescending(m => m.IsPrivate).ThenBy(m => m.Output ?? double.MaxValue)];
    }

    /// <summary>頼んで、返事の JSON を受け取る。</summary>
    /// <param name="schema">返事の形（<paramref name="hasSchema"/> のモデルには、この形で返すように頼む）。</param>
    public async Task<JsonObject> AskAsync(string model, bool hasSchema, string system, string user, JsonObject schema, CancellationToken cancel = default)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["messages"] = new JsonArray(Message("system", system), Message("user", user)),
            ["max_completion_tokens"] = 4000,
            ["venice_parameters"] = new JsonObject
            {
                ["include_venice_system_prompt"] = false, ["enable_web_search"] = "off", ["disable_thinking"] = true, ["strip_thinking_response"] = true,
            },
        };
        if (hasSchema)
            body["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "answer", ["strict"] = true, ["schema"] = schema.DeepClone() } };
        var answer = await SendAsync(HttpMethod.Post, "chat/completions", body, cancel);
        var choice = (answer["choices"] as JsonArray)?.FirstOrDefault() as JsonObject;
        if (Text(choice?["finish_reason"]) == "length")
            throw new VeniceException("返事が長すぎて、途中で切れました。もう一度押すか、頼み方を短くしてください");
        var text = Text(choice?["message"]?["content"]) ?? "";
        // 前後に説明や ``` を付けるモデルがあるので、いちばん外側の { } だけを読む
        var (from, to) = (text.IndexOf('{'), text.LastIndexOf('}'));
        try
        {
            if (from >= 0 && to > from && JsonNode.Parse(text[from..(to + 1)]) is JsonObject made)
                return made;
        }
        catch (JsonException) { }
        throw new VeniceException(text.Length == 0 ? "返事が空でした。もう一度試すか、設定で別のモデルを選んでください" : "返事を読み取れませんでした。もう一度試すか、設定で別のモデルを選んでください");

        static JsonObject Message(string role, string content) => new() { ["role"] = role, ["content"] = content };
    }

    private async Task<JsonObject> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancel)
    {
        if (key()?.Trim() is not { Length: > 0 } secret)
            throw new VeniceException("Venice の鍵がありません。設定の「作る」で登録してください");
        using var request = new HttpRequestMessage(method, path);
        if (!AuthenticationHeaderValue.TryParse("Bearer " + secret, out var login) || secret.Any(c => c is <= ' ' or > '~'))
            throw new VeniceException("Venice の鍵の形が正しくありません。設定の「作る」で登録し直してください");
        request.Headers.Authorization = login;
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        try
        {
            using var response = await _http.SendAsync(request, cancel);
            var text = await response.Content.ReadAsStringAsync(cancel);
            if (!response.IsSuccessStatusCode)
                throw new VeniceException(Why(response, text));
            return JsonNode.Parse(text) as JsonObject ?? throw new VeniceException("Venice の返事を読み取れませんでした");
        }
        catch (JsonException) { throw new VeniceException("Venice の返事を読み取れませんでした"); }
        catch (HttpRequestException) { throw new VeniceException("Venice につながりませんでした。インターネットの接続を確かめてください"); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new VeniceException("Venice の返事に時間がかかりすぎたので、やめました"); }
    }

    private static string Why(HttpResponseMessage response, string text)
    {
        string? said = null;
        try
        {
            var error = (JsonNode.Parse(text) as JsonObject)?["error"];
            said = error is JsonObject inner ? Text(inner["message"]) ?? Text(inner["code"]) : Text(error);
        }
        catch (JsonException) { }
        var wait = response.Headers.RetryAfter?.Delta is { TotalSeconds: > 0 } after ? $"{Math.Ceiling(after.TotalSeconds):0} 秒ほど待って、" : "少し待って、";
        return (int)response.StatusCode switch
        {
            401 => "Venice の鍵が違います。設定の「作る」で登録し直してください",
            402 => "Venice の残高が足りません。Venice のサイトで足してください",
            403 => "この鍵では使えません。Venice のサイトで、鍵の種類と上限を確かめてください",
            404 => "選んだモデルが Venice にありません。設定の「作る」で選び直してください",
            422 when said?.Contains("CONTENT", StringComparison.OrdinalIgnoreCase) == true => "Venice が、この内容を断りました",
            429 => $"Venice が混んでいるか、頼みすぎです。{wait}もう一度押してください",
            >= 500 => $"Venice の側で問題が起きています。{wait}もう一度押してください",
            var code => $"Venice が断りました（{code}{(said is { Length: > 0 } ? "：" + Collecting.TextCut.Cut(said, 120) : "")}）",
        };
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Flag(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    private static double? Number(JsonNode? node) => node is JsonValue v ? v.TryGetValue<double>(out var n) ? n : v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out n) ? n : null : null;
}
