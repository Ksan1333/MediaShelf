namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// ダウンロードの「1 日」。朝 6 時から次の朝 6 時まで（2026-12-16。夜遅くまで見て回るので、日付が変わったあとに届いたものも、その晩の分にする）。
/// </summary>
internal static class DownloadDay
{
    private const int StartHour = 6;

    public static DateOnly Of(DateTimeOffset at) => DateOnly.FromDateTime(at.ToLocalTime().DateTime.AddHours(-StartHour));

    /// <summary>今の時刻（見本の画面・テストでは、決めた時刻に替える）。</summary>
    internal static Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.Now;

    public static DateOnly Today => Of(Now());
}
