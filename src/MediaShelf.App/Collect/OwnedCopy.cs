using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Collect;

/// <summary>サイトの作品と同じ（らしい）、もう持っているもの（2027-01-01 ユーザー希望「既にDLしてるやつはDL前に聞くように」）。</summary>
/// <param name="Path">手元の場所。前に保存したが、今は見つからなければ null。</param>
/// <param name="SameNumber">同じ番号の作品を、前に保存した（false なら、題名が同じだけ）。</param>
/// <param name="More">題名の同じものが、ほかにもある数。</param>
internal sealed record OwnedCopy(string? Path, bool SameNumber, long? Size = null, TimeSpan? Length = null, int? Pages = null, int More = 0);

/// <summary>サイトにあるほうの、分かったこと。</summary>
/// <param name="Quality">画質の高さ（1080 など。分からなければ 0）。</param>
internal sealed record SiteCopy(TimeSpan? Length = null, int? Pages = null, long? Size = null, int Quality = 0);

/// <summary>手元のものとサイトのものを比べる。</summary>
internal static class OwnedCompare
{
    /// <summary>長さの違いを、違う動画とみなさない幅（書き出し方で 1〜2 秒はずれる）。</summary>
    private static bool IsSameLength(TimeSpan mine, TimeSpan site) => (mine - site).Duration() <= TimeSpan.FromSeconds(Math.Max(2, mine.TotalSeconds * 0.01));

    /// <summary>違うと分かったこと（同じか、比べられなければ null）。</summary>
    public static string? DifferenceOf(OwnedCopy mine, SiteCopy site) =>
        mine.Length is { } a && site.Length is { } b && !IsSameLength(a, b) ? "長さが違います"
        : mine.Pages is { } p && site.Pages is { } q && p != q ? "ページ数が違います" : null;

    /// <summary>容量の差（ほとんど同じなら「ほぼ同じ」。比べられなければ空）。</summary>
    public static string SizeNote(long? mine, long? site)
    {
        if (mine is not > 0 || site is not > 0)
            return "";
        var gap = site.Value - mine.Value;
        return Math.Abs(gap) <= mine.Value * 0.01 ? "手元とほぼ同じ" : $"手元より {WorkRow.FormatSize(Math.Abs(gap))} {(gap > 0 ? "大きい" : "小さい")}";
    }

    /// <summary>「3:21」「1:02:03」の長さ（サイトの一覧の表示）。</summary>
    public static TimeSpan? ReadTime(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Split(':') is not { Length: 2 or 3 } parts || !parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit)))
            return null;
        return TimeSpan.FromSeconds(parts.Aggregate(0, (sum, p) => sum * 60 + int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)));
    }
}
