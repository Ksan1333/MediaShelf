using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.Core.Platform;
using MediaShelf.Recovery;

namespace MediaShelf.Platform;

/// <summary>救出の Helper が返した失敗、または始められなかった理由（そのまま画面に出せる文）。</summary>
public sealed class RecoveryHelperException(string message) : Exception(message);

/// <summary>
/// 管理者で動く <c>MediaShelf.Recovery.Helper</c> を起動して頼む側（ADR 0023）。
/// 生成エンジン（EngineHost）と違い、パイプは本体が作る：管理者で起動したプロセスには標準入力で合言葉を渡せず、
/// 同じユーザーだけにつなぐ .NET の指定（CurrentUserOnly）は権限の高さも比べるため、本体と Helper の間では使えない。
/// 代わりに、パイプの名前に毎回の乱数を入れ、ACL で今のユーザーだけに絞り、つないできた相手が起動した Helper かをプロセスの番号で確かめる。
/// </summary>
public sealed class RecoveryHelper : IAsyncDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly ConcurrentDictionary<long, (TaskCompletionSource<JsonElement> Answer, IProgress<(long Done, long Total)>? Progress)> waiting = new();
    private readonly CancellationTokenSource closing = new();
    private readonly Task reader;
    private long nextId;

    private RecoveryHelper(NamedPipeServerStream pipe)
    {
        this.pipe = pipe;
        reader = Task.Run(ReadLoopAsync);
    }

    /// <summary>既定の置き場（MediaShelf.exe の隣の <c>recovery\</c>）。</summary>
    public static string DefaultExe => Path.Combine(AppContext.BaseDirectory, "recovery", "MediaShelf.Recovery.Helper.exe");

    public bool IsOpen => !reader.IsCompleted;

    /// <summary>Windows の確認（UAC）を出して、管理者で起動する。断られたら <see cref="RecoveryHelperException"/>。</summary>
    public static Task<RecoveryHelper> StartAsync(string exe, CancellationToken ct = default)
    {
        if (!File.Exists(exe))
            throw new RecoveryHelperException("データの救出のファイル（MediaShelf.Recovery.Helper.exe）が見つかりません。MediaShelf を入れ直してください");
        return StartAsync(name => Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, ArgumentList = { "serve", name }, WorkingDirectory = Path.GetDirectoryName(exe)!,
        }), TimeSpan.FromSeconds(30), ct);
    }

    /// <summary>launch は、パイプの名前を受け取って Helper を起動する（テストでは管理者にせずに起動する）。</summary>
    public static async Task<RecoveryHelper> StartAsync(Func<string, Process?> launch, TimeSpan timeout, CancellationToken ct = default)
    {
        var name = "mediashelf-recovery-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var pipe = CreatePipe(name);
        try
        {
            Process? process;
            try
            {
                // UAC の確認が出ている間は戻らないので、呼んだスレッドを止めない
                process = await Task.Run(() => launch(name), ct).ConfigureAwait(false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // ERROR_CANCELLED
            {
                throw new RecoveryHelperException("管理者の許可が出なかったため、始めませんでした");
            }
            catch (Win32Exception ex)
            {
                throw new RecoveryHelperException($"データの救出を始められませんでした: {ex.Message}");
            }
            using (process)
            {
                if (process is null)
                    throw new RecoveryHelperException("データの救出を始められませんでした");
                await WaitForHelperAsync(pipe, process, timeout, ct).ConfigureAwait(false);
            }
            using var hello = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hello.CancelAfter(timeout);
            await PipeFrames.WriteAsync(pipe, new JsonObject { ["protocol"] = HelperProtocol.Version }, hello.Token).ConfigureAwait(false);
            var answer = await PipeFrames.ReadAsync(pipe, hello.Token).ConfigureAwait(false);
            if (!answer.TryGetProperty("hello", out var h) || h.Deserialize<HelperHello>(HelperProtocol.Json) is not { Protocol: HelperProtocol.Version })
                throw new RecoveryHelperException("データの救出の版が、この MediaShelf と合いません。MediaShelf を入れ直してください");
            return new(pipe);
        }
        catch (Exception ex) when (ex is IOException or JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new RecoveryHelperException("データの救出とつながりませんでした");
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>つなげるのは今のユーザーだけ。ネットワーク越しは、同じユーザーでも断る。</summary>
    internal static NamedPipeServerStream CreatePipe(string name)
    {
        using var me = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(me.User!, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private static async Task WaitForHelperAsync(NamedPipeServerStream pipe, Process process, TimeSpan timeout, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(timeout);
        var connected = pipe.WaitForConnectionAsync(stop.Token);
        var died = process.WaitForExitAsync(stop.Token);
        if (await Task.WhenAny(connected, died).ConfigureAwait(false) == died && !connected.IsCompletedSuccessfully && died.IsCompletedSuccessfully)
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await connected.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
            }
            throw new RecoveryHelperException("データの救出が、起動してすぐに終わりました。MediaShelf と同じユーザーの管理者で許可してください");
        }
        await connected.ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var client) || client != process.Id)
            throw new RecoveryHelperException("起動したものとは別のプログラムがつながろうとしたため、やめました");
    }

    /// <summary>頼んで答えを待つ。ct で中止すると、Helper にも中止を伝える。</summary>
    public async Task<T> CallAsync<T>(string command, object? args = null, IProgress<(long Done, long Total)>? progress = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = (answer, progress);
        try
        {
            await SendAsync(id, command, args, ct).ConfigureAwait(false);
            if (reader.IsCompleted)
                throw Gone();
            using (ct.Register(() => _ = CancelAsync(id)))
                return (await answer.Task.WaitAsync(ct).ConfigureAwait(false)).Deserialize<T>(HelperProtocol.Json)!;
        }
        finally
        {
            waiting.TryRemove(id, out _);
        }
    }

    private async Task CancelAsync(long target)
    {
        try
        {
            await SendAsync(Interlocked.Increment(ref nextId), "cancel", new IdArgs(target), CancellationToken.None).ConfigureAwait(false);
        }
        catch (RecoveryHelperException)
        {
            // もう終わっている
        }
    }

    private async Task SendAsync(long id, string command, object? args, CancellationToken ct)
    {
        var message = new JsonObject { ["id"] = id, ["cmd"] = command, ["args"] = args is null ? new JsonObject() : JsonSerializer.SerializeToNode(args, args.GetType(), HelperProtocol.Json) };
        await writing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PipeFrames.WriteAsync(pipe, message, CancellationToken.None).ConfigureAwait(false); // 途中で切ると電文が壊れる
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw Gone();
        }
        finally
        {
            writing.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var m = await PipeFrames.ReadAsync(pipe, closing.Token).ConfigureAwait(false);
                if (m.TryGetProperty("event", out _))
                {
                    var data = m.GetProperty("data");
                    if (waiting.TryGetValue(data.GetProperty("id").GetInt64(), out var running))
                        running.Progress?.Report((data.GetProperty("done").GetInt64(), data.GetProperty("total").GetInt64()));
                }
                else if (waiting.TryGetValue(m.GetProperty("id").GetInt64(), out var asked))
                {
                    if (m.TryGetProperty("err", out var error))
                        asked.Answer.TrySetException(new RecoveryHelperException(error.GetString() ?? "失敗しました"));
                    else
                        asked.Answer.TrySetResult(m.GetProperty("ok"));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
        }
        finally
        {
            foreach (var (answer, _) in waiting.Values)
                answer.TrySetException(Gone());
        }
    }

    private static RecoveryHelperException Gone() => new("データの救出とのつながりが切れました");

    /// <summary>つながりを切る。Helper は、切れたら自分で終わる（管理者のプロセスなので、本体からは終わらせられない）。</summary>
    public async ValueTask DisposeAsync()
    {
        await closing.CancelAsync().ConfigureAwait(false);
        await pipe.DisposeAsync().ConfigureAwait(false);
        await reader.ConfigureAwait(false);
        closing.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
}
