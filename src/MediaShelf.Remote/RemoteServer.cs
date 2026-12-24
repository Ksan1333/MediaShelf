using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Api;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Media;
using MediaShelf.Remote.Security;
using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MediaShelf.Remote;

/// <summary>MediaShelf.Server（または開発用の起動）が渡すもの。</summary>
public sealed class RemoteOptions
{
    /// <summary>remote.db・settings.json・ログの場所（MediaShelf のデータの場所の remote\。書き戻しとバックアップに入る）。</summary>
    public required string DataDir { get; init; }
    /// <summary>作り直せるキャッシュ（thumbs・lite・tmp）の場所（%LOCALAPPDATA%\MediaShelf-cache\remote\）。</summary>
    public required string CacheDir { get; init; }
    /// <summary>PC の持ち主の鍵（起動ごとに変える）。ループバックからこの鍵の Cookie を持って来たら持ち主。null なら持ち主はいない。</summary>
    public string? OwnerKey { get; init; }
    /// <summary>待ち受けるポート（null なら設定の値。0 なら空いているポート。テスト用）。</summary>
    public int? Port { get; init; }
    /// <summary>ループバックだけで待ち受ける（テスト用）。</summary>
    public bool LoopbackOnly { get; init; }
    public string Version { get; init; } = "0.0.0";
    public IRemoteHost Host { get; init; } = new NoHost();
    public IImageResizer? Resizer { get; init; }
    /// <summary>MediaShelf の棚（library.db）を読むもの。null なら /api/shelf は 503。</summary>
    public IShelf? Shelf { get; init; }
    /// <summary>コミケモード（collect.db）を読むもの。null なら /api/comike は 404。</summary>
    public IComike? Comike { get; init; }
    /// <summary>コミケのお役立ち情報。null なら /api/guide は 404。</summary>
    public IEventGuide? EventGuide { get; init; }

    /// <summary>PC の設定で、作品の★・色ラベル（Ratings）と、しおり（Bookmarks）を使うか。null なら出さない（2026-12-19）。</summary>
    public Func<(bool Ratings, bool Bookmarks)>? Marks { get; init; }

    /// <summary>公開フォルダーの中でも見せないファイル・フォルダー（フルパス）を見分けるもの。呼ぶたびに今のものを返す。</summary>
    public Func<Func<string, bool>>? Hidden { get; init; }

    /// <summary>作品の ID のうち、鍵付きのコレクションに入っているもの（端末に保存したものを消すため）。</summary>
    public Func<IReadOnlyList<string>, IReadOnlyList<string>>? LockedWorks { get; init; }

    /// <summary>端末で見ている動画・音声のファイル（送り始めと送り終わりに呼ぶ。見た記録に使う）。</summary>
    public Action<string>? MediaSent { get; init; }

    /// <summary>PC の設定で切ってある機能のキー（collect・create・comike など）。</summary>
    public Func<IReadOnlyList<string>>? FeaturesOff { get; init; }

    /// <summary>MediaShelf 本体への頼みごと（整理と集める。2026-12-17）。なければ使えない。</summary>
    public Desk.IDesk? Desk { get; init; }
    /// <summary>Go の中でゲームを遊ぶ（窓の絵とキー・マウス。ADR 0022）。なければ /api/play は 404。</summary>
    public Desk.IGamePlay? Play { get; init; }
    /// <summary>公開フォルダーの中の書庫・PDF を本として読むもの。null なら、ファイルとして保存するだけ。</summary>
    public IBookFiles? Books { get; init; }
    public TimeZoneInfo LocalZone { get; init; } = TimeZoneInfo.Local;
    /// <summary>テストだけ：相手の IP を決める（LAN の外・Tailscale からの接続を確かめる）。</summary>
    internal Func<HttpContext, IPAddress?>? PeerOverride { get; init; }
    public ILoggerProvider? Logger { get; init; }
    /// <summary>tailscale status --json の答えを返すもの（null なら Tailscale の CLI を呼ぶ。テストで差し替える）。</summary>
    public Func<Task<string?>>? TailscaleStatus { get; init; }
    /// <summary>mDNS で _mediashelf._tcp を名乗る（MediaShelf Pocket が家の PC を見つける。テストでは名乗らない）。</summary>
    public bool Mdns { get; init; }
}

/// <summary>要求した相手（PC の持ち主か、ペアリングした端末）。</summary>
public sealed record Caller(bool IsOwner, long? DeviceId, string Name)
{
    public static readonly Caller Owner = new(true, null, "このPC");
}

