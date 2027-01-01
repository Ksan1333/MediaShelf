using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

// ---- 変わった作品だけを今の画面の一覧に反映する（2026-11-20 フリーズ対策 #2。仕様書 11.7）----
// 見張りの記録で、保存・移動・走査のあとの入れ替えのたびに今の画面の一覧を全部作り直し、画面が 0.5〜1 秒ほど止まっていた
// （15 万件のライブラリで 6 万件のメディアを見ていると、作り直しに 130 ms ＋ カードの作り直しに 60 ms。新着の整理で 1 件移すと、
// 要確認のタブの件数を 15 万件で数え直すのに 60 ms）。変わった作品の分だけタブの件数を足し引きし、行をその場で差し替え、
// 出る・出ない・並びの位置が変わる作品だけを今の並びから外して、並べ替えの比較で二分探索した位置に入れ直す。
// 差分で扱えない画面（ホーム・作者別・タグ別・フォルダー画面）と、並びの位置が変わる作品が多いときは、今までどおり全部を作り直す。
public sealed partial class ShellViewModel
{
    /// <summary>変わった作品の前の内容と今の内容（増えた作品は Before が null、なくなった作品は After が null）。</summary>
    private readonly record struct WorkChange(WorkSummary? Before, WorkSummary? After);

    /// <summary>並びの位置が変わる作品がこれより多ければ、全部を作り直す（入れ直しは 1 件ごとに一覧をずらすので）。</summary>
    private const int DiffMoveLimit = 64;

    /// <summary>今の一覧（_filtered）に入っている行。差分の反映で、前の内容が出ていたかを見るのに使う（初めて要るときに作り、_filtered が替わったら作り直す）。</summary>
    private HashSet<WorkRow>? _filteredSet;

    private List<WorkRow>? _filteredSetOf;

    private HashSet<WorkRow> FilteredSet
    {
        get
        {
            if (_filteredSet is null || !ReferenceEquals(_filteredSetOf, _filtered))
            {
                _filteredSet = new HashSet<WorkRow>(_filtered, ReferenceEqualityComparer.Instance);
                _filteredSetOf = _filtered;
            }
            return _filteredSet;
        }
    }

    /// <summary>
    /// 作品の一覧を next（並びは CatalogStore.WorkOrder）に替え、タブの件数を変わった作品の分だけ足し引きする（15 万件を数え直さない）。
    /// 今の画面の一覧は ApplyWorkChanges で直す（タグの一覧などを出し直してから呼ぶ）。
    /// </summary>
    private void SetAllWorks(IReadOnlyList<WorkSummary> next, IReadOnlyList<WorkChange> changes)
    {
        var before = _allWorks;
        _allWorks = next;
        (_changedFrom, _changedTo, _changes) = (before, next, changes);
        if (AdjustTabCounts(before, next, changes))
            RaiseTabCounts();
        FollowContentHits(changes);
        FollowAuthorFolders(changes);
        WorksChanged?.Invoke();
    }

    // 最後に差分で替えた一覧（前・今）と、変わった作品。分けた窓が同じ一覧から受け取るときは、この組をそのまま使う（AdoptedChanges）
    private IReadOnlyList<WorkSummary>? _changedFrom;
    private IReadOnlyList<WorkSummary>? _changedTo;
    private IReadOnlyList<WorkChange> _changes = [];

    /// <summary>
    /// 分けた窓が元の窓の新しい一覧を受け取るときの、変わった作品の組（2026-11-20 フリーズ対策 #2）。元の窓がこの窓と同じ一覧から
    /// 差分で替えたばかりならその組を使い、違えば変わった作品を ID で探す（中身が同じ作品は入れない）。
    /// </summary>
    private List<WorkChange> AdoptedChanges(ShellViewModel source, IReadOnlyCollection<string> ids)
    {
        if (ReferenceEquals(source._changedFrom, _allWorks) && ReferenceEquals(source._changedTo, source._allWorks))
            return [.. source._changes];
        var set = ids.ToHashSet(StringComparer.Ordinal);
        var was = _allWorks.Where(w => set.Contains(w.Id)).ToDictionary(w => w.Id, StringComparer.Ordinal);
        var now = source._allWorks.Where(w => set.Contains(w.Id)).ToDictionary(w => w.Id, StringComparer.Ordinal);
        return [.. set.Select(id => new WorkChange(was.GetValueOrDefault(id), now.GetValueOrDefault(id)))
            .Where(c => c.Before is null ? c.After is not null : c.After is null || !SameContent(c.Before, c.After))];
    }

