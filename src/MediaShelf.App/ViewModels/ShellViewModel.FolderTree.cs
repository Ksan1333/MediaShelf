using System.IO;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.App.ViewModels;

// ---- フォルダーの階層（2026-11-22 ユーザー希望「全てのメディア別をフォルダで分け入れるようにしてください。（エクスプローラーみたいな感じ」）----
// グループの「フォルダーの階層」（GroupBy.Tree。メディアの既定）。エクスプローラーと同じく、今いるフォルダーのすぐ下のフォルダー（カード）と、
// そのフォルダーにじかに入っている作品を並べる。フォルダーのカードに入ると、その中を同じように並べる。
// - フォルダーは「ルートの Id|ルートからの相対パス」（_openGroup と、作品の行の GroupLabel＝作品の入っているフォルダー）
// - いちばん上: メディアの対象フォルダー（入れ子の対象フォルダーは外側のもの。メディアでない一覧はルート）。1 つだけなら、その中から始める
//   （いちばん上のフォルダーのカードを挟まない。中の作品がみな 1 つのフォルダーの下にあれば、そのフォルダーから）
// - 戻る（Backspace・Alt+←・戻るボタン）は 1 つ上のフォルダー。帯の区切りで、どの階層へも戻れる
// - 検索欄に入れたら、今のフォルダーの中（下の階層も）で合う作品を平らに並べる（エクスプローラーの検索と同じ）
// - フォルダーのカードの件数・容量・表紙は、下の階層の作品も含める。並びは並べ替えの設定に合わせる（昇順ならフォルダーが先、降順なら作品の後ろ）
// - 新着の整理では使わない（メディアのカードの中は、新着の整理で選んだ分け方。ListGroupBy）
// - 見出しで分ける（GroupDisplay.Sections）ときは、いちばん上のフォルダーからの道筋の見出しで平らに並べる（TreeHeading）
// - 今のフォルダーにない作品を開いたら、その作品のフォルダーに入る（ビューアの一覧もそのフォルダー。EnterTreeFolderOf）
public sealed partial class ShellViewModel
{
    /// <summary>フォルダーの階層のフォルダーで、ルートの Id と相対パスの区切り。</summary>
    private const char TreeRootMark = '|';

    /// <summary>フォルダーの階層で、フォルダーのカードに入っていく一覧か（見出しで分けるときは、フォルダーの道筋の見出しで平らに並べる。TreeHeading）。</summary>
    private bool IsTreeView => _effectiveGroupBy == GroupBy.Tree && GroupBy == GroupBy.Tree && GroupDisplay == GroupDisplay.Folders && IsGrouped && IsGalleryPage;

    /// <summary>今の一覧のいちばん上のフォルダー（ApplyGrouping で決める）。</summary>
    private IReadOnlyList<string> _treeBases = [];

    /// <summary>いちばん上のフォルダーの名前（同じ名前がほかにあれば、ルートの名前を添える）。</summary>
    private Dictionary<string, string> _treeBaseLabels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>今見ているフォルダー。いちばん上が 1 つだけなら、いちばん上（_openGroup が null）でもそのフォルダー。いちばん上のカードを並べているときは null。</summary>
    private string? TreeFolder => _openGroup ?? (_treeBases.Count == 1 ? _treeBases[0] : null);

    /// <summary>検索欄に入れている（今のフォルダーの中で合う作品を平らに並べる）。</summary>
    private bool HasTreeSearch => ShowGalleryFilterBar && !string.IsNullOrWhiteSpace(SearchText);

    /// <summary>メディアを見ていないときの、フォルダーの階層の場所の元の印（行に覚えた場所の key）。</summary>
    private static readonly object NoTreeMedia = new();

    /// <summary>
    /// 作品の入っているフォルダーと、いちばん上のフォルダー（作品の入っているメディアの対象フォルダーのうち一番外側。なければルート）。
    /// media は今のメディア（呼ぶ側で 1 回だけ求める）。行に覚えておき、メディアの対象フォルダーが変わったときだけ求め直す（TopFolderLabel と同じ）。
    /// </summary>
    private static (string Folder, string Base) TreePlaceOf(WorkRow row, MediaDefinition? media)
    {
        var key = (object?)media?.Folders ?? NoTreeMedia;
        if (row.TryGetTreePlace(key, out var place))
            return place;
        var path = row.Work.SourcePath.Replace('/', '\\').Trim('\\');
        var baseLength = -1;
        foreach (var folder in media?.Folders ?? [])
        {
            if (folder.RootId != row.Work.RootId)
                continue;
            var relative = folder.RelativePath.Replace('/', '\\').Trim('\\');
            var contains = relative.Length == 0
                || (path.Length > relative.Length && path[relative.Length] == '\\' && path.StartsWith(relative, StringComparison.OrdinalIgnoreCase));
            if (contains && (baseLength < 0 || relative.Length < baseLength))
                baseLength = relative.Length;
        }
        var prefix = row.Work.RootId + TreeRootMark;
        var slash = path.LastIndexOf('\\');
        place = (prefix + (slash > 0 ? path[..slash] : ""), prefix + (baseLength > 0 ? path[..baseLength] : ""));
        row.SetTreePlace(key, place);
        return place;
    }

