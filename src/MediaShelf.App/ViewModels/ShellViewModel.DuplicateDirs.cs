using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// ---- 重複・似ている画像をフォルダーごとに見る（2026-11-24 ユーザー希望「重複で、全てのフォルダを表示し、そのフォルダをタップするとすべての対応してる重複を
// 確認できる構成にして。これは似ている画像も同様です。あと無視も出来るようにしたい」）----
// 左のツリーの「すべてのフォルダー」（中身が同じ組）と「似ている画像」の下に、組のファイルがあるフォルダーを全部、フォルダーの階層で出す
// （探したフォルダーが一番上。数は中のフォルダーも含めた組の数。中に 1 つしかフォルダーがなく組の数が同じなら「A\B」と 1 行にまとめる）。
// 押すと、そのフォルダー（中のフォルダーも含む）にファイルがある組を全部出す。帯の「この N 組を無視する」で、出している組をまとめて無視できる
// （似ている画像の組も無視できるようにした）。
public partial class ShellViewModel
{
    /// <summary>「すべてのフォルダー」（中身が同じ組。押すと全部の組）。</summary>
    public const string DuplicateDirsKey = "dir:all";

    /// <summary>中身が同じ組のフォルダーの鍵の頭（うしろはフォルダーのフルパス）。</summary>
    public const string DuplicateDirPrefix = "dir:path:";

    /// <summary>似ている画像の組のフォルダーの鍵の頭（うしろはフォルダーのフルパス）。</summary>
    public const string SimilarDirPrefix = "simdir:";

    /// <summary>帯のボタンの「この N 組を無視する」。</summary>
    public const string DuplicateIgnoreAllAction = "ignore-all";

    private const string FolderGlyph = "";

    /// <summary>左のツリーで選んだフォルダー（「dir:path:」か「simdir:」で始まる鍵。選んでいなければ null）。</summary>
    private string? _duplicateDirKey;

    /// <summary>種類を変えるのがフォルダーを選んだためか（そのときはフォルダーの絞り込みを外さない）。</summary>
    private bool _settingDuplicateDir;

    /// <summary>今選んでいるフォルダーのフルパス。</summary>
    public string? SelectedDuplicateDir => _duplicateDirKey switch
    {
        null => null,
        var key when key.StartsWith(DuplicateDirPrefix, StringComparison.Ordinal) => key[DuplicateDirPrefix.Length..],
        var key => key[SimilarDirPrefix.Length..],
    };

    private static bool IsDuplicateDirKey(string key) =>
        key == DuplicateDirsKey || key.StartsWith(DuplicateDirPrefix, StringComparison.Ordinal) || key.StartsWith(SimilarDirPrefix, StringComparison.Ordinal);

    /// <summary>左のツリーでフォルダーを選んだ: そのフォルダー（中も含む）にファイルがある組だけを出す。</summary>
    public void SetDuplicateDir(string key)
    {
        if (DuplicateDecisionFilter == DuplicateIgnoredFilter)
            DuplicateDecisionFilter = "すべて";
        _duplicatePairKey = null;
        _duplicateDirKey = key == DuplicateDirsKey ? null : key;
        _duplicatePage = 0;
        var kind = key.StartsWith(SimilarDirPrefix, StringComparison.Ordinal) ? SimilarKind : "すべて";
        if (DuplicateKind != kind)
        {
            _settingDuplicateDir = true;
            try
            {
                DuplicateKind = kind; // 変わると出し直す
            }
            finally
            {
                _settingDuplicateDir = false;
            }
        }
        else
            ShowDuplicates();
    }

