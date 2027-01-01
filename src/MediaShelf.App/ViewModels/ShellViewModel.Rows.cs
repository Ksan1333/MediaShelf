using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>一覧の行を作る（絞り込み・グループ分け・カードの段）。</summary>
public sealed partial class ShellViewModel
{
    /// <summary>見出しを押して畳んだグループ。</summary>
    private readonly HashSet<string> _toggledGroups = [];
    private List<WorkRow> _filtered = [];
    private List<FolderItem> _folders = [];

    /// <summary>作品 ID → 一覧の項目。画面を切り替えても作り直さず、読み込んだサムネイルも使い回す（再読み込みで作り直す）。</summary>
    private Dictionary<string, WorkRow> _rowCache = [];

    // タグの画面は平らに並べる。2026-11-23 ユーザー指摘「フォルダー画面でグループ化してもグループ化されない」: フォルダー画面も日時・年齢区分の見出しで分ける
    // （フォルダーの階層は、フォルダー画面がもともとエクスプローラーのように入る形なので平らのまま）
    private bool IsGrouped => ListGroupBy != GroupBy.None && (!IsFolderMode || IsSectionOnlyGroup(ListGroupBy)) && !IsTagJump && !IsAuthorView && !IsTagView && !IsCollectionView;

    /// <summary>フォルダー画面を日時・年齢区分の見出しで分けるときの、フォルダーをまとめる見出し（いちばん上に出す）。</summary>
    public const string FolderGroupLabel = "フォルダー";

    /// <summary>フォルダー画面を見出しで分けている。</summary>
    private bool IsFolderSectioned => IsFolderMode && IsSectionGrouped;

    /// <summary>
    /// 一覧を分ける基準。2026-11-22: 新着の整理のメディアのカードの中はフォルダーの階層にせず、新着の整理で選んだ分け方と見せ方
    /// （共通の表示。分け方もフォルダーの階層ならおまかせ）でまとめる（メディアの既定をフォルダーの階層にする前と同じ）。
    /// </summary>
    private GroupBy ListGroupBy => IsInboxCustomGrouping ? _inboxGrouping == InboxGrouping.Author ? GroupBy.TopFolder : GroupBy.Folder
        : !IsInboxTree ? GroupBy
        // 2026-11-24 ユーザー指摘「新着整理でグループ化すると何選んでも作者でグループ化されてる？」: メディア別のカードの中は、フォルダー・作者で分けずに並べる
        // （前はおまかせ（親フォルダー）・ファンサイトは作者の見出しで分け、@tmp の下のフォルダー＝作者になって、どのまとめ方も同じに見えた。作者で分けるときは「作者別」）
        : _commonView.GroupBy is GroupBy.Tree ? GroupBy.None : _commonView.GroupBy;

    /// <summary>一覧の見せ方（新着の整理のメディアのカードの中でフォルダーの階層の代わりに共通の表示を使うときは、その見せ方。ListGroupBy）。</summary>
    /// <remarks>2026-11-22: 日時・年齢区分はいつも見出しで分ける（SectionGroups）。
    /// 2026-11-22: 見せ方を選ぶメニューはなくした。フォルダーの階層はいつもフォルダーのカードに入る形（GroupDisplay は前の値・新着の整理の中のまとめ方だけに使う）。</remarks>
    private GroupDisplay ListGroupDisplay => IsInboxCustomGrouping ? GroupDisplay.Folders
        : IsSectionOnlyGroup(ListGroupBy) ? GroupDisplay.Sections : IsInboxTree ? _commonView.GroupDisplay
        : ListGroupBy == GroupBy.Tree ? GroupDisplay.Folders : GroupDisplay;

    /// <summary>新着の整理で、メディアの表示がフォルダーの階層（共通の表示の分け方・見せ方を使う）。</summary>
    private bool IsInboxTree => GroupBy == GroupBy.Tree && IsInboxPage;

    /// <summary>実際に使っているグループの基準（おまかせで種類が混ざっていれば Kind）。</summary>
    private GroupBy _effectiveGroupBy;

    partial void OnItemsChanged(IReadOnlyList<GalleryItem> oldValue, IReadOnlyList<GalleryItem> newValue)
    {
        // 一覧が変わったら（検索・絞り込み・移動）、起点以外の選択を外す
        foreach (var item in oldValue ?? [])
        {
            if (item.IsSelected && !ReferenceEquals(item, SelectedItem))
                item.IsSelected = false;
        }
        OnSelectionChanged();
    }

