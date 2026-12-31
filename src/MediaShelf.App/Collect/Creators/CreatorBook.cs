using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect.Creators;

/// <summary>棚に出す人の範囲（上の札）。</summary>
internal enum CreatorScope { All, Favorite, WithWorks, WithoutWorks, Unregistered }

internal enum CreatorAge { All, General, Adult }

/// <summary>棚の絞り込みと並べ方。</summary>
internal sealed record CreatorFilter(
    CreatorScope Scope = CreatorScope.All,
    string? Tag = null,
    CreatorAge Age = CreatorAge.All,
    CreatorReviewFilter Review = CreatorReviewFilter.All,
    CreatorSort Sort = CreatorSort.Name,
    string Text = "",
    string? Event = null);

/// <summary>
/// 作者別の人の一覧（窓ごとに 1 つ）。集めるに登録した作者と手元のフォルダーをつなぎ、絞り込んで並べる。棚・作者のページ・サイドバーの一覧が、同じ並びを見る。
/// </summary>
internal sealed class CreatorBook(Func<long, bool> hasAvatar)
{
    /// <summary>これ以上の回数を保存していたら、登録していないことを知らせる。</summary>
    public const int OftenSaved = 3;

    /// <summary>この日数のあいだに、作品が届いたか見た人は「最近の人」。</summary>
    public const int RecentDays = 30;

    /// <summary>「久しぶりの人」に一度に出す人数。</summary>
    public const int ForgottenCount = 6;

    /// <summary>お気に入りがこれより少なければ、分けずに並べる。</summary>
    public const int FewFavorites = 12;

    /// <summary>登録した作者と、「作者^名前」のフォルダーだけの人（名前順）。</summary>
    public IReadOnlyList<ArtistRow> People { get; private set; } = [];

    /// <summary>まだ登録していない人: 何度も保存している人 → 手元の作品の多い人の順（<see cref="People"/> のフォルダーだけの人も含む）。</summary>
    public IReadOnlyList<ArtistRow> Unregistered { get; private set; } = [];

    /// <summary>登録した作者が出る催し（これから開かれるもの → 終わったもの）と人数。</summary>
    public IReadOnlyList<(ComikeEvent Event, int Count)> Events { get; private set; } = [];

    private Dictionary<string, HashSet<long>> _attending = [];

