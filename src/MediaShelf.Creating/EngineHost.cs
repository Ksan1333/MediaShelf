using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace MediaShelf.Creating;

public enum EngineState
{
    /// <summary>見つからない（いっしょに入るので、消されたときだけ）。</summary>
    Missing,
    Stopped,
    Starting,
    Running,
    /// <summary>MediaShelf と版が合わない（いっしょに入るので、ふつうは起きない）。</summary>
    Incompatible,
}

public sealed record EngineVersion(string Version, int Protocol, int Schema);

/// <summary>
/// 生成エンジンの起動と停止。要るときだけ子プロセスとして起動し、使い回す。
/// エンジンは仕事がなくなって決めた時間がたつと自分で終わる。
/// </summary>
public sealed class EngineHost(string exe, string ksanHome, TimeSpan idle) : IAsyncDisposable
{
    readonly string dataDir = CreateFolder.Current(ksanHome);
    readonly SemaphoreSlim starting = new(1, 1);
    KillOnCloseJob? job;
    Process? process;
    EngineClient? client;
    EngineState state = EngineState.Stopped;

    /// <summary>既定の置き場。MediaShelf といっしょに入る（2026-12-16 ユーザー決定。前は別に追加するものだった）ので、版はいつも合う。</summary>
    public static string DefaultExe => Path.Combine(AppContext.BaseDirectory, "engine", "kiln-engine.exe");

    public string Exe => exe;
    public TimeSpan Idle { get; set; } = idle;
    public EngineState State => state is EngineState.Stopped && !File.Exists(exe) ? EngineState.Missing : state;

    /// <summary>エンジンが終わった理由（"idle" など。落ちたときは null）。</summary>
    public string? LastStop { get; private set; }

    public event Action? StateChanged;
    /// <summary>エンジンからの知らせ。画面のスレッドではない。</summary>
    public event Action<string, JsonElement>? Event;
    /// <summary>起動したときのお知らせ（場所を直したなど）。</summary>
    public event Action<string>? Notice;

    /// <summary>動いていれば、そのつながり（起動はしない）。</summary>
    public EngineClient? Running => client is { IsOpen: true } c ? c : null;

