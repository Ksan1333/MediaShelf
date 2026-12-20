using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// Go の中でゲームを遊ぶ（ADR 0022）。/api/play/ws の WebSocket 1 本で、絵・音・状態を PC から送り、キー・マウス・文字を端末から受ける。
/// 1 本にまとめたので、押す・離すが入れ替わって届くことがない（2026-12-18 ユーザー「ボタンがなんかイメージしてる通り効かなかったりする」）。
///
/// PC → 端末：
/// - 絵：バイナリ [1][番号 4 バイト LE][JPEG]。端末は描いたら {"t":"ack","seq":n} を返す。返事を待たずに送るのは 2 枚まで（回線が遅ければ自然に間引く）。
///   返事までの時間を見て、遅ければ絵を小さく・粗くし、速くなれば戻す。
/// - 音：バイナリ [2][PCM（24 kHz・16 ビット・ステレオ）]。端末が {"t":"audio","on":false} を送ったら止める。
/// - 状態：{"t":"state","window":bool,"locked":bool,"level":n}（2 秒おき）・{"t":"warn","code":"front"}（窓を前に出せなかった）。
/// 端末 → PC：{"t":"hello","side":n,"audio":bool}・{"t":"in","keys":[…],"pointer":{…},"text":"…"}・{"t":"ack","seq":n}・{"t":"side","side":n}・{"t":"audio","on":bool}。
/// </summary>
internal static class PlayApi
{
    /// <summary>絵の大きさと質の段（遅い回線では下の段へ）。</summary>
    internal static readonly (double Scale, int Quality)[] Levels = [(1.0, 75), (0.8, 65), (0.62, 55), (0.48, 45)];

    /// <summary>返事を待たずに送る絵の数。</summary>
    private const int InFlight = 2;

