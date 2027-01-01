using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>左のツリーの項目の種類。</summary>
public enum SideNodeKind
{
    /// <summary>まとまりの見出し（「PC」「AI タグ」など）。</summary>
    Group,
    Drive,
    Folder,
    Tag,
    /// <summary>メディア別のメディア（2026-11-13）。</summary>
    Media,
    /// <summary>作者別の作者（2026-11-13）。</summary>
    Author,
    /// <summary>ピン留めした場所（フォルダーのほか。2026-12-23）。</summary>
    Pin,
    /// <summary>開くまでの仮の行・「読み込んでいます…」。</summary>
    Placeholder,
}

/// <summary>
/// フォルダー画面・タグ別の左のツリーの 1 行（2026-11-13 ユーザー希望「フォルダ画面でも新着の整理みたいなフォルダの画面を出したい」
/// 「タグ画面も同じような画面でタグ一覧を出したい。AIタグなのかフォルダタグなのかでフォルダ分けしてる感じ」）。
/// 子は開いたときに初めて作る（フォルダーはディスクを読む。タグは数千あるので開くまで作らない）。
/// </summary>
public sealed partial class SideTreeNode : ObservableObject
{
    private readonly Func<Task<IReadOnlyList<SideTreeNode>>>? _loadChildren;
    private bool _loaded;

    public SideTreeNode(SideNodeKind kind, string header, string? key = null, int? count = null,
        Func<Task<IReadOnlyList<SideTreeNode>>>? loadChildren = null, string? toolTip = null)
    {
        Kind = kind;
        Header = header;
        Key = key;
        Count = count;
        ToolTip = toolTip ?? (kind is SideNodeKind.Folder or SideNodeKind.Drive ? key : null);
        _loadChildren = loadChildren;
        if (loadChildren is not null)
            Children.Add(Placeholder("…"));
    }

    public SideNodeKind Kind { get; }

    public string Header { get; }

    /// <summary>フォルダー・ドライブはパス、タグはタグの名前、まとまりはその名前（覚えておくため）。</summary>
    public string? Key { get; }

    public int? Count { get; }

    /// <summary>ドライブの使っている割合（0〜1。ドライブの行だけ。2026-12-15）。</summary>
    public double? UsedRatio { get; init; }

    public bool HasUsage => UsedRatio is not null;

    /// <summary>行の右の小さい文字（ドライブは空き容量）。</summary>
    public string? SideText { get; init; }

