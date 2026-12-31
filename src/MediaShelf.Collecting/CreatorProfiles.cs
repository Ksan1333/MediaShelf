namespace MediaShelf.Collecting;

/// <summary>
/// 作者のプロフィール（X・pixiv）を読んで、載っているリンクを集める。リンクに本人の別のプロフィール（pixiv に載っている X など）があれば、続けて読む。
/// 2026-12-31 ユーザー指摘「作者を登録したときに、自動で関連サイトが登録されない」: 前は X のプロフィールだけで、X のない作者は何も調べなかった。
/// </summary>
public static class CreatorProfiles
{
    /// <summary>1 人について読むプロフィールの数（はじめから登録してあるものは、これより多くても全部読む）。</summary>
    public const int Limit = 4;

    /// <summary>プロフィールのリンクを読めるサイトか。</summary>
    public static bool CanRead(AccountRef account) => account.Source is Sources.X or Sources.Pixiv;

    /// <param name="accounts">作者に登録してあるアカウント。</param>
    /// <param name="read">そのプロフィールに載っているリンク。</param>
    /// <param name="expand">短縮 URL を元に戻す（戻せなければ null）。</param>
    /// <param name="isOthers">ほかの作者のもの・この作者から外したもの（続けて読まない）。</param>
    /// <returns>載っていたリンク（短縮 URL は元に戻したもの）。</returns>
    public static async Task<List<string>> ReadAsync(IEnumerable<AccountRef> accounts, Func<AccountRef, Task<IReadOnlyList<string>>> read,
        Func<string, Task<string?>> expand, Func<AccountRef, bool> isOthers)
    {
        var links = new List<string>();
        var rest = new Queue<AccountRef>(accounts.Where(CanRead));
        var known = rest.Select(a => (a.Source, a.AccountId)).ToHashSet();
        while (rest.TryDequeue(out var account))
            foreach (var link in await read(account))
            {
                if (await expand(link) is not { } url || links.Contains(url)) continue;
                links.Add(url);
                if (known.Count < Limit && CreatorLinks.ToProfileAccount(url) is { } next && CanRead(next) && !known.Contains((next.Source, next.AccountId)) && !isOthers(next))
                {
                    known.Add((next.Source, next.AccountId));
                    rest.Enqueue(next);
                }
            }
        return links;
    }
}
