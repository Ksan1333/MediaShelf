using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>日本時間（UTC+9、夏時間なし）の日付計算。</summary>
public static partial class Jst
{
    public static readonly TimeSpan Offset = TimeSpan.FromHours(9);

    /// <summary>日本時間でその日の 0:00 以上・翌日 0:00 未満に入る日付。</summary>
    public static DateOnly DayOf(DateTimeOffset t) => DateOnly.FromDateTime(t.ToOffset(Offset).DateTime);

    public static DateOnly Today(TimeProvider clock) => DayOf(clock.GetUtcNow());

    public static string Format(DateTimeOffset t) =>
        t.ToOffset(Offset).ToString("yyyy/MM/dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// 時差（Z / +09:00 など）が明示された日時だけを読む。時差のない値は推測で変換しない（設計書§3）。
    /// </summary>
    public static bool TryParseWithOffset(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        return HasOffset().IsMatch(text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    [GeneratedRegex(@"[T ]\d{1,2}:\d{2}(?::\d{2}(?:\.\d+)?)?\s*(?:Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex HasOffset();
}