    public static void Map(WebApplication app, RemoteState st)
    {
        app.Map("/api/play/ws", async (HttpContext ctx) =>
        {
            Endpoints.Caller(st, ctx);
            var play = st.Options.Play ?? throw new ApiError(404, "play_unavailable", "この PC では使えません");
            var id = Req.QueryStr(ctx, "id") is { Length: > 0 and <= 64 } given ? given : throw ApiError.BadRequest("作品を指定してください");
            if (!ctx.WebSockets.IsWebSocketRequest)
                throw ApiError.BadRequest("WebSocket でつないでください");
            // ほかのサイトのページからつながせない（Cookie は SameSite=Strict だが、念のため Origin も見る）
            if (ctx.Request.Headers.Origin.ToString() is { Length: > 0 } origin
                && (!Uri.TryCreate(origin, UriKind.Absolute, out var o) || !string.Equals(o.Authority, ctx.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
                throw ApiError.Forbidden("ほかのサイトからはつなげません");
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await new Link(play, id, socket).RunAsync(ctx.RequestAborted);
            return Results.Empty;
        });
    }

    /// <summary>キー・マウス・文字を読む（知らないキー・範囲の外は null）。</summary>
    internal static PlayInput? Parse(JsonObject body)
    {
        var keys = new List<PlayKey>();
        if (body["keys"] is JsonArray list)
        {
            if (list.Count > 16) return null;
            foreach (var item in list)
            {
                if (item is not JsonObject k || k["key"] is not JsonValue kv || !kv.TryGetValue<string>(out var key) || !PlayKeys.All.Contains(key)
                    || k["down"] is not JsonValue dv || !dv.TryGetValue<bool>(out var down))
                    return null;
                keys.Add(new PlayKey(key, down));
            }
        }
        PlayPointer? pointer = null;
        if (body["pointer"] is JsonObject p)
        {
            if (p["act"] is not JsonValue av || !av.TryGetValue<string>(out var act) || !PlayKeys.PointerActs.Contains(act)
                || !Number(p["x"], out var x) || !Number(p["y"], out var y))
                return null;
            pointer = new PlayPointer(act, x, y);
        }
        string? text = null;
        if (body["text"] is JsonValue tv)
        {
            if (!tv.TryGetValue(out text) || text.Length > PlayKeys.MaxText || text.Any(c => char.IsControl(c) && c != '\n'))
                return null;
        }
        return new PlayInput(keys, pointer, text);

        static bool Number(JsonNode? node, out double value)
        {
            value = 0;
            return node is JsonValue n && n.TryGetValue(out value) && value is >= 0 and <= 1;
        }
    }

    /// <summary>つないでいる 1 本。</summary>
    private sealed class Link(IGamePlay play, string id, WebSocket socket)
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly SemaphoreSlim _slots = new(InFlight, InFlight);
        private readonly Dictionary<long, DateTime> _sent = [];
        private readonly Lock _gate = new();
        private int _side = 960, _level;
        private double _wait = -1;   // 返事までの時間（ミリ秒）のならし
        private int _fast;
        private volatile bool _hasWindow;
        private CancellationTokenSource? _audio;
        private volatile bool _closing;

        public async Task RunAsync(CancellationToken aborted)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            var ct = stop.Token;
            var frames = Task.Run(() => FramesAsync(ct), ct);
            var state = Task.Run(() => StateAsync(ct), ct);
            try
            {
                await ReceiveAsync(ct);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException)
            {
                // 端末が離れた
            }
            finally
            {
                // 送っている途中で取り消すと WebSocket ごと壊れるので、送り終えるのを待ってから閉じる
                _closing = true;
                _audio?.Cancel();
                await stop.CancelAsync();
                play.Release(id);
                try { await Task.WhenAll(frames, state); } catch (Exception) { /* 止めた */ }
                await _send.WaitAsync(CancellationToken.None);
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, close.Token); } catch (Exception) { /* もう切れている */ }
                }
            }
        }

        private async Task ReceiveAsync(CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    length += result.Count;
                    if (length >= buffer.Length)
                        return;   // 大きすぎる
                }
                while (!result.EndOfMessage);
                JsonObject? message;
                try { message = result.MessageType == WebSocketMessageType.Text ? JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, length)) as JsonObject : null; }
                catch (System.Text.Json.JsonException) { message = null; }
                if (message is null)
                    continue;
                await HandleAsync(message, ct);
            }
        }

        private async Task HandleAsync(JsonObject message, CancellationToken ct)
        {
            switch ((string?)message["t"])
            {
                case "hello":
                case "side":
                    if (message["side"] is JsonValue sv && sv.TryGetValue<int>(out var side))
                        lock (_gate) _side = Math.Clamp(side, 160, 1920);
                    if (message["audio"] is JsonValue hv && hv.TryGetValue<bool>(out var hello))
                        Audio(hello, ct);
                    break;
                case "audio":
                    if (message["on"] is JsonValue av && av.TryGetValue<bool>(out var on))
                        Audio(on, ct);
                    break;
                case "ack":
                    if (message["seq"] is JsonValue qv && qv.TryGetValue<long>(out var seq))
                        Ack(seq);
                    break;
                case "in":
                    if (Parse(message) is { } input && await play.InputAsync(id, input, ct) is var done && done == PlayResult.NotInFront)
                        await SendTextAsync(new JsonObject { ["t"] = "warn", ["code"] = "front" }, ct);
                    break;
            }
        }

        private void Ack(long seq)
        {
            lock (_gate)
            {
                if (!_sent.Remove(seq, out var at))
                    return;
                var ms = (DateTime.UtcNow - at).TotalMilliseconds;
                _wait = _wait < 0 ? ms : _wait * 0.7 + ms * 0.3;
                if (_wait > 350 && _level < Levels.Length - 1)
                    (_level, _wait, _fast) = (_level + 1, -1, 0);
                else if (_wait < 140 && ++_fast >= 20 && _level > 0)
                    (_level, _wait, _fast) = (_level - 1, -1, 0);
                else if (_wait >= 140)
                    _fast = 0;
                _slots.Release(); // 待ちきれずに空けた分と重ならないよう、同じ鍵の中で返す
            }
        }

        private async Task FramesAsync(CancellationToken ct)
        {
            long after = 0;
            while (!ct.IsCancellationRequested)
            {
                // 返事が来ない絵が 2 枚あれば待つ（来なければ 3 秒で捨てて、遅い回線として段を下げる）
                if (!await _slots.WaitAsync(TimeSpan.FromSeconds(3), ct))
                {
                    lock (_gate)
                    {
                        _sent.Clear();
                        _level = Math.Min(_level + 1, Levels.Length - 1);
                        if (InFlight - _slots.CurrentCount is > 0 and var free) // 待ちきれなかったすぐあとに返事が来ていれば、その分は空いている
                            _slots.Release(free);
                    }
                    continue;
                }
                int side, quality;
                lock (_gate)
                {
                    var (scale, q) = Levels[_level];
                    (side, quality) = (Math.Max(160, (int)(_side * scale)), q);
                }
                var frame = await play.FrameAsync(id, after, side, quality, ct);
                if (frame?.Jpeg is not { } jpeg)
                {
                    _slots.Release();
                    if (frame is null)
                    {
                        if (_hasWindow)
                            await SendStateAsync(false, ct);
                        await Task.Delay(1000, ct);
                    }
                    continue;
                }
                if (!_hasWindow)
                    await SendStateAsync(true, ct);
                after = frame.Seq;
                var message = new byte[5 + jpeg.Length];
                message[0] = 1;
                BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(1), (int)frame.Seq);
                jpeg.CopyTo(message, 5);
                lock (_gate)
                    _sent[frame.Seq] = DateTime.UtcNow;
                await SendAsync(message, WebSocketMessageType.Binary, ct);
            }
        }

        private void Audio(bool on, CancellationToken ct)
        {
            CancellationTokenSource? old;
            lock (_gate)
            {
                old = _audio;
                _audio = on ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
            }
            old?.Cancel();
            if (_audio is { } audio)
                _ = Task.Run(() => AudioAsync(audio.Token), CancellationToken.None);
        }

        private async Task AudioAsync(CancellationToken ct)
        {
            try
            {
                // 窓が出るまで（読み込み中）は待って、出てから拾い始める。拾えなくなったら（ゲームが窓を作り直したなど）拾い直す
                while (!ct.IsCancellationRequested)
                {
                    await foreach (var pcm in play.AudioAsync(id, ct))
                    {
                        var message = new byte[1 + pcm.Length];
                        message[0] = 2;
                        pcm.CopyTo(message, 1);
                        await SendAsync(message, WebSocketMessageType.Binary, ct);
                    }
                    await Task.Delay(1500, ct);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or WebSocketException)
            {
                // 止めた・切れた
            }
        }

        private async Task StateAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await TellStateAsync(ct);
                await Task.Delay(2000, ct);
            }
        }

        /// <summary>窓のあるなしを変えて知らせる（変えるのは絵を送る側だけ）。</summary>
        private Task SendStateAsync(bool window, CancellationToken ct)
        {
            _hasWindow = window;
            return TellStateAsync(ct);
        }

        private Task TellStateAsync(CancellationToken ct)
        {
            int level;
            lock (_gate) level = _level;
            return SendTextAsync(new JsonObject { ["t"] = "state", ["window"] = _hasWindow, ["locked"] = play.IsLocked, ["level"] = level }, ct);
        }

        private Task SendTextAsync(JsonObject message, CancellationToken ct) => SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, ct);

        private async Task SendAsync(byte[] data, WebSocketMessageType type, CancellationToken ct)
        {
            await _send.WaitAsync(ct);
            try
            {
                // 送る途中では取り消さない（取り消すと WebSocket ごと壊れる）。端末が受け取らなくなったときだけ 15 秒であきらめる
                using var stuck = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                if (!_closing && socket.State == WebSocketState.Open)
                    await socket.SendAsync(data, type, true, stuck.Token);
            }
            finally
            {
                _send.Release();
            }
        }
    }
}
