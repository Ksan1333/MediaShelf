using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

// 一覧の少しずつの表示とグループの見せ方（v0.58.0。仮 UI）
// - 少しずつ: 最初は ShownPageSize 枚だけ並べ、下までスクロールしたら（または「さらに表示」で）次を足す。
//   切り替え（左の一覧・検索・フォルダーの移動・グループ）で最初の枚数に戻す。作品の更新（お気に入りなど）では戻さない
// - グループの見せ方: 見出しで分ける（今まで）・フォルダーにまとめる（v0.70.0 で「見出しを畳んで並べる」をなくした）。「グループなし」は GroupBy.None
public sealed partial class ShellViewModel
{
    /// <summary>一度に足すカードの数（タグ別の一覧など、まだ少しずつ出すところで使う）。</summary>
    public const int ShownPageSize = 200;

    /// <summary>
    /// 作品の一覧に並べる数。2026-11-23 ユーザー指摘「ギャラリーが最初からすべての高さ分表示してない」: 前は 200 枚ずつ並べ、下までスクロールしたら足していたので、
    /// スクロールバーが一覧の一部の高さしか表さなかった。行は仮想化しているので（画面に出る行だけ作る）、最初から全部を並べる。
    /// </summary>
    private const int AllShown = int.MaxValue;

    private int _shownLimit = AllShown;

    private ObservableCollection<GalleryItem>? _listSource;

