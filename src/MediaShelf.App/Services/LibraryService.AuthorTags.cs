using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>作品の作者が変わった（from のタグを to に付け替える）。</summary>
public sealed record AuthorRetag(string WorkId, string From, string To);

// ---- 作者のタグ「作者:名前」（ADR 0032） ----
public sealed partial class LibraryService
{
    /// <summary>作品に作者のタグを付ける。前に付けて、手で外したものは付け直さない。新しく付けた数を返す。</summary>
    public int AddAuthorTags(IReadOnlyDictionary<string, IReadOnlyList<string>> tagsByWork)
    {
        var added = 0;
        if (tagsByWork.Count > 0)
            RetryWhileBusy(() => added = store.ApplyAutoTags(tagsByWork));
        return added;
    }

    /// <summary>作者のフォルダーを移ったなどで作者の変わった作品のタグを付け替える。付け替えた作品の ID を返す（前の作者のタグのない作品は、そのまま）。</summary>
    public IReadOnlyList<string> RetagAuthors(IReadOnlyList<AuthorRetag> retags)
    {
        if (retags.Count == 0)
            return [];
        var tags = ListWorks(retags.Select(r => r.WorkId).ToHashSet(StringComparer.Ordinal)).ToDictionary(w => w.Id, w => w.Tags, StringComparer.Ordinal);
        var changed = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var (id, from, to) in retags)
        {
            bool IsFrom(string tag) => AuthorTags.NameOf(tag) is { } name && AuthorFolders.Key(name) == AuthorFolders.Key(from);
            if (AuthorTags.Of(to) is { } next && tags.TryGetValue(id, out var now) && now.Any(IsFrom))
                changed[id] = tags[id] = [.. now.Where(t => !IsFrom(t)), next];
        }
        if (changed.Count > 0)
            RetryWhileBusy(() => store.SetWorkTags(changed));
        return [.. changed.Keys];
    }

    /// <summary>作者の名前の変更・統合に、作者のタグを付いていかせる。to のタグがもうあれば、1 つにまとめる。変えたら true。</summary>
    public bool RenameAuthorTag(string from, string to)
    {
        if (AuthorTags.Of(to) is not { } next)
            return false;
        var key = AuthorFolders.Key(from);
        var changed = false;
        RetryWhileBusy(() =>
        {
            foreach (var tag in store.GetTagInfos(withCounts: false).Where(t => t.Name != next && AuthorTags.NameOf(t.Name) is { } name && AuthorFolders.Key(name) == key))
            {
                if (store.GetTagInfos(withCounts: false).FirstOrDefault(t => t.Id != tag.Id && TagNames.Key(t.Name) == TagNames.Key(next)) is { } same)
                    store.MergeTag(tag.Id, same.Id);
                else
                    store.RenameTag(tag.Id, next);
                changed = true;
            }
        });
        return changed;
    }
}