/// <summary>サーバーの共有の状態。</summary>
public sealed class RemoteState : IDisposable
{
    public const string OwnerCookie = "ms_owner";
    public const string TokenCookie = "ms_token";

    public RemoteOptions Options { get; }
    public RemoteDb Db { get; }
    public Pairing Pairing { get; } = new();
    public Thumbs Thumbs { get; }
    public LiteVideos Lite { get; }
    public LiteSounds LiteSounds { get; }
    public TailscalePlaces Places { get; }
    /// <summary>整理の作品を開くための、仮の公開フォルダー。</summary>
    public Desk.WorkPlaces Works { get; } = new();
    internal TakenDates Dates { get; }
    /// <summary>棚の見せ方（棚がなければ null。/api/shelf は 503）。</summary>
    public ShelfService? ShelfService { get; }
    private readonly Lock _settingsLock = new();
    private RemoteSettings _settings;
    private (string? Configured, string? Path, string? Version)? _ffmpeg;

    public RemoteState(RemoteOptions options)
    {
        Options = options;
        Directory.CreateDirectory(options.DataDir);
        Directory.CreateDirectory(options.CacheDir);
        Db = RemoteDb.Open(Path.Combine(options.DataDir, "remote.db"));
        _settings = RemoteSettings.Load(options.DataDir);
        Thumbs = new Thumbs(Path.Combine(options.CacheDir, "thumbs"), options.Resizer);
        Lite = new LiteVideos(Path.Combine(options.CacheDir, "lite"));
        LiteSounds = new LiteSounds(Path.Combine(options.CacheDir, "lite-sounds"));
        Places = new TailscalePlaces(options.TailscaleStatus);
        Dates = new TakenDates(Db, options.LocalZone);
        ShelfService = options.Shelf is null ? null : new ShelfService(options.Shelf);
    }

    public RemoteSettings Settings
    {
        get { lock (_settingsLock) return _settings; }
    }

    public RemoteSettings UpdateSettings(Func<RemoteSettings, RemoteSettings> f)
    {
        lock (_settingsLock)
        {
            var next = f(_settings);
            next.Save(Options.DataDir);
            if (next.FfmpegPath != _settings.FfmpegPath) _ffmpeg = null;
            if (next.ShelfHideR18 != _settings.ShelfHideR18) Works.Clear();
            _settings = next;
            return next;
        }
    }

    /// <summary>公開フォルダーか、整理の作品の仮の公開フォルダー（読むだけ）。</summary>
    public RemoteRoot? Root(long id) => (Desk.WorkPlaces.IsWork(id) ? Works.Find(id) : Db.Root(id)) is { } root ? root with { Hidden = Options.Hidden } : null;

    /// <summary>見せないものか（鍵付きのコレクションの作品）。フォルダーを 1 つ読むたびに受け取る。</summary>
    public Func<string, bool> Hidden() => Options.Hidden?.Invoke() ?? (static _ => false);

    public bool Paused => Settings.Paused;

    public string? Ffmpeg() => Media.Ffmpeg.Find(Settings.FfmpegPath);

    /// <summary>ffmpeg の場所と版（設定が変わるまで覚えておく）。</summary>
    public async Task<(string? Path, string? Version)> FfmpegInfoAsync()
    {
        var cached = _ffmpeg;
        if (cached is { } c && c.Configured == Settings.FfmpegPath) return (c.Path, c.Version);
        var p = Ffmpeg();
        var v = p is null ? null : await Media.Ffmpeg.VersionAsync(p);
        _ffmpeg = (Settings.FfmpegPath, p, v);
        return (p, v);
    }

    public string TmpDir => Path.Combine(Options.CacheDir, "tmp");

    public void Dispose()
    {
        Dates.Dispose();
        Db.Dispose();
    }
}

/// <summary>
/// MediaShelf Server の HTTP サーバー（設計書 3・4 章）。MediaRelay の API（/api/...）を道も中身もそのまま出し、
/// 棚を見るための /api/shelf/... を足す。画面（MediaShelf Go）は埋め込んだものを返す。
/// 自宅の LAN と Tailscale からだけつなげる（インターネットには公開しない）。
/// </summary>
public sealed class RemoteServer : IAsyncDisposable
{
    public RemoteState State { get; }
    private readonly WebApplication _app;

    public int Port { get; private set; }

    private MdnsAdvertiser? _mdns;
    private Timer? _trim;

