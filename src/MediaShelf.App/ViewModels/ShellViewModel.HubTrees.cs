using System.Collections.ObjectModel;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- メディア別・作者別の左のツリー（2026-11-13 ユーザー希望「メディア別もサイドバー出すようにしよう。作者別も似たようなUIに揃えられる？」）----
// フォルダー画面・タグ別と同じ見た目（SideTreeNode）。
// メディア別: 「メディア別」の下に隠していないメディアを並べ、選ぶとそのメディアのカードに入る（「メディア別」を選ぶとカードの一覧へ戻る）。
// 作者別: 作者のフォルダーのあるメディアごとのまとまり（すべて・マンガ・ファンサイト…）。まとまりを選ぶと右の作者のカードをそのメディアの作者だけにし、
// 開くと作者の名前が並ぶ（押すとその作者の画面）。作者の画面でもツリーを残す（タグ別と同じ）。
public sealed partial class ShellViewModel
{
    // ---- メディア別 ----

    /// <summary>メディア別のツリーの「メディア別」（カードの一覧へ戻る）の行の Key。</summary>
    public const string MediaHubNodeKey = "media-hub";

    private ObservableCollection<SideTreeNode>? _mediaTree;

    /// <summary>メディア別の左のツリー（初めて出すときに作る。メディアの設定が変わったら作り直す）。</summary>
    public ObservableCollection<SideTreeNode> MediaTree => _mediaTree ??= BuildMediaTree();

    /// <summary>メディア別の左のツリーを出すか（メディアのカードを並べるメディア別だけ。タグから来た一覧では出さない）。</summary>
    public bool ShowMediaTree => SelectedNav is { Label: MediaHubLabel, IsMedia: false, IsFolderBrowser: false } && !IsTagJump && MediaHubShowsCards;

    /// <summary>メディア別に並べたカード（メディアの Id・名前・件数）。まだ並べていなければ null（そのときは隠していないメディアをすべて出す）。</summary>
    private IReadOnlyList<(string Id, string Label, int Count)>? _mediaTreeCards;

    /// <summary>メディア別のカードを並べ直したら、左のツリーも同じメディア・件数にする（作品のないメディアは出さない）。</summary>
    private void SetMediaTreeCards(IReadOnlyList<(string Id, string Label, int Count)> cards)
    {
        if (_mediaTreeCards is { } old && old.SequenceEqual(cards))
            return;
        _mediaTreeCards = cards;
        ResetMediaTree();
    }

    private ObservableCollection<SideTreeNode> BuildMediaTree()
    {
        var cards = _mediaTreeCards
            ?? [.. ShownMediaNavs.Select(n => (n.Media!.Id, n.Label, -1)).Append((OtherMediaId, OtherMediaLabel, -1))];
        var media = cards
            .Select(c => new SideTreeNode(SideNodeKind.Media, c.Label, c.Id, c.Count < 0 ? null : c.Count,
                toolTip: c.Id == OtherMediaId ? "どのメディアにも入らない作品" : $"{c.Label}のカードを開く"))
            .ToList();
        var hub = GroupNode(MediaHubLabel, media, "メディアのカードの一覧へ戻る");
        var tree = new ObservableCollection<SideTreeNode> { hub };
        SelectMediaInTree(tree);
        return tree;
    }

    /// <summary>メディアの設定が変わったら、ツリーを作り直す。</summary>
    private void ResetMediaTree()
    {
        _mediaTree = null;
        OnPropertyChanged(nameof(MediaTree));
    }

    /// <summary>入っているメディアの行を選んだ状態にする（入っていなければ「メディア別」）。</summary>
    private void SelectMediaInTree(IEnumerable<SideTreeNode>? tree = null)
    {
        tree ??= _mediaTree;
        if (tree is null)
            return;
        foreach (var hub in tree)
        {
            hub.IsSelected = _openMedia is null;
            foreach (var media in hub.Children)
                media.IsSelected = media.Key == _openMedia;
        }
    }

    /// <summary>メディア別のツリーの行を選んだ: そのメディアのカードに入る（「メディア別」ならカードの一覧へ戻る）。</summary>
    private void OpenMediaNode(SideTreeNode node)
    {
        if (node.Kind == SideNodeKind.Media && node.Key is { } id)
        {
            if (_openMedia != id || _openGroup is not null)
                OpenMediaCard(id);
        }
        else if (_openMedia is not null)
        {
            _openGroup = null;
            CloseGroup(); // メディアのカードから出る
        }
        SelectMediaInTree();
    }

    // ---- 作者別 ----

    /// <summary>作者別のツリーの「すべて」。</summary>
    public const string AllAuthorsGroup = "すべて";

