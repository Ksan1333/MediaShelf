using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MediaShelf.Remote.Desk;

/// <summary>
/// この PC のほかのアプリ（Deneb など）から、生成の依頼を受ける口（2026-12-19）。
/// スマホ用の口とは別に、127.0.0.1 の空いているポートだけで待ち受ける（スマホ用のポートは、tailscale serve もループバックから来るので相乗りさせない）。
/// 設定が ON の間だけ、鍵のファイル（<see cref="FileName"/>）がある。本体が鍵を書き、ここがつなぐ先を書き足す。ファイルが消えれば閉じる。
/// </summary>
public sealed class AppDoor(string file, IDesk desk, TimeSpan? every = null) : IAsyncDisposable
{
    public const string FileName = "app-requests.json";

    private readonly CancellationTokenSource _stop = new();
    private Task _watching = Task.CompletedTask;
    private WebApplication? _app;
    private string _token = "", _url = "";

    /// <summary>今つなげる先（閉じていれば空）。</summary>
    public string Url => _url;

    // ---- 鍵のファイル（本体の設定が使う） ----

    public static bool IsOn(string file) => Read(file).Token.Length > 0;

    /// <summary>受けるようにする（新しい鍵を作る）・やめる（鍵ごと消す）。</summary>
    public static void Set(string file, bool on)
    {
        if (!on)
            File.Delete(file);
        else if (!IsOn(file))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, new JsonObject { ["token"] = Tokens.NewToken() }.ToJsonString());
        }
    }

    private static (string Token, string Url) Read(string file)
    {
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject json)
                return (json["token"]?.GetValue<string>() ?? "", json["url"]?.GetValue<string>() ?? "");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { } // 書いている途中なら、次に読む
        return ("", "");
    }

    /// <summary>つなぐ先を書き足す（ファイルが消えていれば、作り直さない）。</summary>
    private void Write(string url)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Truncate, FileAccess.Write, FileShare.Read);
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(new { token = _token, url }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 次の見回りで書く
    }

    // ---- 開け閉め ----

    public void Start() => _watching = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(every ?? TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                try { await LookAsync(); }
                catch (Exception e) when (e is IOException or InvalidOperationException or System.Net.Sockets.SocketException) { } // 開けなければ、次の見回りでもう一度
            }
            while (await timer.WaitForNextTickAsync(_stop.Token));
        }
        catch (OperationCanceledException) { }
    });

    private async Task LookAsync()
    {
        var (token, url) = Read(file);
        if (token.Length == 0 && File.Exists(file))
            return; // 書いている途中
        if (token.Length == 0)
        {
            await CloseAsync();
            return;
        }
        _token = token;
        if (_app is null)
            await OpenAsync();
        if (url != _url)
            Write(_url);
    }

    private async Task OpenAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Limits.MaxRequestBodySize = 64 * 1024;
        });
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            // ほかの PC・ブラウザーのページからは受けない（名前を 127.0.0.1 に向けたページは Host が違い、ページからの要求には Origin が付く）
            if (ctx.Connection.RemoteIpAddress is not { } peer || !IPAddress.IsLoopback(peer) || ctx.Request.Host.Host != "127.0.0.1" || ctx.Request.Headers.Origin.Count > 0)
                await Say(403, "forbidden", "この PC のアプリからだけ使えます").ExecuteAsync(ctx);
            else if (!Tokens.FixedTimeEquals(ctx.Request.Headers.Authorization.ToString(), "Bearer " + _token))
                await Say(401, "unauthorized", "鍵が違います").ExecuteAsync(ctx);
            else
                await next(ctx);
        });
        app.MapGet("/api/app/models", (Delegate)((HttpContext ctx) => AskAsync("create-app-models", [], ctx)));
        app.MapGet("/api/app/jobs/{id}", (HttpContext ctx, string id) => AskAsync("create-app-state", new JsonObject { ["id"] = id }, ctx));
        app.MapDelete("/api/app/jobs/{id}", (HttpContext ctx, string id) => AskAsync("create-app-cancel", new JsonObject { ["id"] = id }, ctx));
        app.MapPost("/api/app/generate", (Delegate)(async (HttpContext ctx) =>
        {
            JsonObject? args;
            try { args = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted) as JsonObject; }
            catch (JsonException) { args = null; }
            return args is null ? Say(400, "bad_request", "JSON で送ってください") : await AskAsync("create-app-start", args, ctx);
        }));
        try { await app.StartAsync(_stop.Token); }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        _url = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _app = app;
    }

    private async Task CloseAsync()
    {
        if (_app is not { } app)
            return;
        (_app, _url) = (null, "");
        await app.DisposeAsync();
    }

    private async Task<IResult> AskAsync(string op, JsonObject args, HttpContext ctx)
    {
        if (await desk.CallAsync(new DeskRequest(op, args, HideR18: false), ctx.RequestAborted) is not { } reply)
            return Say(503, "starting", "MediaShelf を起こしています。少し待って、もう一度頼んでください");
        return reply.Status == 200 ? Results.Text(reply.Json.ToJsonString(), "application/json; charset=utf-8")
            : Say(reply.Status is >= 400 and < 500 ? reply.Status : 409, "refused", reply.Json["message"]?.GetValue<string>() ?? "できませんでした");
    }

    private static IResult Say(int status, string error, string message) =>
        Results.Text(new JsonObject { ["error"] = error, ["message"] = message }.ToJsonString(), "application/json; charset=utf-8", statusCode: status);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _watching;
        var open = _app is not null;
        await CloseAsync();
        if (open && Read(file).Token == _token)
            Write(""); // 閉じている間の古いつなぐ先を残さない
        _stop.Dispose();
    }
}
