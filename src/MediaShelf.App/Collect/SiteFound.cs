namespace MediaShelf.App.Collect;

/// <summary>サイトの一覧のページから読み取った作品 1 つ（<see cref="SiteItemsView.Show"/> に渡す）。</summary>
/// <param name="Time">再生時間（Rule34Video）。</param>
/// <param name="Author">作者（hitomi.la。何人かいれば「・」でつなぐ）。</param>
/// <param name="Pages">ページ数（分からなければ 0）。</param>
/// <param name="Posted">投稿した日時（分からなければ null。hitomi.la は、あとで作品の記録から読む）。</param>
internal sealed record SiteFound(string Id, string Url, string? Title, string? Thumb = null, string? Preview = null, string? Time = null,
    string? Author = null, int Pages = 0, DateTimeOffset? Posted = null);
