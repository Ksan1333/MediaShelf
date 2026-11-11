using System.Windows.Threading;

namespace MediaShelf.App.Services;

/// <summary>
/// 進み具合を、UI スレッドへ 0.1 秒に 1 回だけ渡す（重複の画面から。v1.14.1 でバックアップ・走査・移動などにも使う。
/// 2026-11-11 ユーザー指摘「バックアップ中に重い」: 写しは 1 MB ごとに報告するので、そのまま渡すと 1 秒に数百回も画面を書き換えていた）。
/// 間の報告は捨てるが、いちばん新しい値は少し遅れて必ず渡す（最後の進み具合が画面に残らないことがないように）。
/// 画面のないとき（テスト）は、報告したスレッドでそのまま渡す。
/// </summary>
public sealed class ThrottledProgress<T>(Action<T> report, int intervalMs = 100) : IProgress<T>
{
    private readonly Dispatcher? _dispatcher = System.Windows.Application.Current?.Dispatcher;
    private readonly Lock _gate = new();
    private T _latest = default!;
    private bool _pending;
    private long _lastDelivered = long.MinValue / 2;

    public void Report(T value)
    {
        if (_dispatcher is null)
        {
            report(value);
            return;
        }
        long wait;
        lock (_gate)
        {
            _latest = value;
            if (_pending)
                return; // 渡す予定の回に、この値も乗る
            _pending = true;
            wait = Math.Max(0, _lastDelivered + intervalMs - Environment.TickCount64);
        }
        if (wait == 0)
            Post();
        else
            _ = Task.Delay(TimeSpan.FromMilliseconds(wait)).ContinueWith(_ => Post(), TaskScheduler.Default);
    }

    private void Post() => _dispatcher!.InvokeAsync(Deliver, DispatcherPriority.Background); // 入力や描画を先に

    private void Deliver()
    {
        T value;
        lock (_gate)
        {
            _pending = false;
            _lastDelivered = Environment.TickCount64;
            value = _latest;
        }
        report(value);
    }
}
