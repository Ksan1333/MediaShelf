using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.ViewModels;

/// <summary>練習の画面の一覧・木の 1 項目。</summary>
public sealed class PracticeRow(PracticeNode node, GuidePractice practice)
{
    public PracticeNode Node { get; } = node;

    public string Name => Node.Name;

    public bool IsFolder => Node.IsFolder;

    /// <summary>Segoe Fluent Icons の字（フォルダー・圧縮・動画・音声・プログラム・ファイル）。</summary>
    public string Glyph => Node.IsFolder ? "" : Path.GetExtension(Node.Name).ToLowerInvariant() switch
    {
        ".zip" or ".cbz" => "",
        ".mp4" or ".mkv" => "",
        ".mp3" => "",
        ".exe" => "",
        _ => "",
    };

    public string KindText => Node.IsFolder ? "フォルダー" : Path.GetExtension(Node.Name).TrimStart('.').ToUpperInvariant() + " ファイル";

    /// <summary>扱いの印（直接付けたもの。受け継いだ保管は「保管（親から）」）。整理対象は出さない。</summary>
    public string HandlingText
    {
        get
        {
            var handling = practice.HandlingOf(Node);
            var own = practice.HandlingFrom(Node) == Node;
            return handling switch
            {
                FolderHandling.Keep => own ? "保管" : "保管（親から）",
                FolderHandling.Inbox when own => "新着の整理",
                _ => "",
            };
        }
    }

    /// <summary>木に出す印（直接付けた扱いだけ。受け継いだものは出さない）。</summary>
    public string OwnHandlingText => Node.Handling switch
    {
        FolderHandling.Keep => "保管",
        FolderHandling.Inbox => "新着の整理",
        FolderHandling.Organize when Node.Parent is not null => "整理対象",
        _ => "",
    };

    public bool IsKept => practice.HandlingOf(Node) == FolderHandling.Keep;

    public bool HasHandling => HandlingText.Length > 0;

    /// <summary>移動先の一覧に出す、パスつきの名前。</summary>
    public string PathText => Node.Parent is null ? Node.Name : "ライブラリ › " + Node.Path.Replace("\\", " › ");

    /// <summary>木の行（子のフォルダー）。</summary>
    public IReadOnlyList<PracticeRow> Folders { get; init; } = [];

    public bool IsExpanded { get; set; }

    public bool IsCurrent { get; init; }
}

/// <summary>「やってみよう」の 1 段の表示。</summary>
public sealed record PracticeMissionRow(int Number, PracticeMission Mission, bool IsDone, bool IsCurrent)
{
    public string Title => Mission.Title;

    public string Detail => IsDone ? Mission.Tip : Mission.Hint;

    public bool ShowDetail => IsDone || IsCurrent;
}

/// <summary>
/// ガイドの「画面で試す」（v0.43.0。モーダル）。エクスプローラーのように、架空のライブラリを開く・移す・名前を変える・ごみ箱へ・扱いを決める。
/// 木は GuidePractice がメモリの中にだけ持つ（本物のファイルには触れない）。
/// </summary>
public sealed partial class GuidePracticeViewModel : ObservableObject
{
    private readonly Stack<PracticeNode> _back = new();
    private GuidePractice _practice = GuidePractice.CreateSample();
    private PracticeNode _current;

    public GuidePracticeViewModel(PracticeTopic topic = PracticeTopic.Inbox)
    {
        Topic = topic;
        _current = _practice.Root;
        Refresh();
    }

    public GuidePractice Practice => _practice;

    /// <summary>練習の題（ガイドの章ごと。v0.45.0）。</summary>
    public PracticeTopic Topic { get; }

    /// <summary>窓の題。</summary>
    public string Heading => Topic switch
    {
        PracticeTopic.Structure => "フォルダー構成を試す",
        PracticeTopic.Keep => "保管を試す",
        _ => "新着の整理から移す流れを試す",
    };