    /// <summary>mDNS で名乗れているか（5353 番が開けない・LAN のアダプターがないときは false）。</summary>
    public bool Advertising => _mdns is not null;

    private RemoteServer(RemoteState state, WebApplication app)
    {
        State = state;
        _app = app;
    }

    public static RemoteServer Create(RemoteOptions options)
    {
        var state = new RemoteState(options);
        var port = options.Port ?? state.Settings.Port;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        if (options.Logger is not null) builder.Logging.AddProvider(options.Logger);
        builder.WebHost.ConfigureKestrel(k =>
        {
            if (options.LoopbackOnly) k.Listen(IPAddress.Loopback, port);
            else k.ListenAnyIP(port);
            // 1 回の受信は最大 64 MiB（スマホは 8 MiB ずつ送る）。遅い回線で切らないよう、最低の速さは決めない
            k.Limits.MaxRequestBodySize = 65L * 1024 * 1024;
            k.Limits.MinRequestBodyDataRate = null;
            k.Limits.MinResponseDataRate = null;
        });
        builder.Services.AddResponseCompression(o =>
        {
            // 一覧などの JSON と画面だけを縮める（写真・動画・ZIP はもう縮んでいて、Range の途中からも崩れる）
            o.EnableForHttps = true;
            o.MimeTypes = ["application/json", "text/html", "text/css", "text/javascript", "application/javascript", "image/svg+xml", "application/manifest+json", "text/plain"];
            o.Providers.Add<GzipCompressionProvider>();
        });
        builder.Services.AddSingleton(state);
        var app = builder.Build();
        var server = new RemoteServer(state, app);

        app.Use(SecurityHeaders);
        app.Use((ctx, next) => PeerGuard(state, ctx, next));
        app.UseResponseCompression();
        app.Use(Errors);
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });   // Go の中でゲームを遊ぶ（/api/play/ws。ADR 0022）
        Endpoints.Map(app, state);
        // 画面のファイル（拡張子のある道も含める。MapFallback だけだと「.」のある道は来ない）
        app.MapFallback("{**path}", WebAssets.Serve);
        return server;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _app.StartAsync(ct);
        var addr = _app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
        if (addr is not null && Uri.TryCreate(addr.Replace("[::]", "localhost").Replace("0.0.0.0", "localhost"), UriKind.Absolute, out var u)) Port = u.Port;
        Maintenance.CleanupStaleUploads(State);
        _trim = new Timer(_ => Maintenance.TrimCaches(State), null, Maintenance.FirstTrim, Maintenance.TrimInterval);
        if (State.Options.Mdns && !State.Options.LoopbackOnly)
        {
            Advertise();
            _advertise = new Timer(_ => Advertise(), null, AdvertiseEvery, AdvertiseEvery);
        }
    }

    private static readonly TimeSpan AdvertiseEvery = TimeSpan.FromSeconds(45);
    private readonly Lock _mdnsGate = new();
    private Timer? _advertise;
    private string _advertised = "";
    private bool _closed;

    /// <summary>LAN で名乗る。アドレスか名前が変わったとき（Wi-Fi をつなぎ直した・起動したときにまだつながっていなかったなど）は、名乗り直す。</summary>
    private void Advertise()
    {
        try
        {
            var addresses = NetworkHost.LanAddresses(NetworkHost.ReadAdapters());
            var key = $"{State.Settings.ServerName}|{string.Join(',', addresses.Select(a => a.ToString()).Order(StringComparer.Ordinal))}";
            lock (_mdnsGate)
            {
                if (_closed || (_mdns is not null && key == _advertised))
                    return;
                _mdns?.Dispose();
                _mdns = MdnsAdvertiser.Start(State.Settings.ServerName, Port, addresses);
                _advertised = key;
            }
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or System.Net.NetworkInformation.NetworkInformationException or InvalidOperationException or ObjectDisposedException)
        {
            // 次の回にもう一度
        }
    }

    public Task StopAsync(CancellationToken ct = default) => _app.StopAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_advertise is not null) await _advertise.DisposeAsync();
        lock (_mdnsGate)
        {
            _closed = true;
            _mdns?.Dispose();
            _mdns = null;
        }
        if (_trim is not null) await _trim.DisposeAsync();
        await _app.DisposeAsync();
        State.Dispose();
    }

    public static IPAddress? PeerOf(RemoteState st, HttpContext ctx)
        => st.Options.PeerOverride?.Invoke(ctx) ?? ctx.Connection.RemoteIpAddress;

    private static async Task SecurityHeaders(HttpContext ctx, Func<Task> next)
    {
        ctx.Response.OnStarting(() =>
        {
            var h = ctx.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "no-referrer";
            h["X-Frame-Options"] = "DENY";
            return Task.CompletedTask;
        });
        await next();
    }

    /// <summary>LAN の外からの接続を断る。</summary>
    private static async Task PeerGuard(RemoteState st, HttpContext ctx, Func<Task> next)
    {
        var ip = PeerOf(st, ctx);
        if (ip is null || !PeerRules.IsAllowed(ip))
        {
            await WriteError(ctx, ApiError.Forbidden("自宅のネットワークの外からはつなげません"));
            return;
        }
        await next();
    }

    private static async Task Errors(HttpContext ctx, Func<Task> next)
    {
        try { await next(); }
        catch (ApiError e) { await WriteError(ctx, e); }
        catch (RemotePathException e) { await WriteError(ctx, ApiError.From(e)); }
        catch (BadHttpRequestException e) { await WriteError(ctx, ApiError.BadRequest(e.Message)); }
        catch (JsonException) { await WriteError(ctx, ApiError.BadRequest("JSON を読めません")); }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { } // 端末が離れた
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteError)
        {
            if (ctx.RequestAborted.IsCancellationRequested) return;
            await WriteError(ctx, new ApiError(500, "internal", $"PC側でエラーが起きました: {e.Message}"));
        }
    }

    public static async Task WriteError(HttpContext ctx, ApiError e)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = e.Status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(e.ToJson().ToJsonString());
    }
}