    /// <summary>
    /// 読み直した作品（updated）と、一覧（works）の中の同じ作品の組（一覧にない作品・中身が同じ作品は入れない）。
    /// 前の内容が分かっていれば（known。移した作品など）二分探索で一覧にあるかを確かめ、なければ一覧を順に見て探す。
    /// </summary>
    private static List<WorkChange> Changes(IReadOnlyList<WorkSummary> works, IReadOnlyList<WorkSummary> updated, IReadOnlyList<WorkSummary>? known = null,
        Func<WorkSummary, bool>? locked = null)
    {
        var byId = new Dictionary<string, WorkSummary>(StringComparer.Ordinal);
        foreach (var work in updated)
            byId[work.Id] = work;
        var changes = new List<WorkChange>(byId.Count);
        if (known is not null && works is List<WorkSummary> list
            && known.All(k => list.BinarySearch(k, CatalogStore.WorkOrder) is var at && at >= 0 && ReferenceEquals(list[at], k)))
        {
            foreach (var was in known)
            {
                if (byId.Remove(was.Id, out var now) && !SameContent(was, now))
                    changes.Add(new WorkChange(was, now));
            }
            return changes;
        }
        foreach (var work in works)
        {
            if (byId.Count == 0)
                break;
            if (byId.Remove(work.Id, out var now) && locked?.Invoke(now) == true)
                changes.Add(new WorkChange(work, null)); // 鍵付きのコレクションの条件に合うようになった
            else if (now is not null && !SameContent(work, now))
                changes.Add(new WorkChange(work, now));
        }
        return changes;
    }