    partial void OnItemsChanged(IReadOnlyList<GalleryItem> value)
    {
        ApplyMarks(value);
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowAddFolders));
        OnPropertyChanged(nameof(EmptyMessage));
        OnPropertyChanged(nameof(CountText));
        ShowKindBadges = _filtered.Select(r => r.Kind).Distinct().Skip(1).Any();
        OnPropertyChanged(nameof(ShowReviewReasons));
        RaisePostView(); // v1.15.0: ファンサイトの投稿の一覧に切り替わる
        BuildRows();
        BuildListItems();
        FindAlbumCovers(value);
    }

    /// <summary>
    /// リスト表示の項目。20 万件規模では作るのに時間がかかるので、リスト表示のときだけ作る。
    /// v0.58.0: 最初は ShownLimit 件だけ入れ、下までスクロールしたら足す（ShowMore）。
    /// </summary>
    private void BuildListItems()
    {
        if (UsesCardRows)
        {
            ListItems = null;
            _listSource = null;
            return;
        }
        _listSource = new ObservableCollection<GalleryItem>(Items.Take(_shownLimit));
        var list = new ListCollectionView(_listSource);
        if (IsSectionGrouped)
            list.GroupDescriptions.Add(new PropertyGroupDescription(nameof(WorkRow.GroupLabel)));
        ListItems = list;
        LoadPostFiles(_listSource); // v1.15.0: ファンサイトの投稿の行のファイルの一覧
    }

    /// <summary>
    /// カード表示の行を作る。v0.58.0: カードは ShownLimit 枚まで（残りは下までスクロールするか「さらに表示」で足す）。
    /// 前と同じ行はそのまま残し、変わったところから後ろだけを入れ替える（足したときにスクロールの位置が飛ばない）。
    /// </summary>
    private void BuildRows()
    {
        var columns = Math.Max(1, ColumnCount);
        var rows = new List<GalleryRow>();
        var budget = _shownLimit;
        var total = 0;
        if (!IsSectionGrouped)
        {
            total = Items.Count;
            AddCardRows(rows, Items, columns, ref budget);
        }
        else
        {
            // Works はグループ順に並んでいるので、同じ見出しは連続している
            var cut = false;
            IEnumerable<(string Key, List<GalleryItem> Items)> groups = Works.GroupBy(r => r.GroupLabel).Select(g => (g.Key, g.ToList<GalleryItem>()));
            if (IsFolderSectioned && _folders.Count > 0)
                groups = groups.Prepend((FolderGroupLabel, _folders.ToList<GalleryItem>())); // フォルダー画面: フォルダーはいちばん上の見出し
            foreach (var group in groups)
            {
                var items = group.Items;
                var collapsed = IsGroupCollapsed(group.Key);
                if (!collapsed)
                    total += items.Count;
                // 出しきったら、次の開いたグループから後ろ（見出しも）は足したときに出す。畳んだ見出しはカードを使わないので出す
                cut |= budget <= 0 && !collapsed;
                if (cut)
                    continue;
                var first = items[0] as WorkRow;
                rows.Add(new GroupHeaderRow(group.Key, items.Count, collapsed, _effectiveGroupBy == GroupBy.Kind ? first?.Kind : null,
                    _effectiveGroupBy == GroupBy.Age ? first?.EffectiveAgeRating : null));
                if (!collapsed)
                    AddCardRows(rows, items, columns, ref budget);
            }
        }
        var shown = _shownLimit - budget;
        if (total > shown)
            rows.Add(new MoreRow(total - shown));
        if (IsAuthorView && AuthorPage is { } page)
            rows.Insert(0, new AuthorHeaderRow(page));
        if (CollectionPage is { } collection)
            rows.Insert(0, new CollectionHeaderRow(collection));
        ReplaceRows(rows);
        BuildMasonryItems(rows);
        OnPropertyChanged(nameof(HasMoreToShow));
        RailChanged?.Invoke();
    }

    private static void AddCardRows(List<GalleryRow> rows, IReadOnlyList<GalleryItem> items, int columns, ref int budget)
    {
        for (var i = 0; i < items.Count && budget > 0; i += columns)
        {
            // 2026-11-23: Skip は頭から数え直すので（28 万件で行の数 × 位置）、位置で取り出す
            var row = new GalleryItem[Math.Min(Math.Min(columns, budget), items.Count - i)];
            for (var j = 0; j < row.Length; j++)
                row[j] = items[i + j];
            budget -= row.Length;
            rows.Add(new CardRow(row));
        }
    }

    /// <summary>前の行と同じところまでは残し、その後ろだけを入れ替える。ほとんど変わったら丸ごと入れ替える。</summary>
    private void ReplaceRows(List<GalleryRow> next)
    {
        if (Rows is not ObservableCollection<GalleryRow> current)
        {
            Rows = new ObservableCollection<GalleryRow>(next);
            return;
        }
        var same = 0;
        while (same < current.Count && same < next.Count && SameRow(current[same], next[same]))
            same++;
        if (same == 0 || current.Count - same > 400)
        {
            Rows = new ObservableCollection<GalleryRow>(next);
            return;
        }
        for (var i = current.Count - 1; i >= same; i--)
            current.RemoveAt(i);
        for (var i = same; i < next.Count; i++)
            current.Add(next[i]);
    }

    private static bool SameRow(GalleryRow a, GalleryRow b) => (a, b) switch
    {
        (CardRow x, CardRow y) => x.Items.Count == y.Items.Count && x.Items.Zip(y.Items).All(p => ReferenceEquals(p.First, p.Second)),
        (GroupHeaderRow x, GroupHeaderRow y) => x == y,
        (AuthorHeaderRow x, AuthorHeaderRow y) => x == y,
        (CollectionHeaderRow x, CollectionHeaderRow y) => x == y,
        _ => false,
    };

    /// <summary>絞り込み結果をグループ順に並べ替える。グループ内は並べ替えの設定の順のまま（安定な並べ替え）。</summary>
    private void ApplyGrouping()
    {
        _hasAlbumCards = false;
        if (!UsesMediaCards)
            _openMedia = null;
        if (IsAuthorView)
        {
            ApplyAuthorGrouping(); // v1.15.0: 作者の画面はメディアのフォルダーのカード
            return;
        }
        if (ActiveCardGrouping is { } cardGrouping)
        {
            ApplyCardGrouping(cardGrouping); // 2026-11-27: フォルダー画面のカード・新着の整理のタグ別
            return;
        }
        if (UsesMediaCards && _openMedia is null)
        {
            // v0.69.0: 「すべて」の一番上はメディアのカード
            _openGroup = null;
            _effectiveGroupBy = GroupBy.Auto;
            Works = _filtered.ToList();
            var cards = BuildMediaCards();
            // 2026-11-23: 新着の整理でメディアのカードが 1 枚だけなら、開いたときからその中の作品を並べる（カードを押す手間をなくす）。
            // 戻るでカードの一覧へ出たときは、出たままにする（項目を選び直すまで）
            // （検索・絞り込みで 1 枚になったときは入らない。やめたときに、ほかのメディアが見えなくなるので）
            if (UsesInboxMediaCards && !_inboxStayOnCards && !IsNarrowed && cards is [GroupCard { MediaId: { } only }])
            {
                OpenMediaCard(only);
                return;
            }
            Items = cards;
            RaiseGroupState();
            return;
        }
        if (IsTagJump)
        {
            // v0.69.1: タグを押して出した一覧はグループに分けず、並べ替えの順のまま平らに並べる
            _openGroup = null;
            _effectiveGroupBy = GroupBy.None;
            Works = _filtered.ToList();
            Items = WithAlbums(Works);
            RaiseGroupState();
            return;
        }
        // おまかせ:種類が混ざっていれば種類で、1 つの種類ならシリーズ・親フォルダー・ゲームの種類でまとめる
        // v1.15.0（2026-11-11 ユーザー希望「アーティスト名ごとにグループ分けして、その中に作品を出したい」）: ファンサイトのおまかせは作家（対象フォルダーのすぐ下のフォルダー）ごと
        var groupBy = ListGroupBy; // 2026-11-22: 新着の整理ではフォルダーの階層を使わない
        _effectiveGroupBy = groupBy == GroupBy.Auto && IsFanMedia ? GroupBy.TopFolder
            : groupBy == GroupBy.Auto && AutoGrouping.IsMixed(_filtered) ? GroupBy.Kind
            // 2026-11-22 フォルダーの階層: 見出しで分けるときは、いちばん上からのフォルダーの道筋の見出し
            : groupBy == GroupBy.Tree && !IsGrouped ? GroupBy.None
            : groupBy;
        var treeFolders = _effectiveGroupBy == GroupBy.Tree && ListGroupDisplay == GroupDisplay.Folders;
        var source = FolderScopedRows(_filtered, treeFolders); // 2026-11-27: フォルダーの中で日時などで分けているときは、そのフォルダーの中の作品だけ
        MediaShelf.Core.Model.MediaDefinition? media = null;
        if (_effectiveGroupBy == GroupBy.Auto && !IsFolderMode)
            AutoGrouping.Assign(source);
        else if (IsSectionOnlyGroup(_effectiveGroupBy))
        {
            // 2026-11-22 日時・年齢区分: 見出しは並べるときに付ける（GroupBySections）
        }
        else
        {
            media = _effectiveGroupBy is GroupBy.TopFolder or GroupBy.Tree ? CurrentMedia : null; // 作品ごとに探さない（2026-11-20 フリーズ対策 #2）
            var inboxAuthors = IsInboxCustomGrouping && _inboxGrouping == InboxGrouping.Author;
            var inboxFolders = IsInboxCustomGrouping && _inboxGrouping == InboxGrouping.Folder ? InboxFolderNames(source) : ((Dictionary<string, int>, HashSet<string>)?)null;
            foreach (var row in source)
                row.GroupLabel = _effectiveGroupBy switch
                {
                    GroupBy.Kind => row.KindLabel,
                    GroupBy.Folder when inboxFolders is not null => InboxFolderOf(row, inboxFolders.Value),
                    GroupBy.Folder => row.LocationLabel,
                    GroupBy.TopFolder when inboxAuthors => InboxAuthorOf(row),
                    GroupBy.TopFolder => TopFolderLabel(row, media),
                    GroupBy.Tree => treeFolders ? TreePlaceOf(row, media).Folder : TreeHeading(row, media), // 作品の入っているフォルダー
                    _ => "",
                };
        }
        Works = IsFolderMode && !IsGrouped ? source.ToList() : _effectiveGroupBy switch
        {
            GroupBy.None => source.ToList(),
            GroupBy.Tree when treeFolders => source.ToList(),
            GroupBy.Kind => source.OrderBy(r => Array.IndexOf(KindOrder, r.Kind)).ToList(),
            GroupBy.Year or GroupBy.Month or GroupBy.Day or GroupBy.Age or GroupBy.Product => GroupBySections(source, _effectiveGroupBy),
            _ => GroupInOrder(source),
        };
        if (IsGrouped && treeFolders)
            Items = BuildTreeItems(media); // 2026-11-22: 今のフォルダーのすぐ下のフォルダーのカードと、じかに入っている作品
        else if (IsGrouped && ListGroupDisplay == GroupDisplay.Folders)
        {
            // v0.58.0 フォルダーにまとめる: グループを 1 枚のカードにし、ダブルクリックで中に入る
            if (_openGroup is not null && Works.Any(r => r.GroupLabel == _openGroup))
                Items = WithAlbums([.. Works.Where(r => r.GroupLabel == _openGroup)]);
            else
            {
                _openGroup = null;
                Items = BuildGroupCards();
            }
        }
        else
        {
            _openGroup = null;
            // 2026-11-20: エクスプローラーと同じく、昇順ならフォルダーが先、降順ならファイルの後ろ
            // 2026-11-23: 見出しで分けるときは、フォルダーはいつもいちばん上の「フォルダー」の見出し
            foreach (var folder in _folders)
                folder.GroupLabel = IsFolderSectioned ? FolderGroupLabel : "";
            Items = !IsFolderMode ? IsSectionGrouped ? [.. Works] : WithAlbums(Works) : SortDescending && !IsFolderSectioned ? [.. Works, .. _folders] : [.. _folders, .. Works];
        }
        RaiseGroupState();
    }

    private void RaiseGroupState()
    {
        UpdateDestinationScope(); // v1.15.0: 新着の整理のメディアのカードに入ったら、入れる先をそのメディアだけに
        OnPropertyChanged(nameof(IsInGroup));
        OnPropertyChanged(nameof(ShowPlainCrumb)); // 2026-11-27: グループの帯が出る・消える
        RaiseRescanScope(); // メディア別のカードに入った・出た
        OnPropertyChanged(nameof(ShowGroupBar));
        OnPropertyChanged(nameof(OpenGroupLabel));
        OnPropertyChanged(nameof(GroupCrumbText));
        OnPropertyChanged(nameof(GroupCrumbs));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(CanToggleAllGroups));
        OnPropertyChanged(nameof(CanCreateFolder)); // 2026-11-23: フォルダーの階層の中でもフォルダーを作れる
        UpdateTabTitle(); // v0.71.0: グループに入る・出る
    }

    /// <summary>
    /// 見出し（GroupLabel）ごとにまとめ、見出しを並べる。グループの中は今の並び（並べ替えの結果）のまま。
    /// 全件を見出しで並べ替えるより速い（20 万件でも見出しの数だけ比べる）。
    /// 見出しは 2026-11-20 からエクスプローラーと同じ Windows の比べ方で、場所の見出し（「ルート › フォルダー › …」）は「 › 」ごとに比べる（親が先。フォルダーの木の順）。
    /// </summary>
    private static List<WorkRow> GroupInOrder(IEnumerable<WorkRow> rows)
    {
        var groups = new Dictionary<string, List<WorkRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!groups.TryGetValue(row.GroupLabel, out var list))
                groups[row.GroupLabel] = list = [];
            list.Add(row);
        }
        return groups.OrderBy(g => g.Key, GroupLabelOrder).SelectMany(g => g.Value).ToList();
    }

    /// <summary>グループの見出しの並び（「 › 」ごとに Windows の比べ方。親が先）。</summary>
    internal static readonly IComparer<string> GroupLabelOrder = Comparer<string>.Create((a, b) => ExplorerOrder.CompareSegments(a, b, " › "));

    private void ApplyFilter()
    {
        if (_awaitingFirstTab)
            return; // 2026-11-25: 分けた窓は、移したタブを入れるまで一覧を作らない（作ってもすぐ捨てる）
        UiActivity.Mark("ApplyFilter"); // 2026-11-20 フリーズ対策の見張り（今の画面の一覧を作り直す。#2）
        if (SelectedNav?.IsHome == true)
        {
            // ホームに作品は並ばない（カードの数だけ読み直す）
            _folders = [];
            _filtered = [];
            Works = [];
            Items = [];
            RefreshHome();
            return;
        }
        if (IsAuthorsPage)
        {
            // v1.15.0。作り直したときだけ、アーティストの画面（段階4）が読み直す
            if (BuildAuthors())
                RaiseAuthorsRebuilt();
            return;
        }
        if (IsTagsPage)
        {
            RefreshFilteredTags(); // 2026-11-13: タグ別の絞り込み（お気に入り・年齢区分・メディア）
            return;
        }
        if (SelectedNav?.Filter is not { } filter)
            return;
        if (IsFolderMode)
        {
            // 2026-11-13: フォルダー画面は PC のフォルダーをそのまま見る（ライブラリの作品は使わない）
            // 2026-11-27: カードのまとめ方を選んでいれば、このフォルダーの中のライブラリの作品をカードでまとめる（ShellViewModel.CardGrouping.cs）
            if (ApplyFolderCards(SearchKeys.Normalize(SearchText.Trim())))
            {
                ApplyGrouping();
                return;
            }
            ApplyDisk(SearchKeys.Normalize(SearchText.Trim()));
            ApplyGrouping();
            return;
        }
        var (workShown, rowShown) = ShownFilters(filter); // 差分の反映（ApplyWorkChanges）と同じ決め方
        var matched = (IsAuthorView ? AuthorPageWorks().Select(w => w.Work) : FilterWorks(_allWorks, workShown)).Select(RowFor).Where(rowShown);
        _folders = [];
        _filtered = Sort(matched);
        UpdateCollectionPage();
        ApplyGrouping();
        RefreshAuthorsBehindPage();
        RefreshContentSearch();
    }

    /// <summary>
    /// 作品を絞る（並びはそのまま）。2026-11-25 ユーザー指摘「タブを外すときキュッとなる」: メディア別などの絞り込みは作品ごとに全部のメディアに当てはめるので、
    /// 本物の 51 万件で 0.2 秒ほどかかっていた。たくさんあるときは並列で当てはめる（絞り込みは作品を読むだけ。画面のスレッドはその間待つ）。
    /// </summary>
    private static IEnumerable<WorkSummary> FilterWorks(IReadOnlyList<WorkSummary> works, Func<WorkSummary, bool> keep)
    {
        if (works.Count < 20_000)
            return works.Where(keep);
        var kept = new bool[works.Count];
        System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, works.Count, 8_192), range =>
        {
            for (var at = range.Item1; at < range.Item2; at++)
                kept[at] = keep(works[at]);
        });
        return works.Where((_, at) => kept[at]);
    }

    /// <summary>作品の一覧の項目（あれば使い回す）。</summary>
    internal WorkRow RowFor(WorkSummary work)
    {
        if (_rowCache.TryGetValue(work.Id, out var row))
            return row;
        row = NewRow(work, _roots.FirstOrDefault(r => r.Root.Id == work.RootId), _roots);
        TakeCarriedThumbnail(row);
        _rowCache[work.Id] = row;
        return row;
    }

    /// <summary>グループ見出しのクリックで折りたたむ／開く。</summary>
    [RelayCommand]
    private void ToggleGroup(GroupHeaderRow? header)
    {
        if (header is null)
            return;
        if (!_toggledGroups.Add(header.Label))
            _toggledGroups.Remove(header.Label);
        GroupToggleVersion++; // リスト表示の見出しも同じ状態
        BuildRows();
    }
}
