using System.Diagnostics;
using System.IO;
using System.Text;

namespace MediaShelf.App.Services;

/// <summary>ffmpeg などの道具を、窓を出さずに低い優先度で動かす。</summary>
internal static class ToolProcess
{
    /// <summary>終わるまで待って、終わりの番号と、書き出した文の最後のほうを返す。止めると道具も終わらせて OperationCanceledException。</summary>
    /// <param name="line">標準エラーの 1 行ごと（進み具合を読む）。</param>
    public static (int Code, string Errors) Run(string exe, IEnumerable<string> arguments, string? directory, Action<string>? line, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = directory ?? "",
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException($"{Path.GetFileName(exe)} を起動できませんでした");
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // もう終わっている
        }
        using var stop = cancel.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            {
            }
        });
        using var rest = ProcessRest.Follow(process);
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None); // 読まないと、道具が書けずに止まる
        var last = new Queue<string>();
        while (process.StandardError.ReadLine() is { } text)
        {
            line?.Invoke(text);
            if (string.IsNullOrWhiteSpace(text))
                continue;
            last.Enqueue(text.Trim());
            if (last.Count > 20)
                last.Dequeue();
        }
        output.GetAwaiter().GetResult();
        process.WaitForExit();
        cancel.ThrowIfCancellationRequested();
        return (process.ExitCode, string.Join("\n", last));
    }
}
