namespace MediaShelf.App.Services;

/// <summary>受け取った値をそのまま渡す（同じスレッドで。Progress&lt;T&gt; のように UI スレッドへ送らない）。</summary>
internal sealed class ProgressRelay<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
