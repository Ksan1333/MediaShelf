using MediaShelf.Collecting;
using System.Diagnostics;
using System.IO;

namespace MediaShelf.App.Collect;

/// <summary>
/// 落ちたときに原因を調べられるよう、起動・終了と予期しないエラーをデータフォルダの crash.log に残す。
/// 「起動」のあとに「終了」がなければ、例外の記録もないまま外から終わらされた（強制終了など）と分かる。
/// </summary>
static class CrashLog
{
    const long MaxBytes = 1_000_000;
    static readonly object gate = new();
    static string? path;

    public static void Start(string folder)
    {
        if (path is not null) return; // 2026-11-13: 起動の初めに App が始める（集めるの画面を開いていなくても残す）。2 度目は何もしない
        Directory.CreateDirectory(folder);
        path = Path.Combine(folder, "crash.log");
        var version = typeof(CrashLog).Assembly.GetName().Version;
        Write($"起動 版 {version} pid {Environment.ProcessId}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Write($"未処理の例外（終了する={e.IsTerminating}）\n{e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Write($"待たれていないタスクの例外\n{e.Exception}");
            e.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Write($"終了 終了コード {Environment.ExitCode}");
    }

    public static void Write(string text)
    {
        if (path is null) return;
        try
        {
            lock (gate)
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy/MM/dd HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {text}{Environment.NewLine}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
    }
}
