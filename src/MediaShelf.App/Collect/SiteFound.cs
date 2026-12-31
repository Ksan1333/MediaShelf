using System.Globalization;

namespace MediaShelf.App.Collect;

/// <summary>サイトの一覧のページから読み取った作品 1 つ（<see cref="SiteItemsView.Show"/> に渡す）。</summary>
/// <param name="Time">再生時間（Rule34Video）。</param>
/// <param name="Author">作者（hitomi.la。何人かいれば「・」でつなぐ。Pawchive は、あとで作者の一覧から引く）。</param>
/// <param name="Pages">ページ数（分からなければ 0）。</param>
/// <param name="Posted">投稿した日時（Pawchive。分からなければ null。hitomi.la は、あとで作品の記録から読む）。</param>
internal sealed record SiteFound(string Id, string Url, string? Title, string? Thumb = null, string? Preview = null, string? Time = null,
    string? Author = null, int Pages = 0, DateTimeOffset? Posted = null)
{
    /// <summary>ページに書いてある投稿の日時（「2026-12-30 15:04:05」の形）。サイトの表示・保存するファイルの名前と同じ日になるように、時差は直さない。読めなければ null。</summary>
    internal static DateTimeOffset? ReadPosted(string? text) =>
        text is { Length: >= 10 and <= 40 } && DateTime.TryParseExact(text[..Math.Min(19, text.Length)].Replace('T', ' '), ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ? new DateTimeOffset(at) : null;

    /// <summary>並べて見せる投稿日（今年なら「12/30」、前の年なら「2025/12/30」。分からなければ空）。</summary>
    internal static string DayText(DateTimeOffset? posted) =>
        posted?.LocalDateTime is { } at ? at.ToString(at.Year == DateTime.Now.Year ? "M/d" : "yyyy/M/d", CultureInfo.InvariantCulture) : "";
}
