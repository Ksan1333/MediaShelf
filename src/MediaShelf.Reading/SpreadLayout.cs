namespace MediaShelf.Reading;

/// <summary>
/// 見開きの組み方（§5.5）。各組は読む順のページ番号（1〜2 個）。
/// 表紙単独のときは 1 ページ目だけで 1 組にし、2 ページ目から 2 枚ずつ組む。右綴じ・左綴じは並べる側（画面）が決める。
/// </summary>
public static class SpreadLayout
{
    public static IReadOnlyList<int[]> Build(int pageCount, bool spread, bool coverAlone)
    {
        var spreads = new List<int[]>();
        if (!spread)
        {
            for (var i = 0; i < pageCount; i++)
                spreads.Add([i]);
            return spreads;
        }
        var page = 0;
        if (coverAlone && pageCount > 0)
            spreads.Add([page++]);
        for (; page < pageCount; page += 2)
            spreads.Add(page + 1 < pageCount ? [page, page + 1] : [page]);
        return spreads;
    }

    /// <summary>そのページを含む組の番号（範囲外なら近い端）。</summary>
    public static int IndexOfPage(IReadOnlyList<int[]> spreads, int page)
    {
        if (spreads.Count == 0)
            return 0;
        for (var i = 0; i < spreads.Count; i++)
        {
            if (spreads[i].Contains(page))
                return i;
        }
        return page < 0 ? 0 : spreads.Count - 1;
    }
}
