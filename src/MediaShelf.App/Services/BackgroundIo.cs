using System.Runtime.InteropServices;

namespace MediaShelf.App.Services;

/// <summary>
/// 今のスレッドのディスクの読み書きを低い優先度にする（Windows のバックグラウンド処理モード。THREAD_MODE_BACKGROUND_BEGIN）。
/// 2026-11-23 ユーザー指摘「動画ビュワーや漫画が HDD が重いと読み込みがかなり遅くなる」: 完全バックアップ・中身の照合のコピーと読み比べをこれで動かし、
/// 同じ HDD でビューア・動画が読むファイルを先に通す（crash.log の大きな停止はバックアップ中に集まっていた）。
/// 終わるまで同じスレッドで使い、Dispose で元に戻す（スレッドプールに低い優先度のまま返さない）。
/// </summary>
public sealed class BackgroundIo : IDisposable
{
    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;

    private readonly bool _entered;

    private BackgroundIo() =>
        _entered = OperatingSystem.IsWindows() && SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);

    /// <summary>今のスレッドをバックグラウンド処理モードにする（できなければ何もしない）。</summary>
    public static BackgroundIo Begin() => new();

    /// <summary>fn をバックグラウンド処理モードで動かす。</summary>
    public static T Run<T>(Func<T> fn)
    {
        using var _ = Begin();
        return fn();
    }

    public void Dispose()
    {
        if (_entered)
            SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(nint thread, int priority);
}
