using System.Diagnostics;
using System.Globalization;

namespace MediaShelf.Playback;

/// <summary>
/// 動画を開き始めてから最初のコマが出るまでを測る。再生部品（mpv）の記録を受け取り、間のあいた所を「どこで待ったか」として覚える。
/// ファイルの名前が入らないように、記録の文は記号・日本語の手前までの英数字だけを使う。
/// </summary>
internal sealed class OpeningWatch
{
    /// <summary>これより（秒）短い間は、待ったとみなさない。</summary>
    private const double Notable = 0.15;

    private readonly long _began = Stopwatch.GetTimestamp();
    private readonly List<(double Seconds, string After)> _waits = [];
    private double _lastAt;
    private string _last = "開く命令";

    /// <summary>ファイルを開き終えた時刻（秒）。</summary>
    public double? File { get; private set; }

    private double Now => Stopwatch.GetElapsedTime(_began).TotalSeconds;

    public void OnLoaded() => File ??= Now;

    public void OnLog(string part, string text) => OnLog(Now, part, text);

    internal void OnLog(double at, string part, string text)
    {
        if (at - _lastAt >= Notable)
            _waits.Add((at - _lastAt, _last));
        (_lastAt, _last) = (at, $"{part}「{Plain(text)}」");
    }

    public OpeningTimes Finish() => Finish(Now);

    internal OpeningTimes Finish(double at)
    {
        if (at - _lastAt >= Notable)
            _waits.Add((at - _lastAt, _last));
        var slow = _waits.OrderByDescending(w => w.Seconds).Take(3)
            .Select(w => $"{w.After} のあと {w.Seconds.ToString("0.0", CultureInfo.InvariantCulture)}");
        return new OpeningTimes(File ?? at, at, _waits.Count == 0 ? null : string.Join("、", slow));
    }

    /// <summary>記録の文の初めの、英数字と空白だけの所（パス・題名の手前まで）。</summary>
    internal static string Plain(string text)
    {
        var length = 0;
        while (length < text.Length && length < 48 && (char.IsAsciiLetterOrDigit(text[length]) || text[length] is ' ' or '-' or '_' or '.'))
            length++;
        return text[..length].Trim();
    }
}
