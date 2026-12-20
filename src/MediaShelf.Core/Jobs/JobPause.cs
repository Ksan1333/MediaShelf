namespace MediaShelf.Core.Jobs;

/// <summary>
/// 裏の作業を、ファイルの途中でも休ませる。長く読むループが 1 MB ほどごとに <see cref="Checkpoint"/> を呼ぶ
/// （裏の作業の中でなければ何もしない。どの作業の中かは、呼び出しの流れで分かる）。
/// </summary>
public static class JobPause
{
    private static readonly AsyncLocal<JobTurns?> Current = new();

    internal static void Enter(JobTurns turns) => Current.Value = turns;

    /// <summary>今の作業が休む番か。</summary>
    public static bool IsResting => Current.Value is { Job.ShouldRest: true };

    /// <summary>休む番なら、ディスクの札を返して、続けてよくなるまでここで待つ。作業を止めると OperationCanceledException。</summary>
    public static void Checkpoint() => Current.Value?.RestHere();

    /// <summary>ほかを待たせる鍵を持っている間など、途中で止めてはいけない区間。</summary>
    public static T Without<T>(Func<T> work)
    {
        var turns = Current.Value;
        if (turns is null)
            return work();
        Current.Value = null;
        try
        {
            return work();
        }
        finally
        {
            Current.Value = turns;
        }
    }
}