    public string CountText => SideText is not null ? SideText : Count is { } count ? count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) : "";

    public string? ToolTip { get; }

    /// <summary>行のアイコン（Segoe Fluent Icons の字。null なら種類のアイコン）。2026-11-14: バックアップ・重複のツリー。</summary>
    public string? Glyph { get; init; }

    public bool HasGlyph => Glyph is not null;

    /// <summary>押すと開く、ピン留めした場所（SideNodeKind.Pin の行）。</summary>
    public PinnedPlace? Place { get; init; }

    /// <summary>2 行目の小さい文字（重複の「フォルダーの組」の「12 組・3.4 GB」。2026-11-20 重複画面の段階③）。</summary>
    public string? SubHeader { get; init; }

    public bool HasSubHeader => SubHeader is not null;

    /// <summary>子。読み終えたら集まりごと差し替える（タグの「すべて」は 1 万個を超え、1 個ずつ足すと画面の更新が 1 万回走って重い。2026-11-13）。</summary>
    [ObservableProperty]
    public partial ObservableCollection<SideTreeNode> Children { get; private set; } = [];

    public bool IsPlaceholder => Kind == SideNodeKind.Placeholder;

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>ファイルをドラッグして、この行（フォルダー）の上にあるとき（落とす先を目立たせる。選ぶと開いてしまうので選ばない。2026-11-20）。</summary>
    [ObservableProperty]
    public partial bool IsDropTarget { get; set; }

    /// <summary>フォルダー・ドライブの行ならそのパス（ファイルを落とせる先）。</summary>
    public string? FolderPath => Kind is SideNodeKind.Folder or SideNodeKind.Drive ? Key : null;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && !_loaded && _loadChildren is not null)
            _ = LoadChildrenAsync();
    }

    /// <summary>子を読む（開いたとき。読み終えるまで「読み込んでいます…」）。</summary>
    public async Task LoadChildrenAsync()
    {
        if (_loaded || _loadChildren is null)
            return;
        _loaded = true;
        Children = [Placeholder("読み込んでいます…")];
        IReadOnlyList<SideTreeNode> children;
        try
        {
            children = await _loadChildren();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            children = [];
        }
        Children = new ObservableCollection<SideTreeNode>(children);
    }

    public static SideTreeNode Placeholder(string text) => new(SideNodeKind.Placeholder, text);

    /// <summary>子を読んだ（開いたことがある）。</summary>
    public bool IsLoaded => _loaded;

    /// <summary>
    /// 子を新しい並びにする（2026-11-24 ユーザー指摘「フォルダーを追加してもサイドバーに反映されない」）。同じキー（パス）の行は使い回し、
    /// 開いた・選んだ状態とその下を保つ。並びが変わらなければ何もしない。まだ子を読んでいなければ何もしない（開いたときに読む）。
    /// </summary>
    public void ReplaceChildren(IReadOnlyList<SideTreeNode> fresh)
    {
        if (!_loaded)
            return;
        var old = new Dictionary<string, SideTreeNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in Children)
            if (child.Key is { } key)
                old.TryAdd(key, child);
        var next = fresh.Select(n => n.Key is { } key && old.TryGetValue(key, out var same) ? same : n).ToList();
        if (next.SequenceEqual(Children))
            return;
        Children = new ObservableCollection<SideTreeNode>(next);
    }
}

// ---- フォルダー画面・タグ別の左のツリー ----
public sealed partial class ShellViewModel
{
    // ---- フォルダー画面: 登録したフォルダーと PC のドライブ。押すとそのフォルダーを開く ----

    private ObservableCollection<SideTreeNode>? _diskTree;

    /// <summary>フォルダー画面の左のツリー（初めて出すときに作る）。</summary>
    public ObservableCollection<SideTreeNode> DiskTree => _diskTree ??= BuildDiskTree();

    /// <summary>フォルダー画面の左のツリーを出すか。</summary>
    public bool ShowDiskTree => IsFolderMode && !IsTagView;

    private ObservableCollection<SideTreeNode> BuildDiskTree()
    {
        Services.UiActivity.Mark("BuildDiskTree"); // 2026-11-20 フリーズ対策の見張り（#3）
        var tree = new ObservableCollection<SideTreeNode>();
        if (BuildPinnedNode() is { } pinned)
            tree.Add(pinned);
        // 2026-11-20 フリーズ対策 #3: 登録したフォルダーの有無は、読み込んだときに裏で確かめた状態を使う（前はここで問い合わせていた）。
        // ドライブは裏で読んだ値（ReadDrives）。まだ読んでいなければ、読み終わったときに作り直す。
        // 2026-11-22 ユーザー指摘「年齢区分でR18にしてるだけのフォルダが…登録フォルダになってたりと変」: 裏の登録（ルート）ではなく、
        // メディアの対象フォルダーと新着の整理にしたフォルダーを出す（同じ名前が並ぶときは親フォルダーの名前を添える。フルパスはツールチップ）
        var paths = RegisteredFolderPaths();
        _treeFolders = paths;
        var names = paths.Select(p => DiskName(p)).ToList();
        var registered = paths.Select((p, i) => FolderNode(p, names.Count(n => string.Equals(n, names[i], StringComparison.OrdinalIgnoreCase)) > 1
                && System.IO.Path.GetDirectoryName(p) is { } parent ? $"{names[i]}（{DiskName(parent)}）" : names[i], toolTip: p))
            .ToList();
        if (registered.Count > 0)
            tree.Add(GroupNode("登録したフォルダー", registered, "メディアの対象フォルダーと、新着の整理にしたフォルダー"));
        var snapshot = ReadDrives();
        _treeDrives = snapshot;
        var drives = DriveEntries(snapshot).Zip(snapshot, (d, s) => new SideTreeNode(SideNodeKind.Drive, d.Name, d.Path, loadChildren: () => SubfolderNodesAsync(d.Path), toolTip: d.Detail)
        {
            UsedRatio = s.TotalBytes > 0 ? Math.Clamp(1 - (double)s.FreeBytes / s.TotalBytes, 0, 1) : null,
            SideText = s.TotalBytes > 0 ? DriveFreeText(s.FreeBytes) : null,
        }).ToList();
        tree.Add(GroupNode(PcGroup, drives, "この PC のドライブ", "\uE977"));
        return tree;
    }