    [ObservableProperty]
    public partial IReadOnlyList<PracticeRow> Items { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PracticeRow> Tree { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PracticeRow> Breadcrumbs { get; private set; } = [];

    /// <summary>移動先に選べるフォルダー（すべて。自分の中などは移すときに断る）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<PracticeRow> AllFolders { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PracticeMissionRow> Missions { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial PracticeRow? SelectedItem { get; set; }

    [ObservableProperty]
    public partial string Message { get; private set; } = "ダブルクリックで開く・右クリックで操作・ドラッグで移動。本物のファイルではないので、何をしても大丈夫です。";

    [ObservableProperty]
    public partial bool MessageIsError { get; private set; }

    [ObservableProperty]
    public partial bool IsRenaming { get; private set; }

    [ObservableProperty]
    public partial string RenameText { get; set; } = "";

    [ObservableProperty]
    public partial string ProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsComplete { get; private set; }

    public bool HasSelection => SelectedItem is not null;

    /// <summary>
    /// 木の行を右クリックしたときの操作の対象（一覧の選択より先に使い、使ったら外す）。
    /// 木はメニューを開く間に作り直せないので、開くのではなく対象として覚える。
    /// </summary>
    public PracticeRow? ContextTarget { get; set; }

    private PracticeNode? _renaming;

    private PracticeRow? TakeTarget()
    {
        var target = ContextTarget ?? SelectedItem;
        ContextTarget = null;
        return target;
    }

    partial void OnSelectedItemChanged(PracticeRow? value) => ContextTarget = null;

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoUp => _current.Parent is not null;

    public string CurrentPath => _current.Path;

    public string EmptyText => Items.Count == 0 ? "このフォルダーは空です" : "";

    /// <summary>フォルダーを開く（ファイルなら「アプリで開く」の説明だけ）。</summary>
    [RelayCommand]
    private void Open(PracticeRow? row)
    {
        row ??= SelectedItem;
        if (row is null)
            return;
        if (!row.IsFolder)
        {
            Say($"「{row.Name}」はファイルです。アプリでは、作品をダブルクリックすると中で再生・表示します（ここは練習なので開きません）。");
            return;
        }
        Navigate(row.Node, remember: true);
    }

    [RelayCommand]
    private void Back()
    {
        while (_back.Count > 0)
        {
            var folder = _back.Pop();
            if (folder.Parent is not null || folder == _practice.Root)
            {
                Navigate(folder, remember: false);
                return;
            }
        }
    }

    [RelayCommand]
    private void Up()
    {
        if (_current.Parent is { } parent)
            Navigate(parent, remember: true);
    }

    [RelayCommand]
    private void StartRename()
    {
        if (TakeTarget() is not { } row)
            return;
        _renaming = row.Node;
        RenameText = row.Name;
        IsRenaming = true;
    }

    [RelayCommand]
    private void CommitRename()
    {
        if (!IsRenaming || _renaming is not { } node)
            return;
        var old = node.Name;
        if (Apply(_practice.Rename(node, RenameText), $"「{old}」を「{RenameText.Trim()}」にしました", node))
            IsRenaming = false;
        else if (_practice.HandlingOf(node) == FolderHandling.Keep)
            IsRenaming = false;
    }

    [RelayCommand]
    private void CancelRename() => IsRenaming = false;

    [RelayCommand]
    private void Delete()
    {
        if (TakeTarget() is not { } row)
            return;
        Apply(_practice.Delete(row.Node), $"「{row.Name}」をごみ箱へ移しました（練習なので、本物のごみ箱には入りません）", null);
    }

    /// <summary>選んだ項目を移す（右クリックの「移動先」・ドラッグ）。</summary>
    public void MoveTo(PracticeRow row, PracticeRow target)
    {
        Apply(_practice.Move(row.Node, target.Node), $"「{row.Name}」を「{target.PathText}」へ移しました", row.Node);
    }

    [RelayCommand]
    private void MoveSelectedTo(PracticeRow? target)
    {
        if (TakeTarget() is { } row && target is not null)
            MoveTo(row, target);
    }

    /// <summary>扱いを決める。parameter は organize / keep / inbox / inherit。対象は選んだフォルダー（なければ今のフォルダー）。</summary>
    [RelayCommand]
    private void SetHandling(string? parameter)
    {
        var folder = TakeTarget() is { IsFolder: true } row ? row.Node : _current;
        FolderHandling? handling = parameter switch
        {
            "keep" => FolderHandling.Keep,
            "inbox" => FolderHandling.Inbox,
            "organize" => FolderHandling.Organize,
            _ => null,
        };
        var label = handling switch
        {
            FolderHandling.Keep => "保管（名前の変更・移動・削除をしない）",
            FolderHandling.Inbox => "新着の整理",
            FolderHandling.Organize => "整理対象",
            _ => "親に従う",
        };
        Apply(_practice.SetHandling(folder, handling), $"「{folder.Name}」を{label}にしました。中のフォルダーとファイルも受け継ぎます", SelectedItem?.Node);
    }

    [RelayCommand]
    private void Reset()
    {
        _practice = GuidePractice.CreateSample();
        _back.Clear();
        _current = _practice.Root;
        IsRenaming = false;
        OnPropertyChanged(nameof(Practice));
        Say("最初の状態に戻しました。");
        Refresh();
    }

    private void Navigate(PracticeNode folder, bool remember)
    {
        if (remember && folder != _current)
            _back.Push(_current);
        _current = folder;
        _practice.Visit(folder);
        IsRenaming = false;
        Refresh();
        if (_practice.HandlingOf(folder) == FolderHandling.Inbox)
            Say("新着の整理のフォルダーです。アプリでは、ここに入れたものをサイドバーの「新着の整理」で 1 件ずつ確かめます。");
    }

    /// <summary>操作の結果を出して画面を作り直す。成功なら true。</summary>
    private bool Apply(string? error, string success, PracticeNode? select)
    {
        var before = Missions.Where(m => m.IsDone).Select(m => m.Number).ToHashSet();
        Refresh(error is null ? select : SelectedItem?.Node);
        // 止められたことで済む段（保管の確かめ）もあるので、成功・失敗のどちらでも新しく済んだ段を伝える
        var newly = Missions.FirstOrDefault(m => m.IsDone && !before.Contains(m.Number));
        var note = newly is null ? "" : IsComplete ? "　✓ すべてできました" : $"　✓ 「{newly.Title}」ができました";
        if (error is not null)
        {
            Say(error + (newly is null ? "" : "（これが正しい動きです）") + note, isError: newly is null);
            return false;
        }
        Say(success + note);
        return true;
    }

    private void Say(string text, bool isError = false)
    {
        Message = text;
        MessageIsError = isError;
    }

    private void Refresh(PracticeNode? select = null)
    {
        Items = _current.Children.OrderByDescending(c => c.IsFolder).ThenBy(c => c.Name, Core.Model.NaturalStringComparer.Instance)
            .Select(c => new PracticeRow(c, _practice)).ToList();
        SelectedItem = select is null ? null : Items.FirstOrDefault(i => i.Node == select);
        var crumbs = new List<PracticeRow>();
        for (var node = _current; node is not null; node = node.Parent)
            crumbs.Insert(0, new PracticeRow(node, _practice));
        Breadcrumbs = crumbs;
        Tree = [TreeRow(_practice.Root)];
        AllFolders = _practice.Root.SelfAndDescendants().Where(n => n.IsFolder).Select(n => new PracticeRow(n, _practice)).ToList();
        var missions = GuidePractice.MissionsFor(Topic);
        var states = missions.Select(m => m.Done(_practice)).ToList();
        var current = states.IndexOf(false);
        Missions = missions.Select((m, i) => new PracticeMissionRow(i + 1, m, states[i], i == current)).ToList();
        ProgressText = $"{states.Count(s => s)} / {missions.Count}";
        IsComplete = current < 0;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoUp));
        OnPropertyChanged(nameof(CurrentPath));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>木の行。今のフォルダーまでの親と一番上は開いておく。</summary>
    private PracticeRow TreeRow(PracticeNode folder) => new(folder, _practice)
    {
        Folders = folder.Children.Where(c => c.IsFolder).OrderBy(c => c.Name, Core.Model.NaturalStringComparer.Instance).Select(TreeRow).ToList(),
        IsExpanded = folder.Parent is null || folder.IsSelfOrAncestorOf(_current),
        IsCurrent = folder == _current,
    };

    /// <summary>木の行を選んだら開く（画面から）。</summary>
    public void OpenFromTree(PracticeRow row)
    {
        if (row.Node != _current)
            Navigate(row.Node, remember: true);
    }
}
