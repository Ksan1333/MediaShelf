using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

// ---- 作者をタグ「作者:名前」として残す（2027-01-02 ユーザー希望「作者もタグとして保存したい。フォルダで分けるという概念を消したいから」。ADR 0032）----
// 作者のフォルダー・@tmp のフォルダー・登録した作者・付けた作者・調べた作者から分かる作者を、作品のタグにする。ファイルの名前から読んだだけの作者は、
// 当てにならないので使わない。手で外したタグは付け直さない。タグがあれば、作者別も作品の「作者」もタグで決める（AuthorsOf・AuthorTags.NamesOf）。
public sealed partial class ShellViewModel
{
    /// <summary>作品が変わってから、作者のタグを付けるまで待つ時間（続けて変わった分をまとめる）。</summary>
    internal TimeSpan AuthorTagDelay { get; set; } = TimeSpan.FromSeconds(3);

    private bool _tagsAuthors, _authorTagsWaiting, _registeredRead;

    /// <summary>作者のフォルダーを移った作品など、次に作者のタグを付け替えるもの。</summary>
    private readonly List<AuthorRetag> _authorRetags = [];

    /// <summary>この起動で、もう付けた（手で外してあって付けなかった）作品と作者。何度も DB に聞かない。</summary>
    private readonly HashSet<(string WorkId, string Key)> _authorsTagged = [];

    /// <summary>ライブラリを読み終えた: 作者のタグを付け始める（あとは、作品が変わるたび）。</summary>
    public void StartAuthorTags()
    {
        if (_tagsAuthors || IsDetachedWindow || IsViewerOnly)
            return;
        _tagsAuthors = true;
        WorksChanged += TagAuthorsSoon;
        TagAuthorsSoon();
    }

    private void TagAuthorsSoon()
    {
        if (!_tagsAuthors || _authorTagsWaiting)
            return;
        _authorTagsWaiting = true;
        _ = WaitAsync();

        async Task WaitAsync()
        {
            do
                await Task.Delay(AuthorTagDelay);
            while (IsShowingCachedWorks || IsScanning || IsExecuting);
            var ready = await ReadRegisteredAuthorsAsync(); // 別名義を本人にするので、登録した作者を読んでから
            _authorTagsWaiting = false;
            if (ready)
                await TagAuthorsAsync();
        }
    }