    private string _authorGroup = AllAuthorsGroup;

    /// <summary>作者別で右に並べる作者のまとまり（メディアの名前。「すべて」ならすべて）。</summary>
    public string AuthorGroup
    {
        get => _authorGroup;
        set
        {
            if (!SetProperty(ref _authorGroup, value))
                return;
            foreach (var node in AuthorTree)
                node.IsSelected = node.Key == value;
            OnPropertyChanged(nameof(VisibleAuthorItems));
        }
    }

    /// <summary>作者別の上の帯（作者別 › まとまり）を押した: そのまとまりの作者を並べる。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SelectAuthorGroup(string? group)
    {
        if (group is not null)
            AuthorGroup = group;
    }

    /// <summary>作者がそのまとまりに入るか。</summary>
    private static bool InAuthorGroup(AuthorItem author, string group) => group == AllAuthorsGroup || author.MediaLabels.Contains(group);

    /// <summary>作者別の左のツリー（メディアごとのまとまり。開くと作者が並ぶ）。</summary>
    public ObservableCollection<SideTreeNode> AuthorTree { get; } = [];

    /// <summary>作者の画面でも、作者別の左のツリーを出す。</summary>
    public bool ShowAuthorTreeInView => IsAuthorView && AuthorTree.Count > 0;

    partial void OnAuthorItemsChanged(IReadOnlyList<AuthorItem> value) => RebuildAuthorTree();

    /// <summary>作者のカードを作り直したら、ツリーも作り直す（開いていたまとまりは開いたまま。なくなったまとまりを選んでいたら「すべて」）。</summary>
    private void RebuildAuthorTree()
    {
        var expanded = AuthorTree.Where(n => n.IsExpanded).Select(n => n.Key).ToHashSet();
        var labels = AuthorItems.SelectMany(a => a.MediaLabels).Distinct(StringComparer.Ordinal).Order(NaturalStringComparer.Instance).ToList();
        if (_authorGroup != AllAuthorsGroup && !labels.Contains(_authorGroup))
            _authorGroup = AllAuthorsGroup;
        AuthorTree.Clear();
        foreach (var group in labels.Prepend(AllAuthorsGroup))
        {
            var authors = AuthorItems.Where(a => InAuthorGroup(a, group)).ToList();
            var node = new SideTreeNode(SideNodeKind.Group, group, group, authors.Count,
                () => Task.FromResult<IReadOnlyList<SideTreeNode>>(
                    authors.Select(a => new SideTreeNode(SideNodeKind.Author, a.Name, a.Key, a.Count, toolTip: "押すと、この作者の作品を見る")).ToList()),
                toolTip: group == AllAuthorsGroup ? "すべての作者" : $"{group}に作者のフォルダーがある作者")
            {
                IsSelected = group == _authorGroup,
            };
            if (expanded.Contains(group))
                node.IsExpanded = true;
            AuthorTree.Add(node);
        }
        OnPropertyChanged(nameof(AuthorGroup));
        OnPropertyChanged(nameof(ShowAuthorTreeInView));
        if (IsAuthorView)
            SelectAuthorInTree();
    }

    /// <summary>作者の画面を開いたら、開いているまとまりにその作者の行があれば選んだ状態にする（閉じたまとまりは開かない）。</summary>
    private void SelectAuthorInTree()
    {
        var key = IsAuthorView ? AuthorFolders.Key(AuthorViewName) : null;
        var shown = key is null ? null : AuthorTree.Where(n => n.IsExpanded).SelectMany(n => n.Children).FirstOrDefault(c => c.Kind == SideNodeKind.Author && c.Key == key);
        foreach (var node in AuthorTree.Concat(AuthorTree.SelectMany(n => n.Children)))
            node.IsSelected = shown is null ? !IsAuthorView && node.Kind == SideNodeKind.Group && node.Key == _authorGroup : ReferenceEquals(node, shown);
    }

    /// <summary>作者別のツリーの行を選んだ: まとまりならその作者のカード、作者ならその作者の画面。</summary>
    private void OpenAuthorNode(SideTreeNode node)
    {
        switch (node)
        {
            case { Kind: SideNodeKind.Author, Key: { } key }:
                if (!(IsAuthorView && AuthorFolders.Key(AuthorViewName) == key))
                    OpenAuthorView(key, node.Header);
                break;
            case { Kind: SideNodeKind.Group, Key: { } group }:
                AuthorGroup = group;
                if (IsAuthorView)
                    CloseAuthorView(); // 作者の画面からは、そのまとまりの作者のカードへ
                break;
        }
    }
}
