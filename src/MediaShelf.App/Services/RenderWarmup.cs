using System.Windows.Media;
using System.Windows.Threading;

namespace MediaShelf.App.Services;

/// <summary>
/// 起動のいちばん最初に、WPF の描画の準備（グラフィックの初期化）を別のスレッドで始めておく
/// （2026-12-15 ユーザー「1~8はなおしてほしい」の 5: 起動で画面が止まる時間）。
/// WPF は最初の部品を作るとき、描画の準備が終わるまで画面のスレッドを待たせる（この PC で 0.18 秒。PC が冷えているときの記録では 0.8 秒以上）。
/// 準備はプロセスに 1 つなので、設定や DB を読んでいる間に済ませておけば、画面のスレッドはほとんど待たない。
/// 準備だけのスレッドなので、窓を出したら終わらせる（それまではメッセージを受け取り続け、ほかのアプリからの知らせを止めない）。
/// </summary>
internal sealed class RenderWarmup
{
    private static RenderWarmup? _current;

    private readonly Thread _thread;
    private volatile Dispatcher? _dispatcher;
    private volatile bool _stopped;

    private RenderWarmup()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MediaShelf.RenderWarmup" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>始める（Program が、ふつうに起動すると決めたあとで 1 度だけ呼ぶ）。</summary>
    public static void Start()
    {
        var warmup = new RenderWarmup();
        _current = warmup;
        warmup._thread.Start();
    }

    /// <summary>終わらせる（窓を出したあと。始めていなければ何もしない。終わるのは待たない）。</summary>
    public static void Stop() => StopCurrent();

    /// <summary>終わらせて、そのスレッドを返す（テストで終わったことを確かめる）。</summary>
    internal static Thread? StopCurrent()
    {
        if (Interlocked.Exchange(ref _current, null) is not { } warmup)
            return null;
        warmup._stopped = true;
        warmup._dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
        return warmup._thread;
    }

    private void Run()
    {
        try
        {
            _dispatcher = Dispatcher.CurrentDispatcher;
            _ = RenderCapability.Tier; // このスレッドの描画の受け口を作り、準備が終わるのを待つ
            if (!_stopped)
                Dispatcher.Run();
            else
                Dispatcher.CurrentDispatcher.InvokeShutdown();
        }
        catch (Exception)
        {
            // 準備できなくても、画面のスレッドが自分で準備する（前と同じ）
        }
    }
}