    /// <summary>催しと作者の結び付けを受け取る（<see cref="ShellViewModel.EventState"/>）。</summary>
    public void SetEvents(EventState state)
    {
        _attending = state.Links.GroupBy(l => l.Event, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Select(l => l.CreatorId).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        CountEvents(state.Events);
    }

    private void CountEvents(IEnumerable<ComikeEvent> events)
    {
        var known = People.Where(p => p.IsRegistered).Select(p => p.Data!.Id).ToHashSet();
        Events = [.. events.Select(e => (e, _attending.GetValueOrDefault(e.Id)?.Count(known.Contains) ?? 0)).Where(e => e.Item2 > 0)];
        if (Filter.Event is { } id && !Events.Any(e => e.Event.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            Filter = Filter with { Event = null };
    }

    /// <summary>作者のタグ（付けた人の多い順）と人数。</summary>
    public IReadOnlyList<(string Tag, int Count)> Tags { get; private set; } = [];

    public CreatorFilter Filter { get; set; } = new();

    /// <summary>絞り込んで並べたまとまり（上から順）。</summary>
    public IReadOnlyList<ShelfSection> Sections { get; private set; } = [];

    /// <summary>棚に並んでいる順の人（前・次の人、サイドバーの一覧）。</summary>
    public IReadOnlyList<ArtistRow> Shown { get; private set; } = [];

    // ───────────── 読み込み ─────────────

    /// <summary>集めるの記録を読んだもの（裏で読む。<see cref="Read"/>）。</summary>
    /// <param name="Saved">まだ登録していない人の保存の記録（人のキーごと）。</param>
    /// <param name="Opened">作品を最後に開いた日時（UTC。人のキーごと）。</param>
    internal sealed record Records(IReadOnlyList<CreatorSummary> Creators, IReadOnlyDictionary<string, FoundAccount> Saved, IReadOnlyDictionary<string, DateTime> Opened);

    /// <param name="openedWorks">開いたことのある作品の場所と日時。</param>
    public static Records Read(Store store, IEnumerable<(string Path, DateTime OpenedAt)>? openedWorks = null)
    {
        var opened = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var (path, at) in openedWorks ?? [])
        {
            if ((AuthorFolders.Find(path)?.Key ?? (ShellViewModel.TmpAuthorFolder(path) is { } tmp ? AuthorFolders.Key(tmp.Name) : null)) is { } author
                && (!opened.TryGetValue(author, out var last) || last < at))
                opened[author] = at;
        }
        var saved = new Dictionary<string, FoundAccount>(StringComparer.Ordinal);
        foreach (var found in store.GetUnregisteredCreators(1)) // 保存の多い順
        {
            if (FolderKeyOf(found) is not { } key)
                continue;
            // 同じ名前のフォルダーに入っている別のアカウントは、同じ人（アカウントは、保存の多いほうを使う）
            saved[key] = saved.TryGetValue(key, out var first)
                ? first with { SavedCount = first.SavedCount + found.SavedCount, LastSavedAt = first.LastSavedAt > found.LastSavedAt ? first.LastSavedAt : found.LastSavedAt }
                : new FoundAccount(found.Source, found.AccountId, found.SavedCount, found.LastSavedAt);
        }
        return new Records(store.GetCreators(), saved, opened);
    }

    /// <summary>
    /// 保存した作品の入っているフォルダーから、その人のキー。「@tmp\名前」は登録していない人のためのフォルダーなので先に見る（「作者^名前」は、合作の相手のことがある）。
    /// </summary>
    internal static string? FolderKeyOf(UnregisteredCreator found)
    {
        var paths = found.Items.Select(i => i.Path).OfType<string>().ToList();
        return Most(paths.Select(p => ShellViewModel.TmpAuthorFolder(p) is { } tmp ? ShellViewModel.TmpAuthorKey(tmp.Name) : null))
            ?? Most(paths.Select(p => AuthorFolders.Find(p)?.Key));

        static string? Most(IEnumerable<string?> keys) => keys.OfType<string>().CountBy(k => k).OrderByDescending(k => k.Value).Select(k => k.Key).FirstOrDefault();
    }

    /// <summary>読んだ記録と、手元の作者（AuthorItems）・まだ登録していない人（TmpAuthors）から、一覧を作り直す。</summary>
    public void Fill(Records records, ShellViewModel shell)
    {
        var local = shell.AuthorItems.ToDictionary(a => a.Key, StringComparer.Ordinal);
        var waiting = shell.TmpAuthors([]).ToDictionary(a => a.Key, StringComparer.Ordinal); // 「@tmp\名前」のフォルダーだけの人
        People = [.. ArtistLinks.Merge(records.Creators, local.Values.Select(a => a.Name))
            .Select(a => new ArtistRow(a, local.GetValueOrDefault(a.Key) ?? TakeWaiting(a.Name), a.Creator is null ? SavedFrom(a.Key) : null))];
        foreach (var person in People)
        {
            var seen = ShellViewModel.AuthorKeysOf(person.Name).Select(k => records.Opened.TryGetValue(k, out var at) ? at : (DateTime?)null).Append(person.Data?.ViewedAt?.UtcDateTime);
            person.SeenAt = seen.Max();
        }
        var newcomers = waiting.Values.Select(a => new ArtistRow(new Artist(a.Key, a.Name, null, null), a, records.Saved.GetValueOrDefault(a.Key)));
        Unregistered = [.. People.Where(p => !p.IsRegistered).Concat(newcomers)
            .OrderByDescending(p => p.IsOftenSaved).ThenByDescending(p => p.IsOftenSaved ? p.Found!.SavedCount : p.LocalCount)
            .ThenBy(p => p.Name, NaturalStringComparer.Instance)];
        Tags = [.. People.SelectMany(p => p.Data?.Tags ?? []).CountBy(t => t, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(t => t.Value).ThenBy(t => t.Key, NaturalStringComparer.Instance).Select(t => (t.Key, t.Value))];
        if (Filter.Tag is { } tag && !Tags.Any(t => string.Equals(t.Tag, tag, StringComparison.OrdinalIgnoreCase)))
            Filter = Filter with { Tag = null }; // なくなったタグで絞ったままにしない
        SetEvents(shell.EventState);
        Arrange();

        // しまった作品は作者のフォルダーに入っていないが、保存の記録は「@tmp\名前」のまま
        FoundAccount? SavedFrom(string key) => records.Saved.GetValueOrDefault(key) ?? records.Saved.GetValueOrDefault(ShellViewModel.TmpAuthorPrefix + key);

        // 登録したばかりで、作品がまだ「@tmp\名前」にある人（作者のページと同じ作品にする）
        AuthorItem? TakeWaiting(string name)
        {
            foreach (var key in ShellViewModel.AuthorKeysOf(name))
            {
                if (waiting.Remove(ShellViewModel.TmpAuthorPrefix + key, out var item))
                    return item;
            }
            return null;
        }
    }

    /// <summary>札に出す人数。</summary>
    public int CountOf(CreatorScope scope) => scope switch
    {
        CreatorScope.Favorite => People.Count(p => p.IsFavorite),
        CreatorScope.WithWorks => People.Count(p => p.LocalCount > 0),
        CreatorScope.WithoutWorks => People.Count(p => p.LocalCount == 0),
        CreatorScope.Unregistered => Unregistered.Count,
        _ => People.Count,
    };

    public ArtistRow? Find(string key) => People.FirstOrDefault(p => p.Key == key) ?? Unregistered.FirstOrDefault(p => p.Key == key);

    /// <summary>名前から人を探す（登録した名前が同じ人 → フォルダーの名前が同じ人 → まだ登録していない人）。</summary>
    public ArtistRow? FindByName(string name)
    {
        var keys = ShellViewModel.AuthorKeysOf(name);
        return People.FirstOrDefault(p => p.Data?.Name == name) ?? People.Concat(Unregistered).FirstOrDefault(p => keys.Contains(ShellViewModel.FolderAuthorKey(p.Key)));
    }

    // ───────────── 絞り込みと並べ方 ─────────────

    /// <summary>今の絞り込みで並べ直す。</summary>
    public void Arrange()
    {
        IsGroupedByUse = false;
        Sections = Filter.Scope == CreatorScope.Unregistered ? ArrangeUnregistered() : ArrangePeople();
        Shown = [.. Sections.SelectMany(s => s.Rows)];
    }

    private List<ShelfSection> ArrangeUnregistered()
    {
        var found = Unregistered.Where(p => Matches(p, Filter.Text)).ToList();
        return
        [
            new ShelfSection($"{OftenSaved}回以上保存している人", CardShape.Found, [.. found.Where(p => p.IsOftenSaved)]),
            new ShelfSection("ほかの人", CardShape.Found, [.. found.Where(p => !p.IsOftenSaved)]),
        ];
    }

    private List<ShelfSection> ArrangePeople()
    {
        var f = Filter;
        var same = f.Review == CreatorReviewFilter.MaybeSame ? CreatorReview.SameGroups([.. People.Where(p => p.IsRegistered).Select(p => p.Data!)]) : null;
        var rows = Sort(People.Where(p =>
            (f.Scope != CreatorScope.Favorite || p.IsFavorite)
            && (f.Scope != CreatorScope.WithWorks || p.LocalCount > 0)
            && (f.Scope != CreatorScope.WithoutWorks || p.LocalCount == 0)
            && (f.Age == CreatorAge.All || p.Data is { } c && c.Adult == (f.Age == CreatorAge.Adult))
            && (f.Tag is null || p.Data?.Tags.Contains(f.Tag, StringComparer.OrdinalIgnoreCase) == true)
            && (f.Event is null || p.Data is { } person && _attending.GetValueOrDefault(f.Event)?.Contains(person.Id) == true)
            && Matches(p, f.Text)
            && (f.Review == CreatorReviewFilter.All || p.Data is { } d && f.Review switch
            {
                CreatorReviewFilter.NoAvatar => !hasAvatar(d.Id), // アイコンは裏で読むので、ファイルがあるかで見る
                CreatorReviewFilter.FewAccounts => d.Accounts.Count <= 1,
                CreatorReviewFilter.MaybeSame => same!.ContainsKey(d.Id),
                _ => true,
            })), f.Sort);
        if (f is { Scope: CreatorScope.Favorite, Tag: null, Age: CreatorAge.All, Review: CreatorReviewFilter.All, Text.Length: 0, Event: null } && rows.Count > FewFavorites)
            return ArrangeFavorites(rows, f.Sort);
        if (same is not null) // 似ている人どうしを隣に並べるので、手元の作品があるかどうかで分けない
            return [new ShelfSection("", CardShape.Picture, [.. rows.OrderBy(p => same[p.Data!.Id])])];
        List<ShelfSection> sections =
        [
            new("", CardShape.Picture, [.. rows.Where(p => p.LocalCount > 0)]),
            new("手元にまだ作品がない人", CardShape.Slim, [.. rows.Where(p => p.LocalCount == 0)]),
        ];
        // 探しているときは、まだ登録していない人も
        if (f is { Scope: CreatorScope.All, Text.Length: > 0, Tag: null, Age: CreatorAge.All, Review: CreatorReviewFilter.All, Event: null })
            sections.Add(new("まだ登録していない人", CardShape.Found, [.. Unregistered.Where(p => ShellViewModel.IsTmpAuthorKey(p.Key) && Matches(p, f.Text))]));
        return sections;
    }

    // ───────────── お気に入り ─────────────

    /// <summary>今の日時（テストで決める）。</summary>
    internal Func<DateTimeOffset> Now { get; init; } = () => DateTimeOffset.Now;

    private int _turn;
    private bool _showsOthers;

    /// <summary>お気に入りを、最近の人・久しぶりの人・ほかに分けて出している。</summary>
    public bool IsGroupedByUse { get; private set; }

    /// <summary>畳んだ中でなく、棚に出している人か。</summary>
    public bool IsDrawn(ArtistRow row) => Sections.Any(s => !s.IsClosed && s.Rows.Contains(row));

    /// <summary>見出しの右のボタン。</summary>
    public void Press(ShelfAction action)
    {
        if (action == ShelfAction.ShowNext)
            _turn++;
        else
            _showsOthers = action == ShelfAction.Open;
        Arrange();
    }

    /// <summary>
    /// 増えても見分けられるように、最近動いた人（新しい順）・久しぶりの人・ほかに分ける（2026-12-19 ユーザー承認「最近見ない人も思い出せるようにもしたい」）。
    /// 久しぶりの人は、手元に作品があるのにしばらく見ていない人から、日替わりで少しだけ。星は外さない。
    /// </summary>
    private List<ShelfSection> ArrangeFavorites(List<ArtistRow> rows, CreatorSort sort)
    {
        IsGroupedByUse = true;
        var now = Now();
        var since = now.UtcDateTime.AddDays(-RecentDays);
        List<ArtistRow> recent = [.. rows.Where(p => p.LocalCount > 0 && p.ActiveAt >= since)];
        if (sort == CreatorSort.Name)
            recent = [.. recent.OrderByDescending(p => p.ActiveAt)];
        var day = now.LocalDateTime.Date.Ticks / TimeSpan.TicksPerDay;
        // 順番は日付と名前だけで決める（1 人見て抜けても、ほかの人は入れ替わらない）
        List<ArtistRow> away = [.. rows.Except(recent).Where(p => p.LocalCount > 0).OrderBy(p => Shuffled(day, p.Key)).ThenBy(p => p.Key, StringComparer.Ordinal)];
        var hasMore = away.Count > ForgottenCount;
        List<ArtistRow> forgotten = hasMore ? [.. Enumerable.Range(0, ForgottenCount).Select(i => away[(int)(((long)_turn * ForgottenCount + i) % away.Count)])] : away;
        List<ArtistRow> others = [.. rows.Except(recent).Except(forgotten)];
        List<ShelfSection> sections =
        [
            new("最近の人", CardShape.Picture, recent),
            new("久しぶりの人", CardShape.Picture, forgotten, hasMore ? ShelfAction.ShowNext : ShelfAction.None),
        ];
        if (!_showsOthers)
            return [.. sections, new("ほかのお気に入り", CardShape.Slim, others, ShelfAction.Open, IsClosed: true)];
        List<ArtistRow> without = [.. others.Where(p => p.LocalCount == 0)];
        return others.Count == without.Count
            ? [.. sections, new("ほかのお気に入り", CardShape.Slim, without, ShelfAction.Close)]
            : [.. sections, new("ほかのお気に入り", CardShape.Picture, [.. others.Where(p => p.LocalCount > 0)], ShelfAction.Close), new("手元にまだ作品がない人", CardShape.Slim, without)];

        // FNV-1a（string.GetHashCode は起動のたびに変わる）
        static uint Shuffled(long day, string key) => $"{day}:{key}".Aggregate(2166136261u, (hash, c) => unchecked((hash ^ c) * 16777619u));
    }

    private static List<ArtistRow> Sort(IEnumerable<ArtistRow> rows, CreatorSort sort) => sort switch
    {
        CreatorSort.Newest => [.. rows.OrderBy(p => p.Data is null).ThenByDescending(p => p.Data?.CreatedAt ?? p.Data?.UpdatedAt).ThenByDescending(p => p.Data?.Id ?? 0)],
        CreatorSort.MostSaved => [.. rows.OrderByDescending(p => p.LocalCount).ThenByDescending(p => p.Data?.SavedCount ?? 0).ThenBy(p => p.Name, NaturalStringComparer.Instance)],
        CreatorSort.RecentlySaved => [.. rows.OrderByDescending(p => p.LastArrived ?? DateTime.MinValue).ThenBy(p => p.Name, NaturalStringComparer.Instance)],
        _ => [.. rows.OrderByDescending(p => p.IsFavorite).ThenBy(p => p.Name, NaturalStringComparer.Instance)],
    };

    private static bool Matches(ArtistRow p, string text) =>
        text.Length == 0
        || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
        || AuthorFolders.Key(p.Name).Contains(AuthorFolders.Key(text), StringComparison.Ordinal)
        || p.Data is { } c && ((c.Memo?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
            || c.Circles.Concat(c.Aliases).Any(n => n.Contains(text, StringComparison.OrdinalIgnoreCase) || AuthorFolders.Key(n).Contains(AuthorFolders.Key(text), StringComparison.Ordinal))
            || c.Tags.Any(t => t.Contains(text.TrimStart('#'), StringComparison.OrdinalIgnoreCase))
            || c.Accounts.Any(a => a.Url.Contains(text, StringComparison.OrdinalIgnoreCase)));
}
