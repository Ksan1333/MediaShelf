using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.App.Services;

/// <summary>
/// ほかのアプリから「このファイルを開いて」と頼まれたときの受け渡し（<c>MediaShelf.exe --open-file &lt;パス&gt;</c>。v1.13.0）。
/// MediaShelf がもう動いていれば、名前付きパイプでパスを渡して、新しい MediaShelf は画面を出さずに終わる
/// （同じライブラリを 2 つの MediaShelf で開かない）。動いていなければ、ふつうに起動してから開く。
/// 2026-11-22: ふつうの 2 回目の起動も、ここで「前に出て」（<see cref="ActivateMessage"/>）を送って終わる（<see cref="SingleInstance"/>）。
/// </summary>
public static class OpenFileChannel
{
    public const string Argument = "--open-file";

    /// <summary>
    /// 2 回目の起動が送る「窓を前に出して」（2026-11-22）。パスに使えない文字（&lt; &gt;）で囲み、開くファイルのパスと見分ける。
    /// </summary>
    public const string ActivateMessage = "<activate>";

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
        var name = pipeName ?? DefaultPipeName;
        // 受け手のパイプがなければ（MediaShelf が動いていなければ）すぐに諦める。Connect は相手がいないと timeoutMs まで待ち続けるので、
        // エクスプローラーから開くたびに起動が 1.5 秒遅れていた（2026-11-11 ユーザー指摘「エクスプローラーからの立ち上がりが遅く感じる」）
        // 動いている MediaShelf が受け渡しの合間でパイプを作り直しているときだけは、パイプができるまで待つ
        if (!PipeExists(name) && !(OtherAppRunning() && WaitForPipe(name, timeoutMs)))
            return false;
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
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
        // 2 本で待ち受け、1 本が受け取っている間も（作り直している間も）パイプがなくならないようにする（v1.14.0。送る側はパイプがなければすぐ諦める）
        for (var i = 0; i < ListenerCount; i++)
            ListenOne(onPath, cancel, pipeName);
    }

    private const int ListenerCount = 2;

    private static void ListenOne(Action<string> onPath, CancellationToken cancel, string? pipeName)
    {
        _ = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(pipeName ?? DefaultPipeName, PipeDirection.InOut, ListenerCount,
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
                    // 受け取ったしるしを返す前に渡す（2 本で待ち受けているので、続けて送られたパスの順番が入れ替わらないように）
                    if (path.Length > 0)
                        onPath(path);
                    pipe.WriteByte(1);
                    pipe.Flush();
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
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

    /// <summary>この利用者の名前付きパイプがあるか（つながずに、パイプの一覧から探す）。</summary>
    public static bool PipeExists(string name)
    {
        try
        {
            return Directory.EnumerateFiles(@"\\.\pipe\")
                .Any(p => string.Equals(p.AsSpan(@"\\.\pipe\".Length).ToString(), name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true; // 一覧を読めなければ、これまでどおりつないでみる
        }
    }

    private static bool WaitForPipe(string name, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(50);
            if (PipeExists(name))
                return true;
        }
        return false;
    }

    /// <summary>
    /// ほかの MediaShelf が動いているか。KsanHub で入れた MediaShelf の起動用の exe（Velopack の stub。隣に current\ がある）は数えない。
    /// </summary>
    private static bool OtherAppRunning()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(self.ProcessName))
        {
            using (process)
            {
                if (process.Id == self.Id)
                    continue;
                try
                {
                    var exe = process.MainModule?.FileName;
                    if (exe is not null && File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "current", Path.GetFileName(exe))))
                        continue;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // 調べられなければ動いているとみなす
                }
                return true;
            }
        }
        return false;
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(int processId);
}
