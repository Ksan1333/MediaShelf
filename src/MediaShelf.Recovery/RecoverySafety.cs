namespace MediaShelf.Recovery;

/// <summary>
/// 元のディスクに書かないための決まり（docs/design/data-recovery.md「守ること」・ADR 0023）。物理ディスクの番号だけで決める。
/// 番号が分からないときは、安全なほう（拒む）に倒す。
/// </summary>
public static class RecoverySafety
{
    /// <summary>読み出し元のディスクを選べない理由。選べれば null。</summary>
    public static string? RefuseSource(IReadOnlyCollection<int> source, IReadOnlyCollection<int> system)
    {
        if (source.Count == 0 || system.Count == 0)
            return "どの物理ディスクにあるか分からないため、選べません";
        return source.Intersect(system).Any() ? "Windows が入っているディスクは選べません。ディスクを外して、別の PC につないでください" : null;
    }

    /// <summary>書き出し先を選べない理由。選べれば null。同じ物理ディスクの別のパーティションも拒む。</summary>
    public static string? RefuseDestination(IReadOnlyCollection<int> source, IReadOnlyCollection<int> destination)
    {
        if (source.Count == 0 || destination.Count == 0)
            return "どの物理ディスクにあるか分からないため、書き出し先にできません";
        return source.Intersect(destination).Any() ? "救出するディスクと同じディスクには書き出せません。別のディスクを選んでください" : null;
    }
}
