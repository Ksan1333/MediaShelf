namespace MediaShelf.Core.Model;

/// <summary>話した言葉を 1 続きの字の並びにしたものと、その字の場所ごとの時刻。</summary>
internal sealed class SpokenTimes
{
    private readonly IReadOnlyList<TimedLine> _spoken;
    private readonly int[] _lines;

    public SpokenTimes(IReadOnlyList<TimedLine> spoken)
    {
        _spoken = spoken;
        (Text, _lines) = ScriptAlign.Join(spoken.Select(l => ScriptAlign.Letters(l.Text)));
    }

    public string Text { get; }

    /// <summary>この場所の字を話す時刻（ミリ秒）。言葉ごとの時刻があればそれで、なければ行の中を字数で割って出す。</summary>
    public int At(int position)
    {
        var index = LineOf(position);
        var line = _spoken[index];
        var length = _lines[index + 1] - _lines[index];
        if (WordTimes.At(line.Words, position - _lines[index], length) is { } known)
            return line.StartMs + known;
        var end = Math.Max(line.StartMs, line.EndMs ?? (index + 1 < _spoken.Count ? _spoken[index + 1].StartMs : line.StartMs + 3000));
        return length <= 0 ? line.StartMs : line.StartMs + (int)((end - line.StartMs) * (double)(position - _lines[index]) / length);
    }

    /// <summary>
    /// 字数で割り振った場所が、聞き取った行の始まりのすぐ近く（<see cref="Near"/> 字まで）なら、その始まりにする。
    /// 前の行の終わりの字に当たると、間をまたいで早く出てしまうため。
    /// </summary>
    public int NearLineStart(int position)
    {
        var index = LineOf(position);
        return index + 1 < _spoken.Count && _lines[index + 1] - position <= Near ? _lines[index + 1]
            : position - _lines[index] <= Near ? _lines[index] : position;
    }

    private const int Near = 4;

    /// <summary>この場所の字に、言葉ごとの時刻があるか。</summary>
    public bool IsExact(int position) => _spoken[LineOf(position)].Words is { Length: > 0 };

    private int LineOf(int position)
    {
        var index = Array.BinarySearch(_lines, position);
        if (index < 0)
            index = ~index - 1;
        while (index + 1 < _lines.Length - 1 && _lines[index + 1] == position)
            index++; // 文字のない文（音だけの字幕など）は飛ばす
        return Math.Min(index, _spoken.Count - 1);
    }
}
