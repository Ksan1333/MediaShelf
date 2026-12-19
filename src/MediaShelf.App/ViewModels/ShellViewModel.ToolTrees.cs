using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

// ---- バックアップ・重複の左のツリーと上の帯（2026-11-14 ユーザー希望「バックアップと重複画面のUIをなおして」「ほかの画面とそろえる」）----
// フォルダー・タグ別・メディア別・作者別と同じ見た目（SideTreeNode・帯）。
// バックアップ: 今の状態・途中で止まった操作・完全バックアップ（組ごと）・中身が合わないファイル。選ぶとその節まで送る。
// 重複: 「重複」の下に種類（すべて・画像・動画…。数つき）。選ぶとその種類に絞る。
//       2026-11-20 重複画面の段階③: 同じ階層に「フォルダーの組」（子に組み合わせ）。選ぶとその組み合わせの組に絞る。
public sealed partial class ShellViewModel
{
    // 2026-11-14 ユーザー指摘（見出し・帯・ツリーに「バックアップ」が 3 回並ぶ）: 今の状態の節は「今の状態」と呼ぶ
    public const string BackupStatusSection = "今の状態";
    public const string BackupInterruptedSection = "途中で止まった操作";
    public const string BackupMirrorSection = "完全バックアップ";
    public const string BackupProblemSection = "中身が合わないファイル";

    private string _backupSection = BackupStatusSection;

    /// <summary>バックアップ画面の帯の 2 つ目（選んだ節）。</summary>
    public string BackupSection
    {
        get => _backupSection;
        private set
        {
            if (SetProperty(ref _backupSection, value))
            {
                MarkBackupSection();
            }
        }
    }

    /// <summary>選んだ組（完全バックアップの行。ツリーで組を押したときだけ。その行まで送る）。</summary>
    public const string MirrorKeyPrefix = "mirror:";

    /// <summary>選んだ節まで送る（画面が受け取って、その節が見えるようにする）。</summary>
    public event Action<string>? BackupSectionRequested;

    private IReadOnlyList<SideTreeNode>? _backupTree;

    /// <summary>バックアップの左のツリー（組・問題が変わるたびに作り直す。節を選んだときは選んだ印だけ付け替える）。</summary>
    public IReadOnlyList<SideTreeNode> BackupTree => _backupTree ??= BuildBackupTree();

    private void MarkBackupSection()
    {
        foreach (var node in _backupTree ?? [])
            node.IsSelected = node.Key == BackupSection;
    }

    private IReadOnlyList<SideTreeNode> BuildBackupTree()
    {
        {
            var status = new SideTreeNode(SideNodeKind.Group, BackupStatusSection, BackupStatusSection, toolTip: "今の状態と「すべてバックアップ…」") { Glyph = "" };
            var tree = new List<SideTreeNode> { status };
            if (HasInterrupted)
                tree.Add(new SideTreeNode(SideNodeKind.Group, BackupInterruptedSection, BackupInterruptedSection, Interrupted.Count, toolTip: "途中で止まったコピー・移動") { Glyph = "" });
            var mirrors = new SideTreeNode(SideNodeKind.Group, BackupMirrorSection, BackupMirrorSection, Mirrors.Count, toolTip: "フォルダーの組（押すとその節へ）")
            {
                IsExpanded = true,
                Glyph = "",
            };
            foreach (var row in Mirrors)
                mirrors.Children.Add(new SideTreeNode(SideNodeKind.Group, row.Title, MirrorKeyPrefix + row.Pair.Id, toolTip: $"{row.SourceText}  →  {row.TargetText}") { Glyph = "" });
            tree.Add(mirrors);
            if (HasMirrorProblems)
                tree.Add(new SideTreeNode(SideNodeKind.Group, BackupProblemSection, BackupProblemSection, MirrorProblemCount, toolTip: "中身の照合で見つけたファイル") { Glyph = "" });
            foreach (var node in tree)
                node.IsSelected = node.Key == BackupSection;
            return tree;
        }
    }

    /// <summary>バックアップのツリー・帯で節を選んだ: その節まで送る。</summary>
    [RelayCommand]
    private void SelectBackupSection(string? section)
    {
        if (section is null)
            return;
        BackupSection = section.StartsWith(MirrorKeyPrefix, StringComparison.Ordinal) ? BackupMirrorSection : section;
        BackupSectionRequested?.Invoke(section);
    }

    /// <summary>ツリーで押した組の、完全バックアップの一覧での位置（なければ -1）。</summary>
    public int MirrorIndexOf(string key) =>
        Mirrors.ToList().FindIndex(m => MirrorKeyPrefix + m.Pair.Id == key);

    private void RaiseBackupTree()
    {
        if (BackupSection is BackupInterruptedSection && !HasInterrupted || BackupSection is BackupProblemSection && !HasMirrorProblems)
            _backupSection = BackupStatusSection;
        _backupTree = null;
        OnPropertyChanged(nameof(BackupTree));
        OnPropertyChanged(nameof(BackupSection));
    }