    /// <summary>左のツリーのドライブの空き（狭いので「74 GB」「1.2 TB」のように短く）。</summary>
    private static string DriveFreeText(long bytes) => bytes >= 1L << 40
        ? (bytes / (double)(1L << 40)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " TB"
        : (bytes >> 30).ToString(System.Globalization.CultureInfo.InvariantCulture) + " GB";

    /// <summary>登録したフォルダーが変わったら、次に出すときに作り直す。</summary>
    private void ResetDiskTree()
    {
        _diskTree = null;
        OnPropertyChanged(nameof(DiskTree));
        RaiseSideFolders();
    }

    /// <summary>左のツリーを作ったときの「登録したフォルダー」（メディア・新着の整理・ルートが変わったら比べる）。</summary>
    private IReadOnlyList<string>? _treeFolders;

    /// <summary>メディアの対象フォルダー・新着の整理・ルートのつながりが変わって、左のツリーの「登録したフォルダー」が変わるなら作り直す（2026-11-22）。</summary>
    private void ResetDiskTreeIfFoldersChanged()
    {
        if (_diskTree is not null && _treeFolders is not null && !_treeFolders.SequenceEqual(RegisteredFolderPaths(), StringComparer.OrdinalIgnoreCase))
            ResetDiskTree();
    }

    private SideTreeNode GroupNode(string header, IReadOnlyList<SideTreeNode> children, string? toolTip = null, string? glyph = null)
    {
        var node = new SideTreeNode(SideNodeKind.Group, header, header, toolTip: toolTip) { Glyph = glyph, IsExpanded = !_closedGroups.Contains(header) };
        node.PropertyChanged += (_, e) =>
        {
            // 閉じたまとまりは覚える
            if (e.PropertyName == nameof(SideTreeNode.IsExpanded) && (node.IsExpanded ? _closedGroups.Remove(header) : _closedGroups.Add(header)))
                SaveSettings();
        };
        foreach (var child in children)
            node.Children.Add(child);
        return node;
    }

    /// <summary>画面の中のツリーで閉じてあるまとまり（ピン留め・登録したフォルダー・PC）。サイドバーの見出しは閉じない。</summary>
    private readonly HashSet<string> _closedGroups = [];

    private static SideTreeNode FolderNode(string path, string name, string? toolTip = null, string? glyph = null) =>
        new(SideNodeKind.Folder, name, path, loadChildren: () => SubfolderNodesAsync(path), toolTip: toolTip) { Glyph = glyph };

    /// <summary>フォルダーの直下のフォルダー（隠し・システムのものは除く。名前の順）。読めなければ空。</summary>
    private static async Task<IReadOnlyList<SideTreeNode>> SubfolderNodesAsync(string path)
    {
        var folders = await Task.Run(() => ReadSubfolders(path)) ?? [];
        return folders.Select(f => FolderNode(f.FullName, f.Name)).ToList();
    }

    /// <summary>フォルダーの直下のフォルダー（裏のスレッドで）。読めなければ null。</summary>
    private static List<(string FullName, string Name)>? ReadSubfolders(string path)
    {
        try
        {
            var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
            return new DirectoryInfo(path).EnumerateDirectories("*", options)
                .Select(d => (d.FullName, d.Name))
                .OrderBy(d => d.Name, ExplorerOrder.Instance) // 2026-11-20: エクスプローラーと同じ名前の順
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    // ---- 左のツリーを今のディスクに合わせる（2026-11-24 ユーザー指摘「わざわざ移動して追加してもサイドバーに反映されない」）----
    // 前はフォルダーの行の子を開いたときに 1 回だけ読み、そのあとフォルダーを作る・消す・移す・名前を変えても古いままだった。
    // 一覧でフォルダーを読んだら同じフォルダーの行の子をそろえ（SyncDiskTree。ディスクは読み直さない）、
    // 作る・消す・貼る・名前の変更・元に戻すのあとは、開いたことのある行の子を読み直す（RefreshDiskTreeAsync）。

    /// <summary>子を読んだことのあるフォルダー・ドライブの行（ツリーを作っていなければなし）。</summary>
    private IEnumerable<SideTreeNode> LoadedDiskNodes() => DiskNodes().Where(n => n.IsLoaded);

    /// <summary>ツリーのフォルダー・ドライブの行すべて（作った分だけ）。</summary>
    private IEnumerable<SideTreeNode> DiskNodes()
    {
        if (_diskTree is null)
            yield break;
        var stack = new Stack<SideTreeNode>(_diskTree);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.FolderPath is not null)
                yield return node;
            foreach (var child in node.Children)
                stack.Push(child);
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>一覧で読んだフォルダーの中のフォルダーに、ツリーの同じフォルダーの行の子をそろえる。</summary>
    private void SyncDiskTree(string path, IEnumerable<(string FullName, string Name)> folders)
    {
        var nodes = LoadedDiskNodes().Where(n => SamePath(n.FolderPath!, path)).ToList();
        if (nodes.Count == 0)
            return;
        var list = folders.ToList();
        foreach (var node in nodes)
            node.ReplaceChildren([.. list.Select(f => FolderNode(f.FullName, f.Name))]);
    }

    /// <summary>開いたことのある行の子を、ディスクから読み直す（読めなかった行はそのまま）。</summary>
    private async Task RefreshDiskTreeAsync()
    {
        var nodes = LoadedDiskNodes().ToList();
        if (nodes.Count == 0)
            return;
        var paths = nodes.Select(n => n.FolderPath!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var read = await Task.Run(() => paths.ToDictionary(p => p, ReadSubfolders, StringComparer.OrdinalIgnoreCase));
        foreach (var node in nodes)
            if (read.TryGetValue(node.FolderPath!, out var folders) && folders is not null)
                node.ReplaceChildren([.. folders.Select(f => FolderNode(f.FullName, f.Name))]);
    }

    /// <summary>そのフォルダーの行を開く（中に作ったフォルダーを見せる。まだ読んでいなければ開いたときに読む）。</summary>
    private void ExpandDiskTree(string path)
    {
        foreach (var node in DiskNodes().Where(n => SamePath(n.FolderPath!, path)).ToList())
            node.IsExpanded = true;
    }

    /// <summary>左のツリーの行を選んだ: フォルダー・ドライブならそこを開く。タグならその作品、タグのまとまりならそのタグを右に並べる。</summary>
    public void OpenSideNode(SideTreeNode? node)
    {
        if (node is { Place: not null })
        {
            OpenPin(node, newTab: false);
            return;
        }
        // 2026-11-27: サイドバーの下の段のフォルダーのツリーは、どの画面でも出ているので先に扱う（設定・バックアップの画面の節と取り違えない）
        if (node is { Kind: SideNodeKind.Folder or SideNodeKind.Drive, Key: { } diskPath })
        {
            foreach (var other in DiskNodes().Where(n => n.IsSelected && !ReferenceEquals(n, node)).ToList())
                other.IsSelected = false; // ピン留めと PC は別のツリーなので、前に選んだほうを外す
            OpenDiskNodeFromSidebar(FolderLocation.OnDisk(diskPath));
            return;
        }
        if (node is { Kind: SideNodeKind.Group, Key: PcGroup } && _diskTree?.Contains(node) == true)
        {
            OpenDiskNodeFromSidebar(FolderLocation.Top); // ドライブの一覧
            return;
        }
        if (node is not null && _diskTree?.Contains(node) == true)
            return; // 「登録したフォルダー」の見出し
        // 2026-11-14: バックアップ・重複の左のツリー
        if (node is not null && (IsBackupPage || IsDuplicatesPage) && OpenToolNode(node))
            return;
        if (node is not null && IsRecoveryPage)
        {
            Recovery.OpenNode(node);
            return;
        }
        // 2026-11-15: 設定の左のツリー（節へ送る）
        if (node is { Key: { } section } && IsSettingsPage)
        {
            SelectSettingsSection(section);
            return;
        }
        switch (node)
        {
            case { Kind: SideNodeKind.Media } or { Kind: SideNodeKind.Group, Key: MediaHubLabel } when ShowMediaTree:
                OpenMediaNode(node);
                break;
            case { Kind: SideNodeKind.Author or SideNodeKind.Group } when IsAuthorCardsPage || IsAuthorView:
                OpenAuthorNode(node);
                break;
            case { Kind: SideNodeKind.Tag, Key: { } name }:
                if (!(IsTagView && TagNames.Key(TagViewName) == TagNames.Key(name)))
                    OpenTagView(name);
                break;
            case { Kind: SideNodeKind.Group, Key: { } group } when (IsTagsPage || IsTagView) && TagGroups.Contains(group):
                TagGroup = group;
                if (IsTagView)
                    CloseTagView(); // タグの作品の画面からは、そのまとまりのタグのカードへ
                break;
        }
    }

    // ---- タグ別: タグを付け方（AI・自分）ごとのフォルダーに分けて出す ----
    // 「フォルダータグ」のまとまりは 2026-11-24 になくした（ユーザー希望「タグ別でフォルダー別のは画面に出さないでほしい」。自動のタグは作品からも外した）

    public const string AllTagsGroup = "すべて";
    public const string AiTagsGroup = "AI タグ";
    public const string ManualTagsGroup = "自分で付けたタグ";

    /// <summary>作者のタグ（作者:名前）。1 つもなければ出さない。</summary>
    public const string AuthorTagsGroup = "作者";

    private static readonly string[] TagGroups = [AllTagsGroup, AuthorTagsGroup, AiTagsGroup, ManualTagsGroup, CommonTagsGroup];

    private string _tagGroup = AllTagsGroup;

    /// <summary>タグ別で右に並べるタグのまとまり。</summary>
    public string TagGroup
    {
        get => _tagGroup;
        set
        {
            if (SetProperty(ref _tagGroup, value))
                OnTagGroupChanged(value);
        }
    }

    private void OnTagGroupChanged(string value)
    {
        _tagShownLimit = ShownPageSize;
        foreach (var node in TagTree)
            node.IsSelected = node.Key == value;
        OnPropertyChanged(nameof(VisibleTagItems));
        OnPropertyChanged(nameof(TagCountText));
        OnPropertyChanged(nameof(HasMoreTags));
    }

    /// <summary>タグ別の上の帯（タグ別 › まとまり）を押した: そのまとまりのタグを並べる。</summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void SelectTagGroup(string? group)
    {
        if (group is not null && TagGroups.Contains(group))
            TagGroup = group;
    }

    /// <summary>タグ別の左のツリー（まとまりごとのフォルダー。開くとタグが並ぶ）。</summary>
    public ObservableCollection<SideTreeNode> TagTree { get; } = [];

    /// <summary>タグがそのまとまりに入るか（付け方を読む前は「すべて」にだけ入れる）。</summary>
    private bool InTagGroup(TagItem tag, string group)
    {
        // 2026-11-24: 多すぎるタグは「多すぎるタグ」にだけ入れる
        if (group == CommonTagsGroup || IsCommonTag(tag))
            return group == CommonTagsGroup && IsCommonTag(tag);
        if (group == AllTagsGroup)
            return true;
        var isAuthor = AuthorTags.NameOf(tag.Name) is not null;
        if (isAuthor || group == AuthorTagsGroup)
            return isAuthor && group == AuthorTagsGroup;
        if (_tagOrigins is not { } origins)
            return false;
        var key = TagNames.Key(tag.Name);
        return group switch
        {
            AiTagsGroup => origins.IsAi(key),
            ManualTagsGroup => origins.IsManual(key, tag.Info.Count, tag.HasAliases),
            _ => false,
        };
    }

    /// <summary>
    /// タグの作品の画面でも、タグ別の左のツリーを出す（2026-11-13 ユーザー希望「タグ画面ではタグを推すとサイドバーのタグが消えるので残して」）。
    /// </summary>
    public bool ShowTagTreeInView => IsTagView;

    /// <summary>タグの作品の画面を開いたら、ツリーでそのタグを選んだ状態にする（開いているまとまりにそのタグの行があるときだけ）。</summary>
    private void SelectTagInTree(string name)
    {
        var key = TagNames.Key(name);
        // 開いているまとまりにそのタグがあれば、そこを選ぶだけ（ほかのまとまりを開くと並びが変わり、スクロールの位置がずれる）
        if (TagTree.Where(n => n.IsExpanded).SelectMany(n => n.Children).FirstOrDefault(c => c.Key is { } k && TagNames.Key(k) == key) is { } shown)
        {
            foreach (var node in TagTree.Concat(TagTree.SelectMany(n => n.Children)))
                node.IsSelected = ReferenceEquals(node, shown);
            return;
        }
        // なければ何も選ばない（前は「すべて」などを開いて選んでいたが、1 万個の行を作るのでタグを押すたびに重かった。2026-11-13 ユーザー報告「タグを推すとかなり重くなる」）
        foreach (var node in TagTree.Concat(TagTree.SelectMany(n => n.Children)))
            node.IsSelected = false;
    }

    /// <summary>タグ・付け方を読み直したら、ツリーを作り直す（開いていたまとまりは開いたまま）。</summary>
    private void RebuildTagTree()
    {
        var expanded = TagTree.Where(n => n.IsExpanded).Select(n => n.Key).ToHashSet();
        TagTree.Clear();
        foreach (var group in TagGroups)
        {
            if (group == CommonTagsGroup && !HasCommonTags)
                continue;
            var tags = BaseTagItems.Where(t => InTagGroup(t, group)).ToList(); // 2026-11-13: 絞り込んでいれば合う作品のタグ
            if (group == AuthorTagsGroup && tags.Count == 0)
                continue;
            var tip = group switch
            {
                AllTagsGroup => "すべてのタグ",
                AuthorTagsGroup => "作品の作者（「作者:名前」のタグ。作者のフォルダーや保存したページから自動で付き、タグの編集で直せます）",
                AiTagsGroup => "AI が画像から付けたタグ",
                ManualTagsGroup => "自分で付けたタグ（作品の右クリック →「タグを編集…」）",
                CommonTagsGroup => $"{_tagCommonLimit:N0} 件以上の作品に付いているタグ（一般的すぎるので、ほかのまとまりには出しません。件数は設定の「メディア」の「タグ」で変えられます）",
                _ => "自分で付けたタグ",
            };
            var loading = _tagOrigins is null && group is not (AllTagsGroup or AuthorTagsGroup);
            var node = new SideTreeNode(SideNodeKind.Group, group, group, loading ? null : tags.Count,
                loading ? null : () => Task.FromResult<IReadOnlyList<SideTreeNode>>(
                    tags.Select(t => new SideTreeNode(SideNodeKind.Tag, t.Name, t.Name, t.Info.Count, toolTip: "押すと、このタグの作品を見る")).ToList()),
                toolTip: loading ? tip + "（数えています…）" : tip)
            {
                IsSelected = group == TagGroup,
            };
            if (expanded.Contains(group))
                node.IsExpanded = true;
            TagTree.Add(node);
        }
        if (IsTagView)
            SelectTagInTree(TagViewName);
    }
}
