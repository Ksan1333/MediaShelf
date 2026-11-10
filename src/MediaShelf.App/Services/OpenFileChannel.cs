using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.App.Services;

/// <summary>
/// ほかのアプリから「このファイルを開いて」と頼まれたときの受け渡し（<c>MediaShelf.exe --open-file &lt;パス&gt;</c>。v1.13.0）。
/// MediaShelf がもう動いていれば、名前付きパイプでパスを渡して、新しい MediaShelf は画面を出さずに終わる
/// （同じライブラリを 2 つの MediaShelf で開かない）。動いていなければ、ふつうに起動してから開く。
/// </summary>
public static class OpenFileChannel
{
    public const string Argument = "--open-file";

    /// <summary>パイプの名前（利用者ごと。ほかの利用者の MediaShelf には渡さない）。テストでは別の名前を使う。</summary>
    public static string DefaultPipeName => "MediaShelf.OpenFile." + Environment.UserName;

    /// <summary>引数の <c>--open-file &lt;パス&gt;</c> のパス（なければ null）。先頭は exe のパスなので見ない。</summary>
    public static string? PathFromArgs(IReadOnlyList<string> args, bool skipExe = true)
    {
        for (var i = skipExe ? 1 : 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], Argument, StringComparison.OrdinalIgnoreCase) && args[i + 1].Length > 0)
                return args[i + 1];
        }
        return null;
    }

    /// <summary>動いている MediaShelf にパスを渡す。受け取ったら true（動いていない・古い版で受け取れないなら false）。</summary>
    public static bool TrySend(string path, int timeoutMs = 1500, string? pipeName = null)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName ?? DefaultPipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(timeoutMs);
            // 受け取った側が窓を前に出せるようにする（前に出せるのは、今前にいるアプリから起動されたこちら側だけ）
            AllowSetForegroundWindow(AsfwAny);
            var bytes = Encoding.UTF8.GetBytes(path);
            pipe.Write(bytes);
            pipe.Flush();
            pipe.WaitForPipeDrain();
            // 受け取ったしるしの 1 バイトを待つ
            return pipe.ReadByte() == 1;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>ほかの MediaShelf から渡されるパスを待ち受ける（アプリが終わるまで）。受け取ったら onPath を呼ぶ（呼ぶスレッドは決まっていない）。</summary>
    public static void Listen(Action<string> onPath, CancellationToken cancel, string? pipeName = null)
    {
        _ = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(pipeName ?? DefaultPipeName, PipeDirection.InOut, 1,
                        PipeTransmissionMode.Message, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(cancel);
                    using var buffer = new MemoryStream();
                    var chunk = new byte[4096];
                    do
                    {
                        var read = await pipe.ReadAsync(chunk, cancel);
                        if (read == 0)
                            break;
                        buffer.Write(chunk, 0, read);
                    }
                    while (!pipe.IsMessageComplete);
                    var path = Encoding.UTF8.GetString(buffer.ToArray());
                    pipe.WriteByte(1);
                    pipe.Flush();
                    if (path.Length > 0)
                        onPath(path);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                    // 相手が途中で終わった・同じ名前のパイプがほかにある。少し待って待ち受け直す
                    try
                    {
                        await Task.Delay(1000, cancel);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }, cancel);
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