    /// <summary>タブの件数を足し引きする。戻り値: 件数が変わったか（数え直してもらうときも true）。</summary>
    private bool AdjustTabCounts(IReadOnlyList<WorkSummary> before, IReadOnlyList<WorkSummary> next, IReadOnlyList<WorkChange> changes)
    {
        if (!ReferenceEquals(_tabCountsWorks, before))
        {
            _tabCounts.Clear(); // 覚えている件数は別の一覧のもの。次に読むときに数え直す
            return true;
        }
        _tabCountsWorks = next;
        var changed = false;
        foreach (var item in _tabCounts.Keys.ToList())
        {
            var filter = item.Filter!;
            var count = _tabCounts[item];
            foreach (var (was, now) in changes)
                count += (now is not null && filter(now) ? 1 : 0) - (was is not null && filter(was) ? 1 : 0);
            if (count != _tabCounts[item])
            {
                _tabCounts[item] = count;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>タブの件数が変わった（タブを出し直す。左の一覧の選択は変わらないので知らせない）。</summary>
    private void RaiseTabCounts()
    {
        OnPropertyChanged(nameof(PageTabs));
        OnPropertyChanged(nameof(HasPageTabs));
        OnPropertyChanged(nameof(SelectedPageTab));
    }

    /// <summary>今の画面を差分で直せるか（作品の一覧を絞り込んで並べる画面。ホーム・作者別・タグ別・フォルダー画面は全体から作るので作り直す）。</summary>
    private bool CanApplyByDiff => SelectedNav is { IsHome: false, Filter: not null } && !IsAuthorsPage && !IsTagsPage && !IsFolderMode && !IsAuthorView && !IsCollectionView;

    /// <summary>
    /// 変わった作品を、行と今の画面の一覧に反映する（_allWorks は替えてから呼ぶ）。
    /// 同じファイルのまま中身が変わった作品は行をその場で差し替える（サムネイル・選択もそのまま）。出る・出ない、並びの位置、
    /// 見出し・メディアのカードが変わらなければ、一覧（Works・Items）はそのまま。変わる作品だけを外して入れ直し、グループとカードを作り直す。
    /// rebuild なら行だけを直して、一覧は全部作り直す（フォルダーの設定が変わったなど、作品のほかにも画面が変わるとき）。
    /// 戻り値: 一覧を作り直したか（false なら行を差し替えただけ）。
    /// </summary>
    private bool ApplyWorkChanges(IReadOnlyList<WorkChange> changes, bool rebuild = false)
    {
        var applied = ApplyChangesToList(changes, rebuild);
        if (_contentHitsStale)
            RefreshContentSearch();
        return applied;
    }

    private bool ApplyChangesToList(IReadOnlyList<WorkChange> changes, bool rebuild)
    {
        if (changes.Count == 0 && !rebuild)
            return false;
        var diff = CanApplyByDiff && !rebuild;
        var shown = diff ? ShownFilters(SelectedNav!.Filter!) : default;
        var cards = diff && UsesMediaCards && _openMedia is null ? MediaCardKeys() : null;
        var moves = new List<(WorkRow? Old, WorkRow? New)>();
        foreach (var (was, now) in changes)
        {
            var id = (was ?? now)!.Id;
            var old = _rowCache.GetValueOrDefault(id);
            // 前の状態（差し替える前に見る）: 今の一覧に出ていたか・並べ替えの値・見出し・入るメディアのカード
            var wasShown = diff && old is not null && FilteredSet.Contains(old);
            var oldTitle = old?.Work.Title;
            var oldKey = old is null ? null : SortKeyOf(old);
            var oldLabel = old?.GroupLabel;
            var oldCards = wasShown && cards is not null ? cards(old!.Work) : null;
            WorkRow? row = null;
            if (old is not null && now is not null && old.CanReplaceWith(now))
            {
                if (!ReferenceEquals(old.Work, now))
                {
                    old.Replace(now);
                    old.IsBlurred = ShouldBlur(now);
                }
                row = old;
            }
            else if (old is not null)
                _rowCache.Remove(id); // 場所・大きさなどが変わった: 行を作り直す（サムネイルも読み直す）
            if (!diff)
                continue;
            var nowShown = now is not null && shown.Work(now) && shown.Row(row ??= RowFor(now));
            if (wasShown && nowShown && ReferenceEquals(row, old) && string.Equals(oldTitle, row!.Work.Title, StringComparison.Ordinal)
                && Equals(oldKey, SortKeyOf(row)) && oldLabel == GroupLabelOf(row, oldLabel!) && (cards is null || oldCards == cards(row.Work)))
                continue; // その場で差し替えただけ（一覧はそのまま）
            if (wasShown || nowShown)
                moves.Add((wasShown ? old : null, nowShown ? row : null));
        }
        if (rebuild)
        {
            ApplyFilter();
            return true;
        }
        if (!diff)
        {
            if (IsCollectionsPage)
            {
                RefreshCollections(); // カードの件数・表紙・期間（条件のコレクションは、作品が変わると中身も変わる）
                return false;
            }
            if (changes.Any(c => c.After is null))
                RefreshRecommend(); // なくなった作品のカードを残さない
            // 差分で扱えない画面: 前と同じく、変わった作品が今の画面に出る（出ていた）ときだけ作り直す
            List<WorkSummary> touched = [.. changes.SelectMany(c => new[] { c.Before, c.After }).OfType<WorkSummary>()];
            if (ShowsAnyOf(touched))
            {
                ApplyFilter();
                return true;
            }
            RefreshHome(); // ホームなら、カードの数だけ数え直す
            return false;
        }
        if (moves.Count == 0)
            return false;
        if (moves.Count > DiffMoveLimit)
        {
            ApplyFilter();
            return true;
        }
        // 外してから入れる（並びの位置が変わった行が残っていると、二分探索がずれる）
        var set = FilteredSet;
        foreach (var (old, _) in moves)
        {
            if (old is not null && set.Remove(old))
                _filtered.Remove(old);
        }
        var order = RowOrder();
        foreach (var (_, row) in moves)
        {
            if (row is null || !set.Add(row))
                continue;
            var at = _filtered.BinarySearch(row, order);
            _filtered.Insert(at < 0 ? ~at : at, row);
        }
        UiActivity.Mark("ApplyWorkChanges"); // 2026-11-20 フリーズ対策の見張り（差分で並びが変わった: グループとカードを作り直す。#2）
        ApplyGrouping();
        return true;
    }

    /// <summary>
    /// 作品の ID の行を、Works の並びで返す（RestoreSelection が選び直す行）。差分で直せる画面の行はどれも _rowCache の行なので、
    /// ID の文字列をたどらずに行の参照で探す（15 万件の画面で、作品の ID を 1 件ずつ読むと 11〜14 ms かかっていた。2026-11-20 #2）。
    /// </summary>
    private List<WorkRow> ShownRowsOf(IReadOnlyCollection<string> ids)
    {
        if (!CanApplyByDiff)
            return [.. Works.Where(w => ids.Contains(w.Work.Id))];
        var wanted = new List<WorkRow>(ids.Count);
        foreach (var id in ids)
        {
            if (_rowCache.GetValueOrDefault(id) is { } row)
                wanted.Add(row);
        }
        if (wanted.Count == 0)
            return [];
        if (wanted.Count > 8)
        {
            var set = wanted.ToHashSet(ReferenceEqualityComparer.Instance);
            return [.. Works.Where(set.Contains)];
        }
        var rows = new List<WorkRow>(wanted.Count);
        foreach (var work in Works)
        {
            foreach (var row in wanted)
            {
                if (ReferenceEquals(work, row))
                {
                    rows.Add(work);
                    break;
                }
            }
        }
        return rows;
    }

    /// <summary>
    /// 保存のあと、今の選択が RestoreSelection(ids) で選び直したあとと同じか（差分で直して、一覧・カードを作り直さなかったとき）。
    /// 同じなら選び直さない（選び直すと、選択に応じた文字・「削除」などが押せるかを、選んだグループの全作品で確かめ直す。15 万件で 30 ms 以上）。
    /// RestoreSelection と同じ決め方: メディアのカードは作品が入るカード、グループのカードは作品の見出しのカード、ほかは作品の行。
    /// 起点（SelectedItem）がその最初なら、ほかの選択は外さないので、選ぶものがすべて選ばれていれば同じ。
    /// </summary>
    private bool SelectionStays(IReadOnlyCollection<string> ids)
    {
        var rows = ShownRowsOf(ids);
        IReadOnlyList<GalleryItem> wanted = _hasAlbumCards && !IsTreeView ? AlbumItemsOf(rows)
            : IsTreeView ? TreeItemsOf(rows) // 2026-11-22: フォルダーの階層（RestoreSelection と同じ決め方）
            : Items.Count > 0 && Items[0] is GroupCard { IsMediaCard: true }
            ? [.. Items.OfType<GroupCard>().Where(c => rows.Any(r => MediaCardFilter(c.MediaId!)(r.Work)))]
            : Items.Count > 0 && Items[0] is GroupCard
            ? [.. Items.OfType<GroupCard>().Where(c => rows.Any(r => string.Equals(r.GroupLabel, c.Label, StringComparison.Ordinal)))]
            : rows;
        return ReferenceEquals(SelectedItem, wanted.FirstOrDefault()) && wanted.All(item => item.IsSelected);
    }

    /// <summary>選んだ作品の中身（お気に入り・タグ・AI のタグ）が変わった: 中身で変わる右クリックの文字だけを出し直す（選択はそのまま）。</summary>
    private void OnSelectedContentChanged()
    {
        OnPropertyChanged(nameof(FavoriteMenuText));
        OnPropertyChanged(nameof(TagWithAiMenuText));
        OnPropertyChanged(nameof(CanTagWithAiMenu));
        OnPropertyChanged(nameof(TranscribeMenuText));
        OnPropertyChanged(nameof(TranscribeEnglishMenuText));
        OnPropertyChanged(nameof(CanTranscribeMenu));
        OnPropertyChanged(nameof(CanShowAiPromptMenu));
        OnPropertyChanged(nameof(HasAiTagsInTargets));
        OnPropertyChanged(nameof(ShowAiInDiskFileMenu));
    }

    /// <summary>今の画面の一覧に出る作品の決め方（ApplyFilter と差分の反映で同じものを使う）。Work は作品で、Row は行で見る分。</summary>
    private (Func<WorkSummary, bool> Work, Func<WorkRow, bool> Row) ShownFilters(Func<WorkSummary, bool> filter)
    {
        var text = SearchKeys.Normalize(SearchText.Trim());
        var useFilters = ShowGalleryFilterBar || IsFolderMode;
        if (!useFilters)
            text = "";
        var inMedia = OpenMediaFilter is { } media && UsesMediaCards ? media : null; // v0.69.0: 「すべて」で入ったメディアのカード
        var rowFilter = useFilters ? MakeRowFilter() : null;
        return (inMedia is null ? filter : w => filter(w) && inMedia(w),
            row => (text.Length == 0 || row.MatchesKey(text)) && (rowFilter is null || rowFilter(row)));
    }

    /// <summary>並べ替えの値（Sort と同じ基準。名前順はタイトルの並びだけなので null）。</summary>
    private object? SortKeyOf(WorkRow row) => SortBy switch
    {
        SortBy.Date => row.SortDateText,
        SortBy.Added => row.Work.CreatedAt,
        SortBy.Modified => row.Work.ModifiedAt ?? row.Work.CreatedAt,
        SortBy.Size => row.Work.SizeBytes,
        SortBy.Kind => row.Kind,
        SortBy.Rating => row.Work.Rating,
        _ => null,
    };

    /// <summary>
    /// Sort と同じ並びの比べ方（差分で入れる位置を二分探索で決める）。作品の一覧は CatalogStore.WorkOrder の並び（フォルダーが先・名前の順）なので、
    /// 名前順はその並び、ほかの基準はフォルダーが先 → 値の順 → 同じ値ならその並び（Sort の安定な並べ替えと同じ）。降順は昇順をそっくり逆にする
    /// （2026-11-20 エクスプローラーと同じにした）。日付（投稿日・発行日）のない作品は昇順・降順とも後ろで、その中はその並び（降順なら逆）。
    /// </summary>
    private IComparer<WorkRow> RowOrder()
    {
        var desc = SortDescending;
        static int Name(WorkRow a, WorkRow b) => CatalogStore.WorkOrder.Compare(a.Work, b.Work);
        Comparer<WorkRow> By<TKey>(Func<WorkRow, TKey> key) => Comparer<WorkRow>.Create((a, b) =>
        {
            var c = FolderRank(a).CompareTo(FolderRank(b));
            if (c == 0)
                c = Comparer<TKey>.Default.Compare(key(a), key(b));
            if (c == 0)
                c = Name(a, b);
            return desc ? -c : c;
        });
        return SortBy switch
        {
            SortBy.Date => Comparer<WorkRow>.Create((a, b) =>
            {
                var (da, db) = (a.SortDateText, b.SortDateText);
                if ((da.Length == 0) != (db.Length == 0))
                    return da.Length == 0 ? 1 : -1; // 日付のない作品は昇順・降順とも後ろ
                var c = da.Length == 0 ? 0 : FolderRank(a).CompareTo(FolderRank(b));
                if (c == 0)
                    c = string.CompareOrdinal(da, db);
                if (c == 0)
                    c = Name(a, b);
                return desc ? -c : c;
            }),
            SortBy.Added => By(r => r.Work.CreatedAt),
            SortBy.Modified => By(r => r.Work.ModifiedAt ?? r.Work.CreatedAt),
            SortBy.Size => By(r => r.Work.SizeBytes),
            SortBy.Kind => By(r => Array.IndexOf(KindOrder, r.Kind)),
            SortBy.Rating => By(r => r.Work.Rating),
            _ => desc ? Comparer<WorkRow>.Create((a, b) => Name(b, a)) : Comparer<WorkRow>.Create(Name),
        };
    }

    /// <summary>
    /// 差し替えた行の今の見出し（ApplyGrouping と同じ決め方）。おまかせの見出しは一覧全体から決めるので、
    /// タイトル・場所・種類が変わらない限り（差し替えられる行は場所・種類が同じで、タイトルは呼ぶ側で比べる）前の見出しのまま。
    /// </summary>
    private string GroupLabelOf(WorkRow row, string old)
    {
        if (!IsGrouped || IsTagJump || (UsesMediaCards && _openMedia is null))
            return old; // グループに分けていない（メディアのカードは別に比べる）
        return _effectiveGroupBy switch
        {
            GroupBy.Kind => row.KindLabel,
            GroupBy.Folder => row.LocationLabel,
            GroupBy.TopFolder => TopFolderLabel(row, CurrentMedia),
            // 2026-11-22: フォルダーの階層（作品の入っているフォルダー。見出しで分けるときは道筋の見出し）
            GroupBy.Tree => ListGroupDisplay == GroupDisplay.Folders ? TreePlaceOf(row, CurrentMedia).Folder : TreeHeading(row, CurrentMedia),
            // 2026-11-22: 日時・年齢区分（年齢区分を変えた・AI で決めた作品は見出しを移る）
            GroupBy.Year or GroupBy.Month or GroupBy.Day or GroupBy.Age or GroupBy.Product => SectionGroupLabel(row, _effectiveGroupBy),
            _ => old,
        };
    }

    /// <summary>メディアのカードの一番上で、作品が入るカードを表す文字列を返す関数（入るカードが変わる作品は、カードを作り直す）。</summary>
    private Func<WorkSummary, string> MediaCardKeys()
    {
        if (UsesInboxMediaCards)
        {
            var matchers = InboxMediaNavs.Select(n => new MediaMatcher(n.Media!)).ToList();
            return w => string.Join("\n", InboxMediaOwners(matchers, w).Order(StringComparer.Ordinal));
        }
        var navs = ShownMediaNavs.ToList();
        return w => string.Join("\n", navs.Where(n => n.Filter!(w)).Select(n => n.Media!.Id));
    }

    /// <summary>
    /// 一覧（並び CatalogStore.WorkOrder）の作品を入れ替えた新しい一覧を作る（前の一覧は変えない）。
    /// タイトルの並びが変わらない作品はその位置で差し替え、変わる作品・増えた作品は並びの位置に入れ、なくなった作品は除く。
    /// </summary>
    private static List<WorkSummary> ReplaceInOrder(IReadOnlyList<WorkSummary> works, IReadOnlyList<WorkChange> changes)
    {
        if (changes.Count > DiffMoveLimit)
        {
            // 多いとき（まとめてごみ箱へ移したなど）は、1 件ずつずらさずに 1 回で作る
            var byId = new Dictionary<string, WorkSummary?>(StringComparer.Ordinal);
            var added = new List<WorkSummary>();
            foreach (var (was, now) in changes)
            {
                var samePlace = was is not null && now is not null && CatalogStore.WorkOrder.Compare(was, now) == 0;
                if (was is not null)
                    byId[was.Id] = samePlace ? now : null; // null: 除く（並びの位置が変わる作品は、あとで入れ直す）
                if (now is not null && !samePlace)
                    added.Add(now);
            }
            var kept = new List<WorkSummary>(works.Count + added.Count);
            foreach (var work in works)
            {
                if (!byId.TryGetValue(work.Id, out var replacement))
                    kept.Add(work);
                else if (replacement is not null)
                    kept.Add(replacement);
            }
            return InsertInOrder(kept, added);
        }
        var next = new List<WorkSummary>(works);
        var insert = new List<WorkSummary>();
        foreach (var (was, now) in changes)
        {
            if (was is not null)
            {
                var at = next.BinarySearch(was, CatalogStore.WorkOrder);
                if (at < 0 || !ReferenceEquals(next[at], was))
                    at = next.FindIndex(w => w.Id == was.Id); // 並びが崩れていても見つける
                if (at >= 0)
                {
                    if (now is not null && CatalogStore.WorkOrder.Compare(was, now) == 0)
                    {
                        next[at] = now;
                        continue;
                    }
                    next.RemoveAt(at);
                }
            }
            if (now is not null)
                insert.Add(now);
        }
        return InsertInOrder(next, insert);
    }
}