    // ---- 重複 ----

    public const string DuplicatesHubLabel = "重複";

    private IReadOnlyList<SideTreeNode>? _duplicateTree;
    private string _duplicateTreeKey = "";

    /// <summary>重複の左のツリー（「すべての種類」の下に種類、「フォルダーの組」の下に組み合わせ。探す前は「すべての種類」だけ）。</summary>
    public IReadOnlyList<SideTreeNode> DuplicateTree => _duplicateTree ??= BuildDuplicateTree();

    /// <summary>組・種類の数（とフォルダーの組み合わせ）が変わったら作り直し、絞り込みを変えただけなら選んだ印だけ付け替える。</summary>
    private void RaiseDuplicateTree()
    {
        var key = HasDuplicateResult ? string.Join("|", DuplicateKindOptions.Select(o => $"{o.Label}:{o.Count}")) + $"|pairs:{_duplicatePairsVersion}|similar:{_similarRows.Count}|videos:{_similarVideoRows.Count}:{IsFindingSimilarVideos}" : "";
        if (_duplicateTree is null || key != _duplicateTreeKey)
        {
            _duplicateTreeKey = key;
            _duplicateTree = null;
            OnPropertyChanged(nameof(DuplicateTree));
        }
        else
            MarkDuplicateTree(_duplicateTree);
    }