    /// <summary>
    /// 登録した作者をまだ読んでいなければ読む。作者別や集めるの画面を開くと <see cref="OnCreatorsChanged"/> が読むが、
    /// 開かずに使っていると、いつまでも読まれない。読めなければ false（次に作品が変わったときに、また読む）。
    /// </summary>
    private async Task<bool> ReadRegisteredAuthorsAsync()
    {
        if (_registeredRead || !ArtistsAvailable || _dataDirectory is not { } data)
            return true;
        try
        {
            var creators = await Task.Run(() => new Store(Path.Combine(data, CollectImport.FileName)).GetCreators());
            if (!_registeredRead) // 読んでいるあいだに画面が読んでいれば、そちらを使う
                UseRegisteredAuthors(creators);
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"登録した作者を読めず、作者のタグを付けられなかった（次に作品が変わったときに、またする）: {ex.Message}");
            return false;
        }
    }

    /// <summary>作者の分かる作品に、まだない作者のタグを付ける。</summary>
    internal async Task TagAuthorsAsync()
    {
        var (works, registered, chosen) = (_allWorks, _registered, new Dictionary<string, string>(_registeredAuthors, StringComparer.OrdinalIgnoreCase));
        AuthorRetag[] retags = [.. _authorRetags];
        _authorRetags.Clear();
        try
        {
            var changed = await Task.Run(() =>
            {
                var retagged = _library.RetagAuthors(retags);
                var missing = MissingAuthorTags(works, registered, chosen, [.. retagged]);
                var added = _library.AddAuthorTags(missing);
                foreach (var (id, tags) in missing)
                    _authorsTagged.UnionWith(tags.Select(t => (id, AuthorFolders.Key(AuthorTags.NameOf(t)!))));
                return added > 0 ? [.. retagged, .. missing.Keys] : retagged;
            });
            if (changed.Count > 0)
                await MergeWorksAsync(changed);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            CrashLog.Write($"作者のタグを付けられなかった（次に作品が変わったときに、またする）: {ex.Message}");
        }
    }

    /// <summary>作品ごとの、まだ付いていない作者のタグ。もうある作者のタグと同じ人なら、その書き方にそろえる。</summary>
    /// <param name="except">今、付け替えたばかりの作品（works のタグは古い）。</param>
    private Dictionary<string, IReadOnlyList<string>> MissingAuthorTags(IReadOnlyList<WorkSummary> works, RegisteredAuthors registered, IReadOnlyDictionary<string, string> chosen, HashSet<string> except)
    {
        var tags = new Dictionary<string, string?>(StringComparer.Ordinal); // 作者のキー → タグ
        foreach (var work in works)
            foreach (var name in AuthorTags.In(work.Tags))
                tags.TryAdd(AuthorFolders.Key(name), AuthorTags.Prefix + name);
        var missing = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var work in works)
        {
            if (except.Contains(work.Id) || KnownAuthorsOf(work, registered, chosen) is not { Count: > 0 } names)
                continue;
            var has = AuthorTags.In(work.Tags).SelectMany(n => new[] { AuthorFolders.Key(n), AuthorFolders.Key(registered.NameOf(n)) }).ToHashSet(StringComparer.Ordinal);
            List<string>? add = null;
            foreach (var name in names)
            {
                var key = AuthorFolders.Key(name);
                if (!has.Add(key) || _authorsTagged.Contains((work.Id, key)))
                    continue;
                if (!tags.TryGetValue(key, out var tag))
                    tags[key] = tag = AuthorTags.Of(name);
                if (tag is not null)
                    (add ??= []).Add(tag);
            }
            if (add is not null)
                missing[work.Id] = add;
        }
        return missing;
    }

    /// <summary>
    /// 作品の作者のうち、確かなもの: 作者のフォルダー → 新着の整理で登録した作者 → 登録した作者の作品・付けた作者 → @tmp の作者のフォルダー → 調べた作者（DLsite・hitomi.la・漫画の題名）。
    /// </summary>
    private static IReadOnlyList<string> KnownAuthorsOf(WorkSummary work, RegisteredAuthors registered, IReadOnlyDictionary<string, string> chosen)
    {
        if (AuthorFolders.Find(work.SourcePath) is { } folder)
            return [folder.Name];
        if (chosen.Count > 0 && Path.GetDirectoryName(work.SourcePath) is { Length: > 0 } parent && chosen.TryGetValue(work.RootId + "|" + parent, out var picked))
            return [picked];
        if (registered.AuthorsOf(work) is { Count: > 0 } authors)
            return [.. authors.Select(a => a.Name)];
        if (TmpAuthorNameOf(work) is { } tmp)
            return [registered.NameOf(tmp)];
        List<string>? found = null;
        foreach (var fact in work.Facts)
            if (fact is { Field: NameFields.Author, Pattern: LibraryService.SitePattern or LibraryService.SeriesPattern })
                (found ??= []).Add(registered.NameOf(fact.Value));
        return found ?? [];
    }

    /// <summary>「@tmp\名前」の中の作品なら、その名前（サイトの名前のフォルダーは、作者ではない）。</summary>
    private static string? TmpAuthorNameOf(WorkSummary work) =>
        work.SourcePath.Contains(CollectTmpFolder, StringComparison.OrdinalIgnoreCase) && InboxAuthorFolders.PlaceOf(work) is { Name: var name } && !SiteFolders.Contains(name) ? name : null;

    /// <summary>場所の変わった作品のうち、作者のフォルダーの名前も変わったものは、作者のタグを付け替える。作者のフォルダーから出しただけなら、タグはそのまま残る。</summary>
    private void FollowAuthorFolders(IReadOnlyList<WorkChange> changes)
    {
        if (!_tagsAuthors)
            return;
        foreach (var change in changes)
        {
            if (change is not { Before: { } before, After: { } after } || before.SourcePath == after.SourcePath)
                continue;
            if ((AuthorFolders.Find(before.SourcePath)?.Name ?? TmpAuthorNameOf(before)) is { } from && AuthorFolders.Find(after.SourcePath)?.Name is { } to
                && AuthorFolders.Key(from) != AuthorFolders.Key(to))
                _authorRetags.Add(new(after.Id, from, to));
        }
    }

    /// <summary>新着の整理で、フォルダーの作者を別の名前で登録した: もう付けた、フォルダーの名前の作者のタグを付け替える。</summary>
    private void RetagInboxFolder(WorkSummary of, string name)
    {
        if (!_tagsAuthors || TmpAuthorNameOf(of) is not { } from || AuthorFolders.Key(from) == AuthorFolders.Key(name))
            return;
        var parent = Path.GetDirectoryName(of.SourcePath);
        _authorRetags.AddRange(_allWorks.Where(w => w.RootId == of.RootId && w.Tags.Count > 0 && string.Equals(Path.GetDirectoryName(w.SourcePath), parent, StringComparison.OrdinalIgnoreCase))
            .Select(w => new AuthorRetag(w.Id, from, name)));
        TagAuthorsSoon();
    }
}