    /// <summary>起動していなければ起動して、つながりを返す。</summary>
    public async Task<EngineClient> EnsureAsync(CancellationToken ct = default)
    {
        if (Running is { } now) return now;
        await starting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Running is { } c) return c;
            if (!File.Exists(exe)) throw new EngineException("生成エンジンのファイル（engine\\kiln-engine.exe）が見つかりません。MediaShelf を入れ直してください");
            if (OldKilnRunning()) throw new EngineException("前の Kiln が開いています。同じデータを使うので、Kiln を閉じてからもう一度試してください");
            Set(EngineState.Starting);
            await LeaveOldAsync(ct).ConfigureAwait(false);
            try { return await StartAsync(ct).ConfigureAwait(false); }
            catch
            {
                await CleanupAsync().ConfigureAwait(false);
                if (state is EngineState.Starting) Set(EngineState.Stopped);
                throw;
            }
        }
        finally { starting.Release(); }
    }

    /// <summary>エンジンに頼む（動いていなければ起動する）。</summary>
    public async Task<T> CallAsync<T>(string cmd, object? args = null, CancellationToken ct = default)
        => await (await EnsureAsync(ct).ConfigureAwait(false)).CallAsync<T>(cmd, args, ct).ConfigureAwait(false);

    public async Task CallAsync(string cmd, object? args = null, CancellationToken ct = default)
        => await (await EnsureAsync(ct).ConfigureAwait(false)).CallAsync(cmd, args, ct).ConfigureAwait(false);

    async Task<EngineClient> StartAsync(CancellationToken ct)
    {
        var pipe = $"mediashelf-engine-{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}";
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var p = Process.Start(Info("serve", input: true)) ?? throw new EngineException("生成エンジンを起動できませんでした");
        process = p;
        (job ??= new KillOnCloseJob()).Add(p);
        var errors = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data is { } l) lock (errors) if (errors.Length < 4000) errors.AppendLine(l); };
        p.BeginErrorReadLine();
        // 合言葉はコマンドラインに書かない（ほかのプロセスから見えるため）
        using (var user = WindowsIdentity.GetCurrent())
            await p.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
                new { pipe, token, sid = user.User!.Value, idleSecs = (long)Idle.TotalSeconds }, EngineProtocol.Json).AsMemory(), ct).ConfigureAwait(false);
        await p.StandardInput.FlushAsync(ct).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connecting = EngineClient.ConnectAsync(pipe, token, TimeSpan.FromSeconds(30), cts.Token);
        var died = p.WaitForExitAsync(cts.Token);
        if (await Task.WhenAny(connecting, died).ConfigureAwait(false) == died && !ct.IsCancellationRequested)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            try { await connecting.ConfigureAwait(false); } catch (Exception e) when (e is OperationCanceledException or IOException or TimeoutException) { }
            string text;
            lock (errors) text = errors.ToString().Trim();
            throw new EngineException(text.Length > 0 ? text : "生成エンジンが起動してすぐに終わりました");
        }
        var c = await connecting.ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);
        if (c.Hello.Protocol != EngineProtocol.Version || c.Hello.Schema != EngineProtocol.Schema)
        {
            await c.DisposeAsync().ConfigureAwait(false);
            Set(EngineState.Incompatible);
            throw new EngineException("生成エンジンの版が、この MediaShelf と合いません。MediaShelf を入れ直してください");
        }
        LastStop = null;
        c.Event += (name, data) =>
        {
            if (name == "engine-stopping") LastStop = data.TryGetProperty("reason", out var r) ? r.GetString() : null;
            Event?.Invoke(name, data);
        };
        c.Closed += () => { if (ReferenceEquals(client, c)) { client = null; Set(EngineState.Stopped); } };
        client = c;
        c.Listen();
        Set(EngineState.Running);
        foreach (var n in c.Hello.Notices) Notice?.Invoke(n);
        return c;
    }

    ProcessStartInfo Info(string verb, bool input)
    {
        var i = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = input, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Path.GetDirectoryName(exe)!,
        };
        if (input) i.StandardInputEncoding = new UTF8Encoding(false);
        i.ArgumentList.Add(verb);
        i.Environment["KSANHUB_HOME"] = ksanHome;
        i.Environment["MEDIASHELF_CREATE_DIR"] = dataDir; // 画面が読む kiln.db と、同じ場所を使わせる
        return i;
    }

    async Task<(int Code, string Out, string Err)> RunAsync(string verb, CancellationToken ct)
    {
        using var p = Process.Start(Info(verb, input: false)) ?? throw new EngineException("生成エンジンを起動できませんでした");
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, (await o.ConfigureAwait(false)).Trim(), (await e.ConfigureAwait(false)).Trim());
    }

    /// <summary>入っているエンジンの版（起動してすぐ終わる。入っていなければ null）。</summary>
    public async Task<EngineVersion?> VersionAsync(CancellationToken ct = default)
    {
        if (!File.Exists(exe)) return null;
        var (code, text, _) = await RunAsync("version", ct).ConfigureAwait(false);
        return code == 0 ? JsonSerializer.Deserialize<EngineVersion>(text, EngineProtocol.Json) : null;
    }

    /// <summary>kiln.db の表の形だけを新しくする（ComfyUI も GPU も使わない）。</summary>
    public async Task MigrateAsync(CancellationToken ct = default)
    {
        var (code, _, err) = await RunAsync("migrate", ct).ConfigureAwait(false);
        if (code != 0) throw new EngineException(err.Length > 0 ? err : "生成の記録を新しい形にできませんでした");
    }

    /// <summary>仕事を止めて終わってもらう（MediaShelf を閉じるとき）。時間内に終わらなければ終わらせる。</summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        if (process is not { HasExited: false } p) return;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            if (Running is { } c) await c.CallAsync("engine_stop", ct: cts.Token).ConfigureAwait(false);
            else p.StandardInput.Close();
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException) { }
        await CleanupAsync().ConfigureAwait(false);
        Set(EngineState.Stopped);
    }

    /// <summary>つながりだけ切れた前のエンジンが終わるのを待つ（終わらなければ終わらせる）。同じ kiln.db を 2 つのエンジンで使わない。</summary>
    async Task LeaveOldAsync(CancellationToken ct)
    {
        if (process is not { } old) return;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try { await old.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is InvalidOperationException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { }
        await CleanupAsync().ConfigureAwait(false);
    }

    async Task CleanupAsync()
    {
        var (c, p) = (client, process);
        client = null;
        process = null;
        if (c is not null) await c.DisposeAsync().ConfigureAwait(false);
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        p.Dispose();
    }

    /// <summary>単体の Kiln が開いているか。同じ kiln.db を同時に使うと、同じ予約を二重に生成してしまう。</summary>
    static bool OldKilnRunning()
    {
        var list = Process.GetProcessesByName("kiln");
        foreach (var p in list) p.Dispose();
        return list.Length > 0;
    }

    void Set(EngineState s)
    {
        if (state == s) return;
        state = s;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        job?.Dispose();
        starting.Dispose();
    }
}