    /// <summary>組のファイルのどれかが、選んだフォルダー（中も含む）にあるか（選んでいなければ true）。</summary>
    private bool MatchesDuplicateDir(DuplicateGroupRow group)
    {
        if (SelectedDuplicateDir is not { } dir)
            return true;
        var prefix = Path.EndsInDirectorySeparator(dir) ? dir : dir + Path.DirectorySeparatorChar;
        return group.Files.Any(f => f.File.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>「すべてのフォルダー」の行（子にフォルダーの階層）。</summary>
    private SideTreeNode BuildDuplicateDirsNode()
    {
        var children = BuildDuplicateDirNodes(_duplicateRows, DuplicateDirPrefix);
        var node = new SideTreeNode(SideNodeKind.Group, "すべてのフォルダー", DuplicateDirsKey, _duplicateRows.Count,
            toolTip: "重複のファイルがあるフォルダーを全部出します。フォルダーを選ぶと、その中（下のフォルダーも含む）にファイルがある組を全部出します")
        { IsExpanded = true, Glyph = FolderGlyph };
        foreach (var child in children)
            node.Children.Add(child);
        return node;
    }

    /// <summary>
    /// 組のファイルがあるフォルダーの階層（一番上は探したフォルダー。探したフォルダーの外なら、たどれる一番上）。並びは名前の順。
    /// 中に 1 つしかフォルダーがなく、組がみなその中にあるフォルダーは、その中と 1 行にまとめる（「A\B」）。
    /// </summary>
    private List<SideTreeNode> BuildDuplicateDirNodes(IReadOnlyList<DuplicateGroupRow> rows, string prefix)
    {
        var roots = _duplicateFolders.Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stats = new Dictionary<string, (int Groups, long Size)>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in rows)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in group.Files)
            {
                for (var dir = Path.GetDirectoryName(file.File.FullPath); !string.IsNullOrEmpty(dir);)
                {
                    if (!seen.Add(dir))
                        break; // ここから上は、この組で数えた
                    var (groups, size) = stats.GetValueOrDefault(dir);
                    stats[dir] = (groups + 1, size + group.Set.Size);
                    var parent = roots.Contains(dir) ? null : Path.GetDirectoryName(dir);
                    parents[dir] = string.IsNullOrEmpty(parent) ? null : parent;
                    dir = parents[dir];
                }
            }
        }
        var children = stats.Keys.ToDictionary(k => k, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var tops = new List<string>();
        foreach (var dir in stats.Keys)
        {
            if (parents[dir] is { } parent && children.TryGetValue(parent, out var list))
                list.Add(dir);
            else
                tops.Add(dir);
        }

        SideTreeNode Make(string dir, string label)
        {
            var path = dir;
            var text = label;
            while (children[path] is [var only] && stats[only].Groups == stats[path].Groups)
            {
                path = only;
                text += "\\" + DuplicateFolderPairs.NameOf(only);
            }
            var (groups, size) = stats[path];
            var node = new SideTreeNode(SideNodeKind.Group, text, prefix + path,
                toolTip: $"{DuplicateFolderText(path)}\n{groups:N0} 組・{MoveExecutor.FormatBytes(size)}。選ぶと、この中にファイルがある組を全部出します")
            {
                Glyph = FolderGlyph,
                SubHeader = $"{groups:N0} 組・{MoveExecutor.FormatBytes(size)}",
            };
            foreach (var child in children[path].Order(StringComparer.CurrentCultureIgnoreCase))
                node.Children.Add(Make(child, DuplicateFolderPairs.NameOf(child)));
            return node;
        }

        var nodes = tops.Order(StringComparer.CurrentCultureIgnoreCase).Select(t => Make(t, DuplicateFolderText(t))).ToList();
        if (nodes.Count <= 3)
            foreach (var node in nodes)
                node.IsExpanded = true; // 一番上が少なければ、1 段目まで開いておく
        return nodes;
    }

    /// <summary>帯の「この N 組を無視する」（フォルダー・組み合わせで絞っている間）。出している組のうち、まだ無視していない組。</summary>
    private List<DuplicateGroupRow> IgnorableShownGroups() => [.. _duplicateShown.Where(g => !g.IsIgnored && !g.IsBusy)];

    private DuplicatePairAction? IgnoreAllAction() => IgnorableShownGroups().Count is var count and > 0
        ? new DuplicatePairAction($"この {count:N0} 組を無視する", "いま出している組をまとめて無視します（次に探しても出しません。「無視した」で見られ、右クリックの「無視をやめる」で戻せます）",
            DuplicateIgnoreAllAction)
        : null;

    /// <summary>帯の「この N 組を無視する」: 確かめてから、出している組をまとめて無視する。</summary>
    private void IgnoreShownDuplicates()
    {
        var groups = IgnorableShownGroups();
        if (groups.Count == 0)
            return;
        var where = SelectedDuplicateDir is { } dir ? DuplicateFolderText(dir) : DuplicateCrumbText;
        if (!_dialogs.Confirm("組を無視する", $"「{where}」の {groups.Count:N0} 組を無視します。次に探しても出しません。",
                ["選んでいたファイルの選びは外します", "「無視した」で見られ、右クリックの「この組の無視をやめる」で戻せます"], "無視する"))
            return;
        foreach (var group in groups)
            IgnoreGroupCore(group);
        InvalidateDuplicatePairs();
        _duplicatePage = 0;
        ShowDuplicates();
        StatusText = $"{groups.Count:N0} 組を無視しました。次に探しても出しません（「{DuplicateIgnoredFilter}」で見られます）";
        SaveSettings();
    }
}