internal static class Maintenance
{
    /// <summary>これより前に始まって終わっていない受信は消す（起動時）。</summary>
    private const long StaleMs = 7L * 24 * 60 * 60 * 1000;

    /// <summary>作り直せるものを片付けるまで（起動を重くしない）と、その後の間隔。</summary>
    public static readonly TimeSpan FirstTrim = TimeSpan.FromMinutes(10), TrimInterval = TimeSpan.FromDays(1);
    private const long MB = 1024 * 1024;

    /// <summary>
    /// 作り直せるもの（縮めた絵・縮める前のページ・動画の低画質版・曲の軽い版・撮影日時）を、上限の中に収める：長く使っていないものから消す。
    /// MediaRelay にはあったが、移したときに抜けていて、C ドライブに 6.7 GB たまっていた（2026-12-16）。
    /// </summary>
    public static void TrimCaches(RemoteState st)
    {
        try
        {
            st.Thumbs.Prune(2048 * MB, 1600 * MB);
            Thumbs.PruneDir(ShelfApi.PageSourceDir(st), 500 * MB, 400 * MB, ".part");
            st.Lite.Prune();
            st.LiteSounds.Prune();
            st.Db.PruneCache(200_000);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteError) { /* 使っている途中など。次の回に片付ける */ }
    }

    public static void CleanupStaleUploads(RemoteState st)
    {
        foreach (var u in st.Db.StaleUploads(RemoteDb.NowMs() - StaleMs))
        {
            if (st.Db.Root(u.RootId) is { } root)
            {
                if (!Directory.Exists(root.Path))
                    continue; // 外付けがつながっていない。作りかけを消せるときまで記録を残す
                try { File.Delete(UploadApi.PartPath(root.Path, u.Id)); } catch (DirectoryNotFoundException) { } catch (IOException) { continue; } catch (UnauthorizedAccessException) { continue; }
            }
            st.Db.RemoveUpload(u.Id);
        }
    }
}

/// <summary>要求の JSON の値を読む。</summary>
internal static class Req
{
    public static async Task<JsonObject> JsonAsync(HttpContext ctx)
    {
        if (ctx.Request.ContentLength == 0) return [];
        var node = await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
        return node as JsonObject ?? throw ApiError.BadRequest("JSON のオブジェクトを送ってください");
    }

    public static string? Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static long? Long(JsonObject o, string k)
    {
        if (o[k] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d) && d == Math.Floor(d)) return (long)d;
        return null;
    }

    public static bool? Bool(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static long QueryLong(HttpContext ctx, string k)
        => long.TryParse(ctx.Request.Query[k], out var v) ? v : throw ApiError.BadRequest($"{k} を数で付けてください");

    public static string QueryStr(HttpContext ctx, string k) => ctx.Request.Query[k].ToString();
}