    /// <summary>フォルダーにまとめたときに、中に入っているグループ（一番上なら null）。</summary>
    private string? _openGroup;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupDisplayLabel))]
    public partial GroupDisplay GroupDisplay { get; set; }

    partial void OnGroupDisplayChanged(GroupDisplay value)
    {
        if (!_applyingView)
            _tagJumpKey = null; // v0.69.1: グループの見せ方を選び直したら、その通りに分ける
        _toggledGroups.Clear();
        var leftMedia = LeaveGroupsForViewChange();
        if (_applyingView)
            return; // 項目の切り替え中（このあと一覧を作り直す）
        ResetShown();
        if (leftMedia || UsesMediaCards)
            ApplyFilter(); // v0.69.0: メディアのカードから出た・入れるようになった
        else
            ApplyGrouping();
        RememberView();
        SaveSettings();
    }

    public string GroupDisplayLabel => GroupDisplay switch
    {
        GroupDisplay.Folders => "フォルダーにまとめる",
        _ => "見出しで分ける",
    };

    [RelayCommand]
    private void SetGroupDisplay(GroupDisplay display) => GroupDisplay = ViewSettingsStore.Supported(display);

    /// <summary>見出しで分けるときだけ、一覧に見出しを入れる。</summary>
    private bool IsSectionGrouped => IsGrouped && ListGroupDisplay != GroupDisplay.Folders; // 新着の整理のフォルダーの階層は共通の見せ方（ListGroupDisplay）

    /// <summary>見出しが畳まれているか（見出しを押したものだけ畳む）。</summary>
    private bool IsGroupCollapsed(string label) => _toggledGroups.Contains(label);

    /// <summary>まとめたグループの中を見ている。</summary>
    public bool IsInGroup => _openGroup is not null || _openMedia is not null || IsFolderScopedList;

    /// <summary>
    /// 今見ている一覧の作品（v1.4.0。2026-11-07 ユーザー希望「ビュワーを開いたら全ファイルが一覧に出ちゃうので、その時のフォルダのファイルのみ」）。
    /// フォルダーにまとめたグループに入っていれば、そのグループの作品だけ。ビューアの一覧・画像の前後・次の巻・次の話・仕分けたあとの次に使う。
    /// 2026-11-22: フォルダーの階層では、今のフォルダーに並んでいる作品（下の階層のフォルダーの中の作品は入れない）。
    /// </summary>
    private IReadOnlyList<WorkRow> ShownWorks => IsTreeView ? [.. Items.OfType<WorkRow>()]
        : _openGroup is { } group ? Works.Where(r => r.GroupLabel == group).ToList() : Works;

    /// <summary>グループの帯（← すべてのグループ › 名前）を出すか。作品の一覧の画面だけ（v1.0.2: 設定・タグなどの画面に出ていた）。</summary>
    public bool ShowGroupBar => (IsInGroup || IsAuthorView || IsTagView || IsCollectionView) && IsGalleryPage;

    public string OpenGroupLabel => IsTagView ? TagViewName
        : IsCollectionView ? CollectionViewName
        : IsAuthorView ? _openGroup is null ? AuthorViewName : $"{AuthorViewName} › {GroupName(_openGroup)}"
        : IsFolderScopedList ? _openMedia is null ? TreeLabel(_scopeFolder!) : $"{OpenMediaLabel} › {TreeLabel(_scopeFolder!)}" // 2026-11-27: フォルダーの中を日時などで分けている
        : _openMedia is null ? OpenGroupName(_openGroup)
        : _openGroup is null ? OpenMediaLabel : $"{OpenMediaLabel} › {OpenGroupName(_openGroup)}";

    private static string GroupName(string? group) => group is { Length: > 0 } label ? label : group is null ? "" : "（なし）";

    /// <summary>入っているグループの名前（フォルダーの階層ならフォルダーの名前）。</summary>
    private string OpenGroupName(string? group) => IsTreeView && group is not null ? TreeLabel(group) : GroupName(group);

    /// <summary>グループの帯の「戻る先」の名前（v0.69.0: 「すべて」のメディアのカードの中なら「すべて」）。</summary>
    public string GroupCrumbText => IsTagView ? TagsLabel
        : IsCollectionView ? CollectionsLabel
        : IsAuthorView ? _openGroup is null ? AuthorsLabel : AuthorViewName
        : _openMedia is not null && _openGroup is null ? IsInboxPage ? "新着の整理" : MediaHubLabel
        : IsInboxCustomGrouping ? "新着の整理" : "すべてのグループ";

    /// <summary>
    /// グループの帯の区切り（2026-11-14 ユーザー希望「パンくずリストの各地点をタップできるようにしてタップした地点に戻れるように」）。
    /// 前は「一つ前 › 今のところ」だけで、一つ前より上（作者別・まとまり・メディア）には戻れず、「メディア › グループ」は 1 つの文字だった。
    /// 最後が今いるところ。
    /// </summary>
    public IReadOnlyList<GroupCrumb> GroupCrumbs
    {
        get
        {
            if (!ShowGroupBar)
                return [];
            var crumbs = new List<GroupCrumb>();
            if (IsTagView)
            {
                crumbs.Add(new(TagsLabel, GroupCrumbTarget.Tags, AllTagsGroup));
                crumbs.Add(new(TagGroup, GroupCrumbTarget.Tags, TagGroup));
                crumbs.Add(new(TagViewName, GroupCrumbTarget.Current));
            }
            else if (IsCollectionView)
            {
                crumbs.Add(new(CollectionsLabel, GroupCrumbTarget.Collections));
                crumbs.Add(new(CollectionViewName, GroupCrumbTarget.Current));
            }
            else if (IsAuthorView)
            {
                crumbs.Add(new(AuthorsLabel, GroupCrumbTarget.Authors, AllAuthorsGroup));
                if (!ArtistsAvailable)
                    crumbs.Add(new(AuthorGroup, GroupCrumbTarget.Authors, AuthorGroup)); // 作者のカードの画面の、メディアのまとまり
                crumbs.Add(new(AuthorViewName, _openGroup is null ? GroupCrumbTarget.Current : GroupCrumbTarget.GroupCards));
                if (_openGroup is not null)
                    crumbs.Add(new(GroupName(_openGroup), GroupCrumbTarget.Current));
            }
            else if (IsTreeView || IsFolderScopedList) // 2026-11-27: フォルダーの中を日時などで分けているときも、フォルダーの道筋
            {
                // 2026-11-22 フォルダーの階層: メディア別 › メディア › フォルダー › … › 今のフォルダー（どの区切りへも戻れる）
                if (_openMedia is not null)
                    crumbs.Add(new(IsInboxPage ? "新着の整理" : MediaHubLabel, GroupCrumbTarget.MediaCards));
                AddTreeCrumbs(crumbs, _openMedia is not null ? OpenMediaLabel : SelectedNav?.Label ?? "");
            }
            else if (_openMedia is not null)
            {
                crumbs.Add(new(IsInboxPage ? "新着の整理" : MediaHubLabel, GroupCrumbTarget.MediaCards));
                crumbs.Add(new(OpenMediaLabel, _openGroup is null ? GroupCrumbTarget.Current : GroupCrumbTarget.GroupCards));
                if (_openGroup is not null)
                    crumbs.Add(new(GroupName(_openGroup), GroupCrumbTarget.Current));
            }
            else
            {
                crumbs.Add(new(IsInboxCustomGrouping ? "新着の整理" : "すべてのグループ", GroupCrumbTarget.GroupCards)); // 2026-11-24: 新着の整理を作者別・フォルダー別でまとめたとき
                crumbs.Add(new(GroupName(_openGroup), GroupCrumbTarget.Current));
            }
            return crumbs;
        }
    }

    /// <summary>グループの帯の区切りを押した: その地点まで戻る。</summary>
    [RelayCommand]
    private void GoToGroupCrumb(GroupCrumb? crumb)
    {
        switch (crumb?.Target)
        {
            case GroupCrumbTarget.GroupCards when _openGroup is not null:
                CloseGroup();
                break;
            case GroupCrumbTarget.MediaCards when _openMedia is not null:
                _openGroup = null; // グループ・フォルダーの中からでも（フォルダーの階層は 1 つずつ戻らない）
                CloseGroup(); // メディアのカードから出る（そのメディアのカードを選ぶ）
                break;
            case GroupCrumbTarget.TreeFolder when IsTreeView || IsFolderScopedList:
                OpenTreeFolder(crumb.Key); // 2026-11-22: フォルダーの階層のそのフォルダー（null ならいちばん上）へ
                break;
            case GroupCrumbTarget.Authors when IsAuthorView:
                CloseAuthorView();
                SelectAuthorGroup(crumb.Key);
                break;
            case GroupCrumbTarget.Collections when IsCollectionView:
                CloseCollectionView();
                break;
            case GroupCrumbTarget.Tags when IsTagView:
                CloseTagView();
                SelectTagGroup(crumb.Key);
                break;
        }
    }

    /// <summary>まだ並べていないカードがある。</summary>
    public bool HasMoreToShow => Rows.Count > 0 && Rows[^1] is MoreRow;

    /// <summary>最初の枚数に戻す（次の BuildRows で使う）。</summary>
    private void ResetShown() => _shownLimit = AllShown;

    /// <summary>下までスクロールした・「さらに表示」: 次の ShownPageSize 枚を足す。</summary>
    [RelayCommand]
    private void ShowMore()
    {
        if (UsesCardRows ? !HasMoreToShow : _listSource is null || _listSource.Count >= Items.Count)
            return;
        var from = _shownLimit;
        _shownLimit += ShownPageSize;
        if (UsesCardRows)
            BuildRows();
        else if (_listSource is not null)
        {
            var added = Items.Skip(from).Take(ShownPageSize).ToList();
            foreach (var item in added)
                _listSource.Add(item);
            LoadPostFiles(added); // v1.15.0: ファンサイトの投稿の行
        }
    }

    /// <summary>選んだ作品がまだ並んでいなければ、そこまで並べる（受信箱の「次へ」など）。</summary>
    private void EnsureShown(GalleryItem? item)
    {
        if (item is null || Items.Count <= _shownLimit)
            return;
        var index = IndexOfItem(item);
        if (index < _shownLimit)
            return;
        while (_shownLimit <= index)
            _shownLimit += ShownPageSize;
        if (UsesCardRows)
            BuildRows();
        else
            BuildListItems();
    }

    private int IndexOfItem(GalleryItem item)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (ReferenceEquals(Items[i], item))
                return i;
        }
        return -1;
    }

    /// <summary>グループごとに 1 枚のカードを作る（並びは今のグループの順）。</summary>
    private List<GalleryItem> BuildGroupCards()
    {
        var cards = new List<GalleryItem>();
        foreach (var group in Works.GroupBy(r => r.GroupLabel))
        {
            var items = group.ToList();
            cards.Add(new GroupCard(group.Key, items.Count, items.Sum(r => r.Work.SizeBytes),
                _effectiveGroupBy == GroupBy.Kind ? items[0].Kind : null, items[0]) { Covers = [.. items.Take(4)], Rows = items });
        }
        return cards;
    }

    /// <summary>まとめたグループに入る（ダブルクリック・Enter）。</summary>
    private void OpenGroup(string label)
    {
        _treeDiskFolders.Remove(label); // 2026-11-23: フォルダーの階層は、入るたびに本物のフォルダーを読み直す
        if (IsTreeView)
        {
            MoveToFolderScope(label); // 2026-11-27: そのフォルダーに覚えた並べ替え・グループにする
            return;
        }
        _openGroup = label;
        ResetShown();
        SelectedItem = null;
        ApplyGrouping();
    }

    /// <summary>グループから出る（戻るボタン・Backspace・Alt+← / ↑）。出たら、そのグループのカードを選ぶ。</summary>
    [RelayCommand]
    private void CloseGroup()
    {
        if (_openGroup is null && IsFolderScopedList && _scopeFolder is { } scoped)
        {
            OpenTreeFolder(TreeUp(scoped)); // 2026-11-27: フォルダーの中を日時などで分けているときは、1 つ上のフォルダーへ
            return;
        }
        if (_openGroup is null && _openMedia is { } media)
        {
            // v0.69.0: 「すべて」のメディアのカードから出る
            _openMedia = null;
            _inboxStayOnCards = UsesInboxMediaCards;
            ApplyOpenMediaView();
            ResetShown();
            SelectedItem = null;
            ApplyFilter();
            SelectMediaInTree();
            if (Items.OfType<GroupCard>().FirstOrDefault(c => c.MediaId == media) is { } mediaCard)
            {
                EnsureShown(mediaCard);
                SelectedItem = mediaCard;
            }
            return;
        }
        if (_openGroup is null && IsAuthorView)
        {
            CloseAuthorView(); // v1.15.0: 作者の画面から作者のカードへ
            return;
        }
        if (_openGroup is null && IsCollectionView)
        {
            CloseCollectionView();
            return;
        }
        if (_openGroup is null && IsTagView)
        {
            CloseTagView(); // 2026-11-12: タグの画面からタグのカードへ
            return;
        }
        if (_openGroup is not { } label)
            return;
        if (IsTreeView)
        {
            OpenTreeFolder(TreeUp(label)); // 2026-11-22: フォルダーの階層は 1 つ上のフォルダーへ（入っていたフォルダーのカードを選ぶ）
            return;
        }
        _openGroup = null;
        ResetShown();
        SelectedItem = null;
        ApplyGrouping();
        if (Items.OfType<GroupCard>().FirstOrDefault(c => c.GroupKey == label) is { } card)
        {
            EnsureShown(card);
            SelectedItem = card;
        }
    }

    // ---- 「すべて」のメディアのカード（v0.69.0。2026-11-05 ユーザー希望「すべて画面では、ライブラリのメディア分類と同等のを出してほしい」）----
    // おまかせ＋フォルダーにまとめるのとき、「すべて」は左の一覧のメディア（隠したものは除く）ごとに 1 枚のカードにする。
    // 2 つのメディアに入る作品は両方のカードに数える。どのメディアにもない作品は「その他」。
    // カードに入ると、そのメディアの画面と同じ見え方（おまかせでフォルダーなどのカード）になり、さらにその中へ入れる。

    /// <summary>どの（隠していない）メディアにもない作品のカードの Id。</summary>
    public const string OtherMediaId = "";

    /// <summary>「その他」のカードの名前。</summary>
    public const string OtherMediaLabel = "その他";

    /// <summary>「すべて」で入っているメディアのカード（Id。入っていなければ null）。</summary>
    private string? _openMedia;

    /// <summary>
    /// 「メディア別」をメディアのカードで並べるか。グループ・見せ方の設定によらず、まず登録したメディアで分ける
    /// （2026-11-11 ユーザー希望「メディア画面ではまず登録したメディアでフォルダ分けしてください」）。新着の整理もいつもメディアのカードから（v1.15.0）。
    /// </summary>
    private bool UsesMediaCards => (SelectedNav is { Label: MediaHubLabel, IsMedia: false, IsFolderBrowser: false } && !IsTagJump && MediaHubShowsCards) || UsesInboxMediaCards;

    /// <summary>「メディア別」をメディアのカードで並べる（既定）。テストで、すべての作品を平らに並べて確かめるときだけ切る。</summary>
    public bool MediaHubShowsCards { get; set; } = true;

    // ---- 新着の整理のメディアのカード（v1.15.0。2026-11-11 ユーザー希望「新着の整理はまずメディアごとにフォルダ分けしてその中でそれぞれ選択したい。
    // 入れる先もメディアごとに変えてほしい」）----
    // メディアの対象フォルダーの中の @tmp（1_av\@tmp など）の作品は、そのフォルダーのメディアだけに出す（2026-11-15。InboxMediaOwners）。
    // メディアのフォルダーの外（ライブラリの一番上の @tmp など）の作品は、種類・拡張子で合うメディアすべてのカードに出す（例: mp4 は「AV」にも「エロアニメ」にも出て、入ったカードの入れる先へ移せる）。どれにも合わなければ「その他」。
    // カードに入ると、そのメディアの作品だけが並び、入れる先もそのメディアのフォルダーだけになる。

    /// <summary>新着の整理で、戻るでメディアのカードの一覧へ出た（カードが 1 枚でも中に入らない）。項目を選び直したら戻す。</summary>
    private bool _inboxStayOnCards;

    /// <summary>新着の整理をメディアのカードで並べるか。</summary>
    private bool UsesInboxMediaCards => IsInboxPage && !IsTagJump && _inboxGrouping == InboxGrouping.Media; // 2026-11-24: まとめ方がメディア別のとき

    /// <summary>新着の作品が、メディアのカード（Id。OtherMediaId は「その他」）に入るかを決める。</summary>
    private Func<WorkSummary, string, bool> InboxMediaClassifier()
    {
        var matchers = InboxMediaNavs.Select(n => new MediaMatcher(n.Media!)).ToList();
        var owners = new System.Collections.Concurrent.ConcurrentDictionary<WorkSummary, HashSet<string>>(ReferenceEqualityComparer.Instance); // 絞り込みは何本かで並べて呼ぶ
        return (w, id) =>
        {
            var ids = owners.GetOrAdd(w, work => InboxMediaOwners(matchers, work));
            return id == OtherMediaId ? ids.Count == 0 : ids.Contains(id);
        };
    }

    /// <summary>
    /// 新着の作品が入るメディア（Id）。2026-11-15 ユーザー指摘「新着の整理で AV とエロアニメの内容が同一になってる。メディアフォルダでちゃんと分けてほしい」:
    /// メディアの対象フォルダーの中（1_av\@tmp など）の作品は、いちばん近い対象フォルダーのメディアだけに入れる（種類が合うものを先に。合うものがなければフォルダーで決める）。
    /// どのメディアのフォルダーの外（ライブラリの一番上の @tmp など）なら、前のとおり種類・拡張子で合うメディアすべて。
    /// ライブラリ全体を対象にしたメディア（対象フォルダーがルートそのもの）は、分ける手がかりにしない（中の新着をすべて取ってしまい、入れる先を選べなくなる）。
    /// </summary>
    public static HashSet<string> InboxMediaOwners(IReadOnlyList<MediaMatcher> matchers, WorkSummary work)
    {
        var depths = matchers.Select(m => (Matcher: m, Depth: m.FolderMatchLength(work.RootId, work.SourcePath))).ToList();
        var best = depths.Max(d => (int?)d.Depth) ?? -1;
        if (best > 0)
        {
            var nearest = depths.Where(d => d.Depth == best).Select(d => d.Matcher).ToList();
            var kind = nearest.Where(m => m.MatchesKind(work)).ToList();
            return (kind.Count > 0 ? kind : nearest).Select(m => m.Media.Id).ToHashSet(StringComparer.Ordinal);
        }
        return matchers.Where(m => m.MatchesKind(work)).Select(m => m.Media.Id).ToHashSet(StringComparer.Ordinal);
    }

    // ---- タグから来た一覧（v0.69.1。2026-11-05 ユーザー希望「タグクリックで出したメディアはフォルダ分けしないでほしい」）----
    // 情報の欄のタグ・タグの画面のカードから出した一覧は、グループ（フォルダーにまとめる・見出し・メディアのカード）に分けず平らに並べる。
    // 項目の切り替え・グループの選び直し・そのタグの絞り込みを外したら、ふだんの見え方に戻る。表示の設定は変えない（覚えない）。

    /// <summary>タグから来た一覧の、そのタグ（キー）。</summary>
    private string? _tagJumpKey;

    /// <summary>タグから来た一覧を見ている（そのタグで絞り込んだまま）。</summary>
    public bool IsTagJump => _tagJumpKey is { } key
        && TagFilters.Any(t => t.Key == key && t.State == TagFilterState.Include);

    /// <summary>タグを押して出した一覧にする（ShowTagGallery・ShowTagWorks。項目を選んだあとで呼ぶ）。</summary>
    private void ShowTagJump(string tagName)
    {
        _tagJumpKey = TagNames.Key(tagName);
        LeaveGroups();
        ResetShown();
        IncludeTag(tagName);
        OnFiltersChanged();
    }

    private IEnumerable<NavItem> ShownMediaNavs => _nav.Where(n => n.IsMedia && IsNavReachable(n));

    /// <summary>新着の整理のカードにするメディア（入れる先になるフォルダーのあるものだけ）。</summary>
    private IEnumerable<NavItem> InboxMediaNavs => ShownMediaNavs.Where(n => n.Media!.Folders.Count > 0);

    /// <summary>入っているメディアのカードの絞り方（入っていなければ null）。</summary>
    private Func<WorkSummary, bool>? OpenMediaFilter => _openMedia is { } id ? MediaCardFilter(id) : null;

    /// <summary>メディアのカード（Id）に入る作品か。</summary>
    private Func<WorkSummary, bool> MediaCardFilter(string mediaId)
    {
        if (UsesInboxMediaCards)
        {
            var classify = InboxMediaClassifier();
            return w => classify(w, mediaId);
        }
        return mediaId == OtherMediaId
            ? w => !IsInShownMedia(w)
            : ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == mediaId)?.Filter ?? (_ => false);
    }

    private string OpenMediaLabel => _openMedia switch
    {
        null => "",
        OtherMediaId => OtherMediaLabel,
        var id => ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id)?.Label ?? "",
    };

    /// <summary>メディアごとに 1 枚のカードを作る（左の一覧の順。作品のないメディアは出さない）。</summary>
    private List<GalleryItem> BuildMediaCards()
    {
        var cards = new List<GalleryItem>();
        void Add(string id, string label, List<WorkRow> rows, NavItem? nav = null)
        {
            if (rows.Count > 0)
                cards.Add(new GroupCard(label, rows.Count, rows.Sum(r => r.Work.SizeBytes), null, rows[0]) { MediaId = id, Covers = [.. rows.Take(4)], MediaNav = nav, Rows = rows });
        }
        if (UsesInboxMediaCards)
        {
            var classify = InboxMediaClassifier();
            foreach (var nav in InboxMediaNavs)
                Add(nav.Media!.Id, nav.Label, Works.Where(r => classify(r.Work, nav.Media!.Id)).ToList(), nav);
            Add(OtherMediaId, OtherMediaLabel, Works.Where(r => classify(r.Work, OtherMediaId)).ToList());
            return cards;
        }
        var navs = ShownMediaNavs.ToList();
        var (byMedia, other) = SplitByMedia(Works, navs);
        for (var i = 0; i < navs.Count; i++)
            Add(navs[i].Media!.Id, navs[i].Label, byMedia[i], navs[i]);
        Add(OtherMediaId, OtherMediaLabel, other);
        SetMediaTreeCards([.. cards.OfType<GroupCard>().Select(c => (c.MediaId!, c.Label, c.Count))]); // 2026-11-13: 左のツリーもカードと同じメディアに
        return cards;
    }

    /// <summary>
    /// 作品をメディアごとに分ける（並びは rows のまま。どのメディアにも入らない作品は other）。2026-11-25 ユーザー指摘「タブを外すときキュッとなる」:
    /// 前はメディアごとに全作品を見て、さらに「そのほか」で全作品を全メディアに当てはめ直していた（本物の 51 万件で 0.36 秒）。
    /// 作品ごとに 1 回ずつ全部のメディアに当てはめ、それを並列で行う（当てはめは読むだけ）。
    /// </summary>
    private static (List<WorkRow>[] ByMedia, List<WorkRow> Other) SplitByMedia(IReadOnlyList<WorkRow> rows, IReadOnlyList<NavItem> navs)
    {
        var filters = navs.Select(n => n.Filter!).ToArray();
        var byMedia = filters.Select(_ => new List<WorkRow>()).ToArray();
        var other = new List<WorkRow>();
        if (filters.Length > 64 || rows.Count < 20_000)
        {
            foreach (var row in rows)
            {
                var any = false;
                for (var i = 0; i < filters.Length; i++)
                {
                    if (filters[i](row.Work))
                    {
                        byMedia[i].Add(row);
                        any = true;
                    }
                }
                if (!any)
                    other.Add(row);
            }
            return (byMedia, other);
        }
        var masks = new ulong[rows.Count];
        System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(0, rows.Count, 8_192), range =>
        {
            for (var at = range.Item1; at < range.Item2; at++)
            {
                var work = rows[at].Work;
                var mask = 0UL;
                for (var i = 0; i < filters.Length; i++)
                {
                    if (filters[i](work))
                        mask |= 1UL << i;
                }
                masks[at] = mask;
            }
        });
        for (var at = 0; at < masks.Length; at++)
        {
            var mask = masks[at];
            if (mask == 0)
            {
                other.Add(rows[at]);
                continue;
            }
            for (var i = 0; mask != 0; i++, mask >>= 1)
            {
                if ((mask & 1) != 0)
                    byMedia[i].Add(rows[at]);
            }
        }
        return (byMedia, other);
    }

    /// <summary>メディアのカードに入る（ダブルクリック・Enter）。</summary>
    private void OpenMediaCard(string mediaId)
    {
        _openMedia = mediaId;
        _openGroup = null;
        ApplyOpenMediaView();
        ResetShown();
        SelectedItem = null;
        ApplyFilter();
        SelectMediaInTree(); // 2026-11-13: メディア別の左のツリーでも選ぶ
    }

    /// <summary>
    /// 表示を覚える先の項目: メディア別でメディアのカードに入っているときはそのメディア、ほかは左の一覧の項目。
    /// 2026-11-12 ユーザー指摘「音声メディアのまとめかたは…フォルダごとにグループ化…この指示出来てませんよ」: メディア別のカードから入ったときも、
    /// そのメディアの表示（作者などのフォルダーごとにまとめる）を使う（前は共通の表示のままだった）。
    /// </summary>
    private NavItem? ViewNav => _openMedia is { } id && ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id) is { } media ? media : SelectedNav;

    /// <summary>メディアのカードに入った・出たときに、そのメディアの表示（出たらメディア別の表示）にする。</summary>
    private void ApplyOpenMediaView()
    {
        // グループの見せ方を変えると LeaveGroups でカードから出てしまうので、入っているメディアとグループを戻す
        var (media, group) = (_openMedia, _openGroup);
        ApplyViewFor(ViewNav);
        (_openMedia, _openGroup) = (media, group);
        RaiseViewScope(); // 戻したメディアの名前で出す
    }

    /// <summary>グループ・メディアのカードから出たことにする（項目・グループの切り替え）。メディアから出たら絞り込みが変わる。</summary>
    /// <summary>
    /// 表示（グループ・見せ方）を変えたとき: グループからは出るが、メディア別で入っているメディアのカードからは出ない
    /// （2026-11-12。表示はそのメディアに覚えるので、中で選び直せる）。一覧を作り直すときは true。
    /// </summary>
    private bool LeaveGroupsForViewChange()
    {
        if (_openMedia is null || _viewMediaId is null)
            return LeaveGroups();
        _openGroup = null;
        return true;
    }

    private bool LeaveGroups()
    {
        var hadMedia = _openMedia is not null;
        _openGroup = null;
        _openMedia = null;
        return hadMedia;
    }
}

