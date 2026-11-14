using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- バックアップ・重複の左のツリーと上の帯（2026-11-14 ユーザー希望「バックアップと重複画面のUIをなおして」「ほかの画面とそろえる」）----
// フォルダー・タグ別・メディア別・作者別と同じ見た目（SideTreeNode・帯）。
// バックアップ: 今の状態・途中で止まった操作・完全バックアップ（組ごと）・中身が合わないファイル。選ぶとその節まで送る。
// 重複: 「重複」の下に種類（すべて・画像・動画…。数つき）。選ぶとその種類に絞る。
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

    /// <summary>重複の左のツリー（「重複」の下に種類。探す前は「重複」だけ）。</summary>
    public IReadOnlyList<SideTreeNode> DuplicateTree => _duplicateTree ??= BuildDuplicateTree();

    /// <summary>組・種類の数が変わったら作り直し、種類を変えただけなら選んだ印だけ付け替える。</summary>
    private void RaiseDuplicateTree()
    {
        var key = HasDuplicateResult ? string.Join("|", DuplicateKindOptions.Select(o => $"{o.Label}:{o.Count}")) : "";
        if (_duplicateTree is null || key != _duplicateTreeKey)
        {
            _duplicateTreeKey = key;
            _duplicateTree = null;
            OnPropertyChanged(nameof(DuplicateTree));
        }
        else
        {
            foreach (var hub in _duplicateTree)
            {
                hub.IsSelected = DuplicateKind == "すべて";
                foreach (var child in hub.Children)
                    child.IsSelected = child.Key == DuplicateKind;
            }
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
                foreach (var option in DuplicateKindOptions.Where(o => o.Label != "すべて"))
                    hub.Children.Add(new SideTreeNode(SideNodeKind.Group, option.Label, option.Label, option.Count, toolTip: $"{option.Label}の重複だけを出す")
                    {
                        IsSelected = option.IsSelected,
                        Glyph = option.Label switch { "画像" => "", "動画" => "", "音声" => "", _ => "" },
                    });
            }
            hub.IsSelected = DuplicateKind == "すべて";
            return [hub];
        }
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
            SetDuplicateKind(kind == DuplicatesHubLabel ? "すべて" : kind);
            return true;
        }
        return false;
    }
}
