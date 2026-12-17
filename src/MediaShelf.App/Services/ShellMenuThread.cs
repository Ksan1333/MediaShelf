using System.Windows.Threading;

namespace MediaShelf.App.Services;

/// <summary>
/// エクスプローラーの右クリックの項目（<see cref="Platform.ShellContextMenu"/>）を読み、実行するスレッド。
/// ほかのアプリが足した部品は、遅い・返ってこないことがあるので、画面のスレッドでは動かさない。返ってこないときは、次から新しいスレッドを使う。
/// </summary>
internal static class ShellMenuThread
{
    /// <summary>これより長く返ってこなければ、そのスレッドはあてにしない（確認の窓を出している間も、ここで止まる）。</summary>
    private const long StuckAfter = 4000;

    private static readonly Lock Gate = new();
    private static Worker? _worker;

    private sealed class Worker(Dispatcher dispatcher)
    {
        public Dispatcher Dispatcher { get; } = dispatcher;

        /// <summary>今の仕事を始めた時刻（休んでいれば 0）。</summary>
        public long BusySince;
    }

    /// <summary>メニュー 1 つ分の仕事場（作ったスレッドで読み、実行しなければならないので、同じスレッドを使い続ける）。</summary>
    public sealed class Place
    {
        private readonly Worker _home = Current();

        public Task<T> Run<T>(Func<T> work) => _home.Dispatcher.InvokeAsync(() =>
        {
            Volatile.Write(ref _home.BusySince, Environment.TickCount64);
            try
            {
                return work();
            }
            finally
            {
                Volatile.Write(ref _home.BusySince, 0);
            }
        }).Task;
    }

    private static Worker Current()
    {
        lock (Gate)
        {
            if (_worker is { } now && Volatile.Read(ref now.BusySince) is var since && (since == 0 || Environment.TickCount64 - since < StuckAfter))
                return now;
            var ready = new TaskCompletionSource<Dispatcher>();
            var thread = new Thread(() =>
            {
                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run(); // 実行したものが出す窓のために、知らせを回し続ける
            }) { IsBackground = true, Name = "ShellMenu" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return _worker = new Worker(ready.Task.GetAwaiter().GetResult());
        }
    }
}
