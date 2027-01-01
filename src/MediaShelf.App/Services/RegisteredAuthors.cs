using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;

namespace MediaShelf.App.Services;

/// <summary>
/// 作者のフォルダー（作者^名前）に入っていない作品を、登録した作者につなぐ（2026-12-29 ユーザー指摘「作者の作品が出てないのがある」）。
/// 同人誌のフォルダー「サークル名 (作者名)」・「作者名 (サークル名)」は、登録した名前とサークル名の両方が合うときだけ。
/// サークルの分からない作品は、読み取った作者の名前が合うとき。どちらも、合う人が 2 人いればつながない。
/// 作品に付けた作者（<see cref="IsAttached"/>）は、登録していない人もつなぐ。
/// </summary>
internal sealed class RegisteredAuthors
{
    public static RegisteredAuthors None { get; } = new([]);

    private sealed record Person(string Name, HashSet<string> Circles);

    private readonly Dictionary<string, List<Person>> _byName = new(StringComparer.Ordinal);
    private readonly string _signature;

    private RegisteredAuthors(IReadOnlyList<CreatorSummary> creators)
    {
        foreach (var creator in creators)
        {
            var circles = Keys(creator.Circles.Append(ComikeCreators.CircleIn(creator.Name) ?? ""));
            var person = new Person(CreatorFolders.Name(creator.Name), circles);
            foreach (var name in Keys(creator.Aliases.Append(creator.Name).Append(ComikeCreators.NameOnly(creator.Name))))
                (_byName.TryGetValue(name, out var same) ? same : _byName[name] = []).Add(person);
        }
        _signature = string.Join('\n', creators.OrderBy(c => c.Id).Select(c => string.Join('\t', [c.Name, .. c.Aliases, "", .. c.Circles])));

        static HashSet<string> Keys(IEnumerable<string> names) => [.. names.Select(ComikeCreators.Key).Where(k => k.Length > 0)];
    }

    public static RegisteredAuthors Of(IReadOnlyList<CreatorSummary> creators) => new(creators);

    /// <summary>作品に付けた作者か（手で直した作者・しまうときに残した名前・保存したページの作者。名前や場所から読んだものは違う）。</summary>
    public static bool IsAttached(NameFact fact) => fact is { Field: NameFields.Author, Pattern: CatalogStore.PagePattern or NameFields.ManualPattern };

    /// <summary>名前・別名義・サークル名がどれも同じ（つなぎ直さなくてよい）。</summary>
    public bool IsSameAs(RegisteredAuthors other) => _signature == other._signature;

    /// <summary>作者のフォルダーに入っていない作品の作者。登録した作者の作品と言い切れればその人、そうでなければ作品に付けた作者（何人でも）。</summary>
    public IReadOnlyList<AuthorFolder> AuthorsOf(WorkSummary work)
    {
        if (Find(work) is { } one)
            return [one];
        List<AuthorFolder>? found = null;
        foreach (var fact in work.Facts)
        {
            if (!IsAttached(fact))
                continue;
            var author = PlaceOf(work, []) with { Name = NameOf(fact.Value) };
            if (found?.Exists(f => f.Key == author.Key) != true)
                (found ??= []).Add(author);
        }
        return found ?? [];
    }

    /// <summary>作者の名前。登録した人の別名義なら、その人の名前。</summary>
    public string NameOf(string name) => _byName.GetValueOrDefault(ComikeCreators.Key(name)) is [var person] ? person.Name : CreatorFolders.Name(name);

    /// <summary>作者のタグの付いた作品の作者。タグの作者のフォルダーに入っていれば、そのフォルダー。</summary>
    public IReadOnlyList<AuthorFolder> TaggedAuthorsOf(WorkSummary work, IReadOnlyList<string> names, AuthorFolder? folder)
    {
        List<AuthorFolder> found = [];
        foreach (var name in names)
        {
            var author = folder is not null && AuthorFolders.Key(name) == folder.Key ? folder : PlaceOf(work, []) with { Name = NameOf(name) };
            if (!found.Exists(f => f.Key == author.Key))
                found.Add(author);
        }
        return found;
    }

    /// <summary>作品の作者（フォルダーは、その作品の入っている「サークル名 (作者名)」など）。登録した作者の作品と言い切れなければ null。</summary>
    private AuthorFolder? Find(WorkSummary work)
    {
        if (_byName.Count == 0)
            return null;
        List<string>? authors = null, circles = null;
        foreach (var fact in work.Facts)
        {
            if (fact.Field == NameFields.Author)
                (authors ??= []).Add(ComikeCreators.Key(fact.Value));
            else if (fact.Field == NameFields.Circle)
                (circles ??= []).Add(ComikeCreators.Key(fact.Value));
        }
        if (authors is null)
            return null;
        var found = circles is null
            ? authors.Distinct().ToList() is [var only] ? _byName.GetValueOrDefault(only) ?? [] : []
            : [.. from author in authors
                  from circle in circles
                  from pair in new[] { (Name: author, Circle: circle), (Name: circle, Circle: author) } // どちらの順に書いたフォルダーもある
                  from person in _byName.GetValueOrDefault(pair.Name) ?? []
                  where person.Circles.Contains(pair.Circle)
                  select person];
        return found.Distinct().ToList() is [var one] ? PlaceOf(work, circles is null ? [] : [.. authors, .. circles]) with { Name = one.Name } : null;
    }

    /// <summary>名前の両方が書いてある、いちばん近いフォルダー。なければ、作品のフォルダーそのものか、ファイルの入っているフォルダー（作者のフォルダーではない）。</summary>
    private static AuthorFolder PlaceOf(WorkSummary work, IReadOnlyList<string> names)
    {
        var path = work.SourcePath.Replace('/', '\\');
        var slash = path.LastIndexOf('\\');
        for (var at = slash; names.Count > 0 && at > 0; at = path.LastIndexOf('\\', at - 1))
        {
            var key = ComikeCreators.Key(path[(path.LastIndexOf('\\', at - 1) + 1)..at]);
            if (names.All(key.Contains))
                return new(path[..at], "");
        }
        return new(work.Unit == WorkUnit.Folder ? path : slash < 0 ? "" : path[..slash], "") { IsShared = true };
    }
}
