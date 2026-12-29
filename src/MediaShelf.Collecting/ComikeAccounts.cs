using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>
/// 即売会のサークルに自分で入れた X・pixiv（2026-12-29 ユーザー「X のリンクや pixiv のリンクを入力し登録することができない」）。
/// 一覧に載っていないか、違っているときに使う。一覧とは別に置き、読むたびに重ねるので、取り直しても残る。
/// </summary>
/// <param name="X">X の名前（@ なし）。</param>
/// <param name="Pixiv">pixiv のユーザーの番号。</param>
public sealed partial record ComikeAccounts(string? X = null, string? Pixiv = null)
{
    public IReadOnlyList<string> Urls => [.. new[] { X is null ? null : $"https://x.com/{X}", Pixiv is null ? null : $"https://www.pixiv.net/users/{Pixiv}" }.OfType<string>()];

    /// <summary>文字の中の、X と pixiv のアカウントのページ（同じサイトが 2 つあれば、あとのもの。なければ null）。投稿と作品の URL は、だれのものかを決めたことにしない。</summary>
    public static ComikeAccounts? Find(string? text)
    {
        var found = new ComikeAccounts();
        foreach (Match m in Pattern().Matches(text ?? ""))
            if (PostLink.Find(m.Value).Count == 0 && CreatorAccounts.Parse(m.Groups["page"].Value) is { } account)
                found = account.Source == Sources.X ? found with { X = account.Url.Split('/')[^1] } : account.Source == Sources.Pixiv ? found with { Pixiv = account.AccountId } : found;
        return found == new ComikeAccounts() ? null : found;
    }

    /// <summary>一覧のサークルに重ねる（入れていないほうは、一覧のまま）。</summary>
    public ComikeCircle On(ComikeCircle circle) => circle with { X = X ?? circle.X, Pixiv = Pixiv ?? circle.Pixiv };

    [GeneratedRegex(@"(?<![A-Za-z0-9_.-])(?:(?:www|mobile|touch)\.)?(?<page>(?:(?:x|twitter)\.com|pixiv\.net)/[A-Za-z0-9_./?=&%~-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
