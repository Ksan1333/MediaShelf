namespace MediaShelf.Collecting;

/// <summary>Web の URL の見分け方（2026-12-17 に「URL から保存」をなくしたとき、ほかでも使うものだけをここに残した）。</summary>
public static class WebUrl
{
    /// <summary>Web の URL か（http / https）。前後の空白は除いてから渡す。</summary>
    public static bool IsValidUrl(string? text, out string url)
    {
        url = "";
        if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return false;
        url = u.ToString();
        return true;
    }

    /// <summary>前の版の「URL から保存」の作品の ID か（16 桁の16進数）。履歴に残っているものを読む。</summary>
    public static bool IsValidId(string id) => id.Length == 16 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>同じサイトか（ページ全体の移動を広告と見分けるため）。ホスト名の末尾 2 つ（example.com）で比べる。</summary>
    public static bool IsSameSite(string url, string pageUrl)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var a) || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var b)) return false;
        static string Site(string host) { var p = host.ToLowerInvariant().Split('.'); return p.Length <= 2 ? host.ToLowerInvariant() : string.Join('.', p[^2..]); }
        return Site(a.Host) == Site(b.Host);
    }
}
