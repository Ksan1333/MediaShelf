using MediaShelf.Collecting;

namespace MediaShelf.App.Services;

// ---- 保存したページにあった作者・タグ・投稿した日（読むのは Collect/Downloads。覚えるのは collect.db の item_tag） ----
public sealed partial class LibraryService
{
    /// <summary>
    /// 保存したファイルの作品に、ページにあった作者・タグ・投稿した日を付ける。手で直した作者と日付・手で外したタグは変えない。
    /// もう付けてあれば何もしないので、走査のたびに呼んでよい。
    /// </summary>
    /// <param name="translate">サイトのタグの名前を、ライブラリのタグの名前にする。</param>
    /// <returns>付ける作品（もう付いていたものも）。</returns>
    public IReadOnlyCollection<string> ApplyPageInfo(IEnumerable<(string RootId, string RelativePath, PageInfo Info)> saved, Func<string, string> translate)
    {
        var authors = new Dictionary<string, IReadOnlyList<string>>();
        var tags = new Dictionary<string, IReadOnlyList<string>>();
        var dates = new Dictionary<string, string>();
        var works = new HashSet<string>();
        foreach (var (rootId, path, info) in saved)
        {
            if (store.FindWorkOfFile(rootId, path) is not { } id)
                continue; // ファイルが 1 つの作品になっていない（フォルダーで 1 作品にしている・もうない）
            works.Add(id);
            if (info.Authors.Count > 0)
                authors[id] = info.Authors;
            if (info.Tags.Count > 0)
                tags[id] = [.. info.Tags.Select(translate)];
            if (info.Posted is { } day)
                dates[id] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }
        store.SetPageAuthors(authors);
        store.SetPageDates(dates);
        if (tags.Count > 0)
            store.ApplyAutoTags(tags);
        return works;
    }

    /// <summary>作品に自動で付けたタグ（サイトから付けたもの）。</summary>
    public IReadOnlyList<string> AutoTagsOf(string workId) => store.GetAutoTags(workId);
}
