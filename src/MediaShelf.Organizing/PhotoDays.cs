namespace MediaShelf.Organizing;

/// <summary>続けて撮った日のまとまり（旅行・イベント）。</summary>
public sealed record PhotoTrip(DateOnly From, DateOnly To, int Count);

/// <summary>写真の日付から「○年前の今日」と「まとまりの提案」を選ぶ。</summary>
public static class PhotoDays
{
    /// <summary>この日数までずれていても「今日」とする。</summary>
    public const int Around = 3;

    /// <summary>まとまりと見なす枚数と、いちばん長い日数。</summary>
    internal const int TripPhotos = 20, TripDays = 14;

    /// <summary>何年前の今日ごろに撮ったか（前後 <see cref="Around"/> 日。1 年以上前。違えば 0）。</summary>
    public static int YearsAgo(DateOnly taken, DateOnly today)
    {
        // 年をまたぐ（今日が 1 月 1 日で、撮ったのが 12 月 30 日）こともあるので、前後の年とも比べる
        for (var years = today.Year - taken.Year - 1; years <= today.Year - taken.Year + 1; years++)
            if (years > 0 && Math.Abs(today.AddYears(-years).DayNumber - taken.DayNumber) <= Around)
                return years;
        return 0;
    }

    /// <summary>
    /// 1 日もあけずに続けて撮った日のうち、ふだんより多いまとまり（多い順）。1 日だけでも、<see cref="TripPhotos"/> 枚あればまとまり。
    /// 毎日撮っていて <see cref="TripDays"/> 日より長く続くものは、まとまりではないので出さない。
    /// </summary>
    public static IReadOnlyList<PhotoTrip> Trips(IEnumerable<DateOnly> days)
    {
        var trips = new List<PhotoTrip>();
        PhotoTrip? open = null;
        foreach (var day in days.GroupBy(d => d).OrderBy(g => g.Key))
        {
            if (open is not null && day.Key.DayNumber - open.To.DayNumber <= 1)
                open = open with { To = day.Key, Count = open.Count + day.Count() };
            else
            {
                Keep(open);
                open = new(day.Key, day.Key, day.Count());
            }
        }
        Keep(open);
        return [.. trips.OrderByDescending(t => t.Count).ThenByDescending(t => t.From)];

        void Keep(PhotoTrip? trip)
        {
            if (trip is not null && trip.Count >= TripPhotos && trip.To.DayNumber - trip.From.DayNumber < TripDays)
                trips.Add(trip);
        }
    }
}