    /// <summary>今の絞り込みの行に選んだ印を付ける（ツリーで選べるのは 1 つだけ: フォルダーの組を選んでいる間は種類に印を付けない）。</summary>
    private void MarkDuplicateTree(IEnumerable<SideTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            node.IsSelected = node.Key switch
            {
                DuplicatesHubLabel => DuplicateKind == "すべて" && _duplicatePairKey is null && _duplicateDirKey is null,
                DuplicateDirsKey => false, // 2026-11-24: 「すべてのフォルダー」は「すべての種類」と同じなので、印は「すべての種類」に付ける
                { } key when IsDuplicateDirKey(key) => key == _duplicateDirKey,
                { } key when key.StartsWith(DuplicateFolderPairs.Prefix, StringComparison.Ordinal) => key == _duplicatePairKey,
                { } key when key.StartsWith(SimilarVideoPrefix, StringComparison.Ordinal) => key == SimilarVideoPrefix + _similarVideoKey && IsSimilarVideoKindShown,
                var key => _duplicatePairKey is null && _duplicateDirKey is null && _similarVideoKey is null && key == DuplicateKind,
            };
            MarkDuplicateTree(node.Children);
        }
    }

    private IReadOnlyList<SideTreeNode> BuildDuplicateTree()
    {
        {
            // 2026-11-14: 見出し・帯と同じ「重複」を避け、ツリーの先頭は「すべての種類」
            var hub = new SideTreeNode(SideNodeKind.Group, "すべての種類", DuplicatesHubLabel, HasDuplicateResult ? _duplicateRows.Count : null,
                toolTip: "すべての種類の重複") { IsExpanded = true, Glyph = "" };
            if (HasDuplicateResult)
            {
                foreach (var option in DuplicateKindOptions.Where(o => o.Label is not ("すべて" or SimilarKind or SimilarVideoKind)))
                    hub.Children.Add(new SideTreeNode(SideNodeKind.Group, option.Label, option.Label, option.Count, toolTip: $"{option.Label}の重複だけを出す")
                    {
                        Glyph = option.Label switch { "画像" => "", "動画" => "", "音声" => "", _ => "" },
                    });
            }
            List<SideTreeNode> roots = [hub];
            // 2026-11-24: 似ている画像（中身が違うので「すべての種類」には入れない）
            if (HasDuplicateResult && _similarRows.Count > 0)
            {
                var similar = new SideTreeNode(SideNodeKind.Group, SimilarKind, SimilarKind, _similarRows.Count,
                    toolTip: "AI（MediaShelf Pocket と同じ画像のベクトル）で一致度 90% 以上の画像の組。中身は違うので、1 件ずつ見て選んでください。"
                        + "下のフォルダーを選ぶと、その中に画像がある組を全部出します")
                { Glyph = "", IsExpanded = true }; // 画像と同じ絵
                foreach (var child in BuildDuplicateDirNodes(_similarRows, SimilarDirPrefix)) // 2026-11-24: 似ている画像もフォルダーごとに
                    similar.Children.Add(child);
                roots.Add(similar);
            }
            if (BuildSimilarVideoNode() is { } videos)
                roots.Add(videos);
            if (HasDuplicateResult && _duplicateRows.Count > 0)
            {
                roots.Add(BuildDuplicateDirsNode()); // 2026-11-24: 全部のフォルダー
                roots.Add(BuildDuplicatePairNode());
                if (DuplicatePairIndex.Folders.Count > 0)
                    roots.Add(BuildDuplicateFolderNode()); // 2026-11-21
            }
            MarkDuplicateTree(roots);
            return roots;
        }
    }

    /// <summary>
    /// 「フォルダーの組」（2026-11-20 重複画面の段階③）: 子に「同じフォルダーの中」と、大きい順に 30 の組み合わせ（「A ⇔ B」「A ⇔ B ⇔ C」と「N 組・X GB」）、
    /// 残りは「ほか N 組み合わせ」として数だけ。
    /// </summary>
    private SideTreeNode BuildDuplicatePairNode()
    {
        var index = DuplicatePairIndex;
        var node = new SideTreeNode(SideNodeKind.Group, "フォルダーの組", DuplicateFolderPairs.AllKey, index.Pairs.Count,
            toolTip: $"重複のあるフォルダーの組み合わせ {index.Pairs.Count:N0}（大きい順）。選ぶと、ファイルがちょうどその組み合わせのフォルダーにある組だけを出します")
        { IsExpanded = true, Glyph = "" };
        if (index.SameFolderGroups > 0)
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, "同じフォルダーの中", DuplicateFolderPairs.SameFolderKey,
                toolTip: "組のファイルが全部同じフォルダーにある組（「自動で選ぶ」の名前と日時の規則で決めます）")
            {
                Glyph = "",
                SubHeader = $"{index.SameFolderGroups:N0} 組・{MoveExecutor.FormatBytes(index.SameFolderSize)}",
            });
        foreach (var pair in index.Pairs.Take(MaxDuplicatePairs))
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, DuplicatePairHeader(pair), pair.Key, toolTip: DuplicatePairToolTip(pair))
            {
                Glyph = "",
                SubHeader = $"{pair.Groups:N0} 組・{MoveExecutor.FormatBytes(pair.Size)}",
            });
        if (index.Pairs.Count > MaxDuplicatePairs)
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, $"ほか {index.Pairs.Count - MaxDuplicatePairs:N0} 組み合わせ", DuplicateFolderPairs.MoreKey,
                toolTip: $"大きい順に {MaxDuplicatePairs} の組み合わせだけを出しています")
            { Glyph = "" });
        return node;
    }

    /// <summary>
    /// 「フォルダー」（2026-11-21 ユーザー希望「2016というフォルダが色んな組にあってめんどい。まとめてやりたい」）: いくつもの組み合わせに出てくるフォルダーを
    /// 大きい順に 30（「2016」と「M 組・X GB・N の組み合わせ」）、残りは「ほか N フォルダー」として数だけ。
    /// </summary>
    private SideTreeNode BuildDuplicateFolderNode()
    {
        var folders = DuplicatePairIndex.Folders;
        var shown = folders.Take(MaxDuplicatePairs).ToList();
        var node = new SideTreeNode(SideNodeKind.Group, "フォルダー", DuplicateFolderPairs.FoldersKey, folders.Count,
            toolTip: $"いくつもの組み合わせに出てくるフォルダー {folders.Count:N0}（大きい順）。選ぶと、そのフォルダーのある組をまとめて出し、"
                + "「残す」か「重複を選ぶ」で組み合わせをまたいでまとめて決められます")
        { IsExpanded = true, Glyph = "" };
        foreach (var (folder, label) in shown.Zip(DuplicateFolderLabels(shown)))
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, label, folder.Key, toolTip: DuplicateFolderToolTip(folder))
            {
                Glyph = "",
                // 組の数と大きさを先に（ツリーの幅に入りきらないとき、うしろの組み合わせの数が切れる）
                SubHeader = $"{folder.Groups:N0} 組・{MoveExecutor.FormatBytes(folder.Size)}・{folder.Pairs:N0} の組み合わせ",
            });
        if (folders.Count > MaxDuplicatePairs)
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, $"ほか {folders.Count - MaxDuplicatePairs:N0} フォルダー", DuplicateFolderPairs.FolderMoreKey,
                toolTip: $"大きい順に {MaxDuplicatePairs} のフォルダーだけを出しています")
            { Glyph = "" });
        return node;
    }


    /// <summary>左のツリーの行を選んだ（バックアップ・重複）。扱ったら true。</summary>
    private bool OpenToolNode(SideTreeNode node)
    {
        if (IsBackupPage && node.Key is { } section)
        {
            SelectBackupSection(section);
            return true;
        }
        if (IsDuplicatesPage && node.Key is { } kind)
        {
            if (kind.StartsWith(SimilarVideoPrefix, StringComparison.Ordinal))
                SetSimilarVideo(kind);
            else if (IsDuplicateDirKey(kind))
                SetDuplicateDir(kind); // 2026-11-24: フォルダーごと
            else if (kind.StartsWith(DuplicateFolderPairs.Prefix, StringComparison.Ordinal))
                SetDuplicatePair(kind); // 2026-11-20 段階③: フォルダーの組
            else
                SetDuplicateKind(kind == DuplicatesHubLabel ? "すべて" : kind);
            return true;
        }
        return false;
    }
}