// ---- いちばん上のフォルダー（v0.74.0。2026-11-05 ユーザー希望「ジャンルや作家フォルダごとにグループ化したい」）----
// メディアの対象フォルダー（例 マンガ → 30_manga）のすぐ下のフォルダー（作家・ジャンル）ごとにまとめる。中の深さ（fan\2023 など）は問わない。
public sealed partial class ShellViewModel
{
    /// <summary>今見ているメディア（左の一覧のメディア、または「すべて」で入ったメディアのカード）。なければ null。</summary>
    private MediaShelf.Core.Model.MediaDefinition? CurrentMedia => SelectedNav?.Media
        ?? (_openMedia is { } id ? ShownMediaNavs.FirstOrDefault(n => n.Media!.Id == id)?.Media : null);

    /// <summary>メディアを見ていないときの、親フォルダーの見出しの元の印（行に覚えた見出しの key）。</summary>
    private static readonly object NoTopFolderMedia = new();

    /// <summary>
    /// 親フォルダーの見出し。media は今のメディア（呼ぶ側で 1 回だけ求める。CurrentMedia は作品ごとに探すと重い）。
    /// 2026-11-20 フリーズ対策 #2: 行に覚えておき、メディアの対象フォルダーが変わったときだけ求め直す（6 万件で並べ替えのたびに 100 ms かかっていた）。
    /// </summary>
    private static string TopFolderLabel(WorkRow row, MediaShelf.Core.Model.MediaDefinition? media)
    {
        var key = (object?)media?.Folders ?? NoTopFolderMedia;
        if (row.TryGetTopFolderLabel(key, out var label))
            return label;
        var bases = media?.Folders.Where(f => f.RootId == row.Work.RootId).Select(f => f.RelativePath).ToList() ?? [];
        label = AutoGrouping.TopFolderLabel(row.Work.SourcePath, bases, row.RootName);
        row.SetTopFolderLabel(key, label);
        return label;
    }
}
