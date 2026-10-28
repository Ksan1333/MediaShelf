namespace MediaShelf.Tests;

/// <summary>WPF 要素を扱うテスト用に、専用の STA スレッドで処理を実行する。</summary>
internal static class StaRunner
{
    public static T Run<T>(Func<T> action)
    {
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new AggregateException(failure);
        return result;
    }
}
