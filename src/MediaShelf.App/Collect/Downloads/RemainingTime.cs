namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 届き終わるまでの時間の見込み（2026-12-16）。サイトごとに、この起動で届いたものにかかった時間の真ん中の値 × 残り ÷ 同時に進める数。
/// サイトどうしは並んで進むので、いちばん長いサイトの時間にする。まだ 2 件届いていないサイトが残っている間は分からない（null）。
/// </summary>
internal static class RemainingTime
{
    private const int Samples = 2;

    public static TimeSpan? Estimate(IEnumerable<DownloadJob> jobs, Func<string, int> limitFor)
    {
        var longest = TimeSpan.Zero;
        foreach (var site in jobs.GroupBy(j => j.Source))
        {
            var left = site.Where(j => j.IsActive && !j.SitePaused && !j.Withdrawn).ToList();
            if (left.Count == 0)
                continue;
            var took = site.Where(j => j is { State: DownloadState.Completed, StartedAt: not null, CompletedAt: not null })
                .Select(j => j.CompletedAt!.Value - j.StartedAt!.Value).Where(t => t > TimeSpan.Zero).Order().ToList();
            if (took.Count < Samples)
                return null;
            var one = took[took.Count / 2];
            // 保存中のものは、残っている分だけ
            var work = left.Sum(j => j.State == DownloadState.Downloading && j.Progress >= 0 ? 1 - j.Progress / 100 : 1);
            var time = one * Math.Max(left.Max(j => j.State == DownloadState.Downloading && j.Progress >= 0 ? 1 - j.Progress / 100 : 1), work / Math.Max(1, limitFor(site.Key)));
            if (time > longest)
                longest = time;
        }
        return longest > TimeSpan.Zero ? longest : null;
    }

    /// <summary>「残り 6分くらい」。</summary>
    public static string Text(TimeSpan time) => time.TotalSeconds < 60 ? "残り 1分たらず"
        : time.TotalMinutes < 59.5 ? $"残り {Math.Round(time.TotalMinutes):0}分くらい"
        : time.TotalHours < 24 ? $"残り {(int)Math.Round(time.TotalMinutes / 10) / 6}時間{(Math.Round(time.TotalMinutes / 10) % 6 is > 0 and var tens ? $"{tens * 10:0}分" : "")}くらい"
        : "残り 1日より長くかかります";
}