    /// <summary>
    /// 見出しで分けるときの見出し: いちばん上のフォルダーからの道筋（「作者^名前 › シリーズ」）。いちばん上のフォルダーにじかにある作品は、そのフォルダーの名前。
    /// </summary>
    private string TreeHeading(WorkRow row, MediaDefinition? media)
    {
        var (folder, top) = TreePlaceOf(row, media);
        if (folder.Length <= top.Length)
            return TreeFolderName(top);
        return folder[(top.Length + (top[^1] == TreeRootMark ? 0 : 1))..].Replace("\\", " › ");
    }

    /// <summary>フォルダーの階層の今のフォルダーの中身（ApplyGrouping から。行の GroupLabel は作品の入っているフォルダーにしてあること）。</summary>
    private List<GalleryItem> BuildTreeItems(MediaDefinition? media)
    {
        var found = new List<string>();
        var byBase = new Dictionary<string, List<WorkRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Works)
        {
            var at = TreePlaceOf(row, media).Base;
            if (!byBase.TryGetValue(at, out var list))
            {
                byBase[at] = list = [];
                found.Add(at);
            }
            list.Add(row);
        }
        // いちばん上が 1 つで、作品がみな 1 つのフォルダーの下にあれば、そこから始める（ルート全体が対象のメディアで「40_audio」のカードだけが並ばないように）。
        // 2 つ以上なら、いちばん上のカードは対象フォルダーそのもの（名前で見分けられるように）
        var groups = new Dictionary<string, List<WorkRow>>(StringComparer.OrdinalIgnoreCase);
        var bases = new List<string>();
        foreach (var at in found)
        {
            var start = found.Count == 1 ? DeepestCommonFolder(at, byBase[at]) : at;
            groups[start] = byBase[at];
            bases.Add(start);
        }
        var names = bases.ToDictionary(b => b, TreeFolderName, StringComparer.OrdinalIgnoreCase);
        var doubled = names.Values.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _treeBaseLabels = bases.ToDictionary(b => b, b => doubled.Contains(names[b]) ? $"{names[b]}（{TreeRootName(b)}）" : names[b], StringComparer.OrdinalIgnoreCase);
        _treeBases = bases;
        // 入っていたフォルダーに作品がなくなったら（移した・絞り込んだ・メディアの対象フォルダーを変えた）、作品のある上のフォルダーへ
        var open = _openGroup;
        // 2026-11-23: 空のフォルダー（作品のない本物のフォルダー）には入ったままにする
        while (open is not null && (!bases.Any(b => IsInTreeFolder(open, b)) || (!Works.Any(r => IsInTreeFolder(r.GroupLabel, open)) && !IsKnownTreeFolder(open))))
            open = TreeUp(open);
        if (open is not null && bases.Count == 1 && string.Equals(open, bases[0], StringComparison.OrdinalIgnoreCase))
            open = null; // いちばん上が 1 つなら、そのフォルダーはいちばん上（null）で表す
        _openGroup = open;
        if (TreeFolder is not { } folder)
            return [.. SortTreeCards(bases.Select(b => (TreeCard(b, _treeBaseLabels[b], groups[b]), groups[b])))];
        if (HasTreeSearch)
            return WithAlbums([.. Works.Where(r => IsInTreeFolder(r.GroupLabel, folder))]); // 検索: 今のフォルダーの中（下の階層も）の合う作品を平らに
        return BuildTreeFolderItems(folder);
    }

    /// <summary>top の下で、rows の作品がみな入っているいちばん深いフォルダー（rows の GroupLabel はみな top の下）。</summary>
    private static string DeepestCommonFolder(string top, List<WorkRow> rows)
    {
        var common = rows[0].GroupLabel;
        foreach (var row in rows)
        {
            while (common.Length > top.Length && !IsInTreeFolder(row.GroupLabel, common))
                common = TreeParentKey(common) ?? top;
            if (common.Length <= top.Length)
                return top;
        }
        return common;
    }

    /// <summary>フォルダーの中身: すぐ下のフォルダーのカード（下の階層の作品も数える）と、じかに入っている作品（並べ替えの順）。</summary>
    private List<GalleryItem> BuildTreeFolderItems(string folder)
    {
        var works = new List<WorkRow>();
        var children = new Dictionary<string, List<WorkRow>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var row in Works)
        {
            var at = row.GroupLabel;
            if (at.Length == folder.Length && string.Equals(at, folder, StringComparison.OrdinalIgnoreCase))
                works.Add(row);
            else if (IsInTreeFolder(at, folder))
            {
                var child = TreeChildKey(folder, at);
                if (!children.TryGetValue(child, out var list))
                {
                    children[child] = list = [];
                    order.Add(child);
                }
                list.Add(row);
            }
        }
        // 2026-11-23: 作品のない本物のフォルダー（空のフォルダー・作ったばかりのフォルダー）もカードにする（TreeEdit）
        var cards = SortTreeCards(order.Select(k => (TreeCard(k, TreeFolderName(k), children[k]), children[k])).Concat(TreeDiskCards(folder, children)).ToList());
        // エクスプローラー（フォルダー画面）と同じく、昇順ならフォルダーが先、降順なら作品の後ろ
        return SortDescending ? [.. works, .. cards] : [.. cards, .. works];
    }

    private static GroupCard TreeCard(string key, string label, List<WorkRow> rows) => IsAlbum(key, rows) ? AlbumCard(label, rows, key)
        : new(label, rows.Count, rows.Sum(r => r.Work.SizeBytes), null, rows[0]) { Covers = [.. rows.Take(4)], FolderKey = key, Rows = rows };

    /// <summary>
    /// フォルダーのカードの並び（フォルダー画面の SortFolders と同じ決め方）。名前は Windows の比べ方、容量は中の作品の合計、
    /// 追加日・更新日は中でいちばん新しい作品、日付は名前の頭の日付（なければ後ろ）、種類は名前の順。降順は昇順をそっくり逆にする。
    /// </summary>
    private List<GroupCard> SortTreeCards(IEnumerable<(GroupCard Card, List<WorkRow> Rows)> cards)
    {
        var byName = ExplorerOrder.Sort(cards, c => c.Card.Title);
        if (SortBy == SortBy.Date)
        {
            var dated = byName.Where(c => FolderFormats.DateOf(c.Card.Title) is not null)
                .OrderBy(c => FolderFormats.DateOf(c.Card.Title), StringComparer.Ordinal).ToList();
            var undated = byName.Where(c => FolderFormats.DateOf(c.Card.Title) is null).ToList();
            if (SortDescending)
            {
                dated.Reverse();
                undated.Reverse();
            }
            return [.. dated.Select(c => c.Card), .. undated.Select(c => c.Card)];
        }
        List<(GroupCard Card, List<WorkRow> Rows)> sorted = SortBy switch
        {
            SortBy.Size => [.. byName.OrderBy(c => c.Card.SizeBytes)],
            SortBy.Added => [.. byName.OrderBy(c => c.Rows.Count == 0 ? DateTime.MinValue : c.Rows.Max(r => r.Work.CreatedAt))],
            SortBy.Modified => [.. byName.OrderBy(c => c.Rows.Count == 0 ? DateTime.MinValue : c.Rows.Max(r => r.Work.ModifiedAt ?? r.Work.CreatedAt))],
            _ => byName,
        };
        if (SortDescending)
            sorted.Reverse();
        return [.. sorted.Select(c => c.Card)];
    }

    /// <summary>下の数え方:「N フォルダー・M 件」（今のフォルダーの外にも作品があれば「（全 K 件）」を添える）。</summary>
    private string TreeCountText()
    {
        if (HasTreeSearch)
            return $"{Items.Count:N0} 件（全 {Works.Count:N0} 件）";
        var folders = Items.Count(i => i is GroupCard);
        var works = Items.Count - folders;
        var shown = folders == 0 ? $"{works:N0} 件" : works == 0 ? $"{folders:N0} フォルダー" : $"{folders:N0} フォルダー・{works:N0} 件";
        return works == Works.Count ? shown : $"{shown}（全 {Works.Count:N0} 件）";
    }

    /// <summary>フォルダーの名前（相対パスの最後。ルートそのものならルートの名前）。</summary>
    private string TreeFolderName(string key)
    {
        var path = key[(key.IndexOf(TreeRootMark) + 1)..];
        return path.Length > 0 ? path[(path.LastIndexOf('\\') + 1)..] : TreeRootName(key);
    }

    /// <summary>帯・タブに出すフォルダーの名前（いちばん上のフォルダーはカードと同じ名前）。</summary>
    private string TreeLabel(string key) => _treeBaseLabels.TryGetValue(key, out var label) ? label : TreeFolderName(key);

    /// <summary>フォルダーのあるルートの名前。</summary>
    private string TreeRootName(string key)
    {
        var mark = key.IndexOf(TreeRootMark);
        var rootId = mark < 0 ? key : key[..mark];
        return _roots.FirstOrDefault(r => r.Root.Id == rootId) is { } root ? RootNameIn(root, _roots) : "?";
    }

    /// <summary>登録したフォルダーの名前。同じ名前のものがほかにもあれば、「動画（E:）」のように場所も付ける。</summary>
    private static string RootNameIn(RootStatus root, IReadOnlyList<RootStatus> roots)
    {
        var name = root.Root.DisplayName;
        var path = root.CurrentPath ?? (root.Root.LastMountPath is { } mount ? System.IO.Path.Combine(mount, root.Root.RelativeRoot) : null);
        return roots.Any(r => r.Root.Id != root.Root.Id && string.Equals(r.Root.DisplayName, name, StringComparison.OrdinalIgnoreCase))
            && System.IO.Path.GetDirectoryName(path) is { Length: > 0 } parent ? $"{name}（{parent.TrimEnd('\\').Replace("\\", " › ")}）" : name;
    }

    /// <summary>1 つ上のフォルダー（ルートの上は null）。</summary>
    private static string? TreeParentKey(string key)
    {
        var mark = key.IndexOf(TreeRootMark);
        if (mark < 0 || mark == key.Length - 1)
            return null;
        var slash = key.LastIndexOf('\\');
        return slash > mark ? key[..slash] : key[..(mark + 1)];
    }

    /// <summary>folder が ancestor そのものか、その下にあるか。</summary>
    private static bool IsInTreeFolder(string folder, string ancestor)
    {
        if (ancestor.Length == 0 || folder.Length < ancestor.Length || !folder.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase))
            return false;
        return folder.Length == ancestor.Length || ancestor[^1] == TreeRootMark || folder[ancestor.Length] == '\\';
    }

    /// <summary>ancestor のすぐ下で、folder を含むフォルダー（folder は ancestor の下にあること）。</summary>
    private static string TreeChildKey(string ancestor, string folder)
    {
        var start = ancestor[^1] == TreeRootMark ? ancestor.Length : ancestor.Length + 1;
        var end = folder.IndexOf('\\', start);
        return end < 0 ? folder : folder[..end];
    }

    /// <summary>key から 1 つ上へ戻る先（いちばん上へ戻るなら null）。</summary>
    private string? TreeUp(string key)
    {
        if (_treeBases.Any(b => string.Equals(b, key, StringComparison.OrdinalIgnoreCase)))
            return null;
        var parent = TreeParentKey(key);
        return parent is null || (_treeBases.Count == 1 && string.Equals(parent, _treeBases[0], StringComparison.OrdinalIgnoreCase)) ? null : parent;
    }

    /// <summary>
    /// 帯の区切り: top（いちばん上。メディアの名前など）› いちばん上のフォルダー（2 つ以上のとき）› … › 今のフォルダー。
    /// 区切りを押すと、そのフォルダーへ戻る（GoToGroupCrumb）。
    /// </summary>
    private void AddTreeCrumbs(List<GroupCrumb> crumbs, string top)
    {
        var here = _openGroup ?? (IsFolderScopedList ? _scopeFolder : null); // 2026-11-27: 日時などで分けているフォルダーの中も
        crumbs.Add(new(top, here is null ? GroupCrumbTarget.Current : GroupCrumbTarget.TreeFolder));
        if (here is not { } open || _treeBases.FirstOrDefault(b => IsInTreeFolder(open, b)) is not { } start)
            return;
        var path = new List<string>();
        if (_treeBases.Count > 1)
            path.Add(start);
        for (var at = start; !string.Equals(at, open, StringComparison.OrdinalIgnoreCase);)
        {
            at = TreeChildKey(at, open);
            path.Add(at);
        }
        foreach (var key in path)
            crumbs.Add(new(TreeLabel(key), ReferenceEquals(key, path[^1]) ? GroupCrumbTarget.Current : GroupCrumbTarget.TreeFolder, key));
    }

    /// <summary>フォルダーへ移る（key が null ならいちばん上）。入っていたフォルダーへ向かうカードを選ぶ（エクスプローラーの「上へ」と同じ）。</summary>
    private void OpenTreeFolder(string? key)
    {
        var from = _openGroup ?? _scopeFolder;
        if (key is not null)
            _treeDiskFolders.Remove(key); // 2026-11-23: 入るたびに本物のフォルダーを読み直す
        MoveToFolderScope(key); // 2026-11-27: そのフォルダーに覚えた並べ替え・グループにする
        if (from is not null && Items.OfType<GroupCard>().FirstOrDefault(c => c.FolderKey is { } k && IsInTreeFolder(from, k)) is { } card)
        {
            EnsureShown(card);
            SelectedItem = card;
        }
    }

    /// <summary>
    /// 今のフォルダーに並んでいない作品をアプリで開く・見るときは、その作品のフォルダーへ入る（ビューアの一覧と、閉じたあとに選ぶ作品をそのフォルダーにする。
    /// 2026-11-07 ユーザー希望「ビュワーを開いたら…その時のフォルダのファイルのみ」と同じ）。検索で平らに並べているときは入らない。
    /// </summary>
    private void EnterTreeFolderOf(WorkRow row)
    {
        if (!IsTreeView || HasTreeSearch || Items.Contains(row) || !Works.Contains(row))
            return;
        OpenGroup(row.GroupLabel);
    }

    /// <summary>作品を見せている項目（今のフォルダーにじかにあれば作品、下の階層ならそこへ向かうフォルダーのカード。Items の順）。</summary>
    private List<GalleryItem> TreeItemsOf(IEnumerable<WorkRow> rows)
    {
        var cards = Items.OfType<GroupCard>().Where(c => c.FolderKey is not null || c.IsAlbum).ToList();
        var shown = Items.OfType<WorkRow>().ToHashSet();
        var wanted = new HashSet<GalleryItem>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            if (shown.Contains(row))
                wanted.Add(row);
            else if (cards.FirstOrDefault(c => c.FolderKey is { } key ? IsInTreeFolder(row.GroupLabel, key) : c.Rows.Contains(row)) is { } card)
                wanted.Add(card);
        }
        return wanted.Count == 0 ? [] : [.. Items.Where(wanted.Contains)];
    }

    /// <summary>選んだフォルダーのカード（下の階層も含めた中の作品）と、いっしょに選んだ作品（Works の順）。</summary>
    private List<WorkRow> WorksInTreeSelection(IReadOnlyList<GroupCard> cards)
    {
        var keys = cards.Select(c => c.FolderKey).OfType<string>().ToList();
        var picked = Items.OfType<WorkRow>().Where(r => r.IsSelected).ToHashSet();
        picked.UnionWith(cards.Where(c => c.FolderKey is null).SelectMany(c => c.Rows)); // 検索で出た、曲をまとめたカード
        return [.. Works.Where(w => picked.Contains(w) || keys.Any(k => IsInTreeFolder(w.GroupLabel, k)))];
    }

    /// <summary>フォルダーの階層のカード・曲をまとめたカードの、ディスクの上のフォルダー（つながっていないドライブのものは除く）。</summary>
    private List<string> TreeFolderPaths(IEnumerable<GroupCard> cards) =>
        [.. cards.Select(FolderKeyOf).OfType<string>()
            .SelectMany(key => key.IndexOf(TreeRootMark) is >= 0 and var mark ? FolderIn(key[..mark], key[(mark + 1)..]) : [])];

    private static string? FolderKeyOf(GroupCard card) => card.FolderKey ?? (card.IsAlbum ? AudioAlbum.Of(card.Rows[0].Work)?.Key : null);

    /// <summary>フォルダーの階層のカードの右クリック「エクスプローラーで開く」。</summary>
    [RelayCommand]
    private void RevealTreeFolder(GroupCard? card)
    {
        if (card is null || FolderKeyOf(card) is not { } key || key.IndexOf(TreeRootMark) is not (var mark and >= 0))
            return;
        var rootId = key[..mark];
        var root = _roots.FirstOrDefault(r => r.Root.Id == rootId);
        if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
        {
            StatusText = $"「{card!.Title}」のドライブが接続されていません";
            return;
        }
        var path = Path.Combine(rootPath, key[(mark + 1)..]);
        var title = card!.Title;
        OpenInBackground(() => _opener.Open(path), result => result == OpenResult.Opened ? $"「{title}」を開きました" : $"「{title}」を開けませんでした");
    }
}
