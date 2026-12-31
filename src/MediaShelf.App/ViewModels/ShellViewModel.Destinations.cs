using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>入れる先の項目の種類（v0.81.0）。</summary>
public enum DestinationKind
{
    /// <summary>
    /// フォルダー（メニューを開くと「ここに入れる」と中のフォルダー）。中にフォルダーがないとわかったフォルダー（いちばん下）は、
    /// 下の段を出さず、押すとすぐそこへ移す（<see cref="MoveDestination.IsLeaf"/>。2026-11-20）。
    /// </summary>
    Folder,
    /// <summary>「ここに入れる」（押すとそのフォルダーへ移す）。</summary>
    Here,
    /// <summary>読み込み中の目印（押せない）。</summary>
    Placeholder,
    /// <summary>メディアのまとまり（「動画 ▾」。中はそのメディアのフォルダー）。</summary>
    Group,
    /// <summary>最近使った入れる先（押すとすぐ移す）。</summary>
    Recent,
    /// <summary>名前で探した入れる先（押すとすぐ移す）。</summary>
    Found,
    /// <summary>作品の作者のフォルダー（「作者^名前」。作品と同じ種類のメディアのもの。押すとすぐ移す。2026-11-24）。</summary>
    Author,
    /// <summary>作品のタグと同じ名前のフォルダー（押すとすぐ移す）。</summary>
    Tag,
    /// <summary>「新しいフォルダーを作って入れる…」（作る場所と名前を聞き、作ったフォルダーへ移す）。</summary>
    NewFolder,
    /// <summary>「しまう」（場所は作品ごとに MediaShelf が決める。<see cref="ShellViewModel.ShelfPlaceOf"/>）。</summary>
    Shelf,
}

/// <summary>
/// 「入れる先」の 1 つ（v0.79.0。v0.81.0 でメディアごとのまとまり・最近使った先・探した先を足した）。
/// フォルダーの項目は、メニューを開いたときに中のフォルダーを裏で読む（UI スレッドでフォルダーを読まない）。
/// 押せるのは IsAction の項目（ここに入れる・新しいフォルダー・いちばん下のフォルダー・最近・探した先）だけ。
/// 2026-11-20（ユーザー希望「最下層のフォルダをタップしたら、自動でそこに入れるようにしたい」）: 中のフォルダーを読んだら、そのそれぞれにさらに中のフォルダーがあるかも裏で確かめ、
/// ないもの（いちばん下）は下の段を出さずに、押すとすぐそこへ移す項目にする（メディアのまとまりは、開いたときにその対象フォルダーを確かめる）。
/// </summary>
public sealed partial class MoveDestination : ObservableObject
{
    /// <summary>中のフォルダーを読むときに、続けて「いちばん下か」を確かめる時間（ここまでに確かめたものは、出したときから押せる）。</summary>
    private static readonly TimeSpan LeafCheckBeforeShowing = TimeSpan.FromMilliseconds(100);

    /// <summary>残りを確かめるときに、一度に裏で読むフォルダーの数（確かめたものから順に押せるようにする）。</summary>
    private const int LeafCheckBatch = 32;

    private readonly Func<string, string?>? _fullPathOf;
    private readonly bool _hidesAuthors;
    private Task? _loading;
    private bool _leaf;
    private int _version; // 中の項目を作り直すたびに増やす（古い項目を確かめた結果は捨てる）

    private MoveDestination(DestinationKind kind, string header, string rootId, string relativePath, string folderText, string pathText,
        ICommand command, Func<string, string?>? fullPathOf, bool hidesAuthors = false)
    {
        _hidesAuthors = hidesAuthors;
        Kind = kind;
        Header = header;
        RootId = rootId;
        RelativePath = relativePath;
        FolderText = folderText;
        PathText = pathText;
        Command = command;
        _fullPathOf = fullPathOf;
        if (kind == DestinationKind.Folder)
            ResetChildren();
    }

    /// <summary>
    /// 一番上の入れる先（メディアの対象フォルダー）。fullPathOf はルートからの相対パスを今のフルパスにする（つながっていなければ null）。
    /// hidesAuthors は、中の作者のフォルダー（「作者^名前」）を並べない（新着の整理。その作品の作者のフォルダーは、別に先頭へ出す）。
    /// </summary>
    public static MoveDestination Top(string header, string rootId, string relativePath, string folderText, ICommand command,
        Func<string, string?> fullPathOf, bool hidesAuthors = false) =>
        new(DestinationKind.Folder, header, rootId, relativePath, folderText, header, command, fullPathOf, hidesAuthors);

    /// <summary>メディアのまとまり（「動画 ▾」）。中はそのメディアのフォルダー（Top）。</summary>
    public static MoveDestination Group(string mediaName, IEnumerable<MoveDestination> folders, ICommand command)
    {
        var group = new MoveDestination(DestinationKind.Group, mediaName, "", "", mediaName, mediaName, command, null);
        foreach (var folder in folders)
            group.Children.Add(folder);
        group.IsExpanded = true; // 新着の整理の左のツリーでは、メディアのまとまりを開いておく
        return group;
    }

    /// <summary>押すとすぐ移す 1 つの入れる先（最近使った先・探した先）。pathText は「ドキュメント: マンガ › 作者A」の形。</summary>
    public static MoveDestination Leaf(DestinationKind kind, string pathText, string rootId, string relativePath, string folderText, ICommand command) =>
        new(kind, pathText, rootId, relativePath, folderText, pathText, command, null);

    /// <summary>作品のタグ（tag）と同じ名前のフォルダー。</summary>
    public static MoveDestination OfTag(string tag, string pathText, string rootId, string relativePath, string folderText, ICommand command) =>
        new(DestinationKind.Tag, pathText, rootId, relativePath, folderText, pathText, command, null) { Tag = tag };

    /// <summary>この先を候補に出したもとのタグ（<see cref="DestinationKind.Tag"/> だけ）。</summary>
    public string? Tag { get; private init; }

    /// <summary>候補に出した理由の絵文字（作者・タグ・最近使った先。ほかはフォルダー）。</summary>
    public string Glyph => Kind switch
    {
        DestinationKind.Author => "\uE77B",
        DestinationKind.Tag => "\uE8EC",
        DestinationKind.Recent => "\uE81C",
        _ => "\uE8B7",
    };

    /// <summary>候補に出した理由（ほかは空）。</summary>
    public string Reason => Kind switch { DestinationKind.Author => "作者", DestinationKind.Tag => "タグ", DestinationKind.Recent => "最近", _ => "" };

    /// <summary>候補の説明（理由と場所）。</summary>
    public string Note => Kind switch
    {
        DestinationKind.Author => $"作者のフォルダー: {FolderText}",
        DestinationKind.Tag => $"タグ「{Tag}」と同じ名前のフォルダー: {FolderText}",
        DestinationKind.Recent => $"最近使った先: {FolderText}",
        _ => FolderText,
    };

    /// <summary>場所を決めずに出す「新しいフォルダーを作って入れる…」（メニューの終わり・新着の整理の帯と右の欄・ビューアの帯）。</summary>
    public static MoveDestination NewFolder(ICommand command) =>
        new(DestinationKind.NewFolder, NewFolderHeader, "", "", "作る場所と名前を決めて、作品をそこへ移します", "", command, null);

    private const string NewFolderHeader = "新しいフォルダーを作って入れる…";

    /// <summary>「しまう」。</summary>
    public static MoveDestination Shelf(ICommand command) => new(DestinationKind.Shelf, "しまう", "", "", "", "", command, null);

    public DestinationKind Kind { get; }

    /// <summary>
    /// 新着の整理の左のツリーで開いているか（2026-11-12）。開くと中のフォルダーを裏で読む。
    /// 開いたままのフォルダーは、移したあとも閉じずにその場で読み直す（Forget）。
    /// </summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        // まとまりは作ったときから開いておくので、ここでは中を確かめない（入れる先を作り直すたびにドライブを読まない）
        if (value && Kind == DestinationKind.Folder)
            _ = EnsureLoadedAsync();
    }

    /// <summary>ツリーに出す名前（一番上のフォルダーは「メディア: 」を付けない。まとまりの下に出すので）。</summary>
    public string TreeHeader => Kind == DestinationKind.Folder && Header.IndexOf(": ", StringComparison.Ordinal) is > 0 and var i ? Header[(i + 2)..] : Header;

    /// <summary>ツリーに出す項目（フォルダー・まとまり・読み込み中）。「ここに入れる」「新しいフォルダーを作って入れる…」は、ツリーでは右クリックに出す。</summary>
    public bool IsTreeNode => Kind is DestinationKind.Folder or DestinationKind.Group or DestinationKind.Placeholder;

    /// <summary>メニュー・ボタンに出す名前。</summary>
    public string Header { get; }

    /// <summary>メニューの名前（_ をアクセスキーにしない）。</summary>
    public string MenuHeader => (Reason.Length > 0 ? Reason + ": " : "") + Header.Replace("_", "__", StringComparison.Ordinal);

    public string RootId { get; }

    /// <summary>ルートからの相対パス（空はルートそのもの）。</summary>
    public string RelativePath { get; }

    /// <summary>「ルート名＼相対パス」（説明に出す）。</summary>
    public string FolderText { get; }

    /// <summary>「メディア: フォルダー › 中のフォルダー」（最近・探した先の表示）。</summary>
    public string PathText { get; }

    /// <summary>押すと移す（ShellViewModel.MoveToCommand か ActionMoveToCommand。parameter はこの項目）。</summary>
    public ICommand Command { get; }

    public bool IsHere => Kind == DestinationKind.Here;

    public bool IsPlaceholder => Kind == DestinationKind.Placeholder;

    /// <summary>中にフォルダーがないとわかったフォルダー（いちばん下）。下の段を出さず、押すとすぐそこへ移す（2026-11-20）。</summary>
    public bool IsLeaf => _leaf;

    /// <summary>押すと移す項目（メニューで Command を付ける）。</summary>
    public bool IsAction => Kind is DestinationKind.Here or DestinationKind.Recent or DestinationKind.Found or DestinationKind.Author or DestinationKind.Tag or DestinationKind.NewFolder
        or DestinationKind.Shelf || _leaf;

    public bool IsEnabled => !IsPlaceholder;

    /// <summary>移す先になれる（押せる項目と、フォルダーそのもの）。まとまり・読み込み中は移す先にならない。</summary>
    public bool CanMoveHere => IsAction || Kind == DestinationKind.Folder;

    /// <summary>メニューの中身（フォルダー: 「ここに入れる」「新しいフォルダーを作って入れる…」と中のフォルダー。いちばん下のフォルダーは空。まとまり: フォルダー）。</summary>
    public ObservableCollection<MoveDestination> Children { get; } = [];

    private MoveDestination Make(DestinationKind kind, string header) =>
        new(kind, header, RootId, RelativePath, FolderText, PathText, Command, null);

    private MoveDestination Here() => Make(DestinationKind.Here, "ここに入れる");

    /// <summary>どの段にもある 2 つ（「ここに入れる」「新しいフォルダーを作って入れる…」）だけにする。</summary>
    private void ClearToActions()
    {
        Children.Clear();
        Children.Add(Here());
        Children.Add(Make(DestinationKind.NewFolder, NewFolderHeader));
    }

    /// <summary>開く前の中身（押せる 2 つと「読み込み中…」）。</summary>
    private void ResetChildren()
    {
        ClearToActions();
        Children.Add(Make(DestinationKind.Placeholder, "読み込み中…"));
    }

    /// <summary>
    /// 中のフォルダーを裏で読んで、メニューに足す（一度だけ）。隠し・システム・リンクのフォルダーは出さない。
    /// まとまりは、中のフォルダー（メディアの対象フォルダー）がいちばん下かを確かめる（開くたび）。いちばん下のフォルダーは読むものがない。
    /// </summary>
    public Task EnsureLoadedAsync()
    {
        if (Kind == DestinationKind.Group)
            return _loading is { IsCompleted: false } running ? running : _loading = CheckLeavesAsync([.. Children]);
        if (_leaf)
            return Task.CompletedTask;
        return _loading ??= LoadAsync();
    }

    /// <summary>読んだ中のフォルダーを忘れる（v1.4.2: 移したあと。次にメニューを開いたときに読み直す）。いちばん下のフォルダーはそのまま。</summary>
    public void Forget()
    {
        if (Kind != DestinationKind.Folder || _leaf || _loading is null)
            return;
        if (IsExpanded)
        {
            _loading = ReloadInPlaceAsync(); // ツリーで開いている: 閉じずに読み直す
            return;
        }
        _loading = null;
        _version++;
        ResetChildren();
    }

    private async Task LoadAsync()
    {
        if (Kind != DestinationKind.Folder)
            return;
        var version = ++_version;
        var full = _fullPathOf?.Invoke(RelativePath);
        var read = full is null ? FolderRead.None : await Task.Run(() => ReadFolder(full, _hidesAuthors));
        if (version != _version)
            return; // 読んでいる間に忘れた・読み直した
        ClearToActions();
        var unknown = new List<MoveDestination>();
        for (var i = 0; i < read.Names.Count; i++)
        {
            var sub = SubFolder(read.Names[i]);
            Children.Add(sub);
            if (read.Leaves[i] is { } leaf)
                sub.ApplyLeafCheck(leaf);
            else
                unknown.Add(sub);
        }
        // ツリーで開いたら中にフォルダーがなかった: 開くしるしを消す（メニューでは開いた段を消さないよう、そのまま「ここに入れる」を出す）
        if (full is not null && read.Names.Count == 0 && IsExpanded)
            BecomeLeaf();
        await CheckLeavesAsync(unknown);
    }

    /// <summary>中のフォルダー name の項目。</summary>
    private MoveDestination SubFolder(string name)
    {
        var relative = RelativePath.Length == 0 ? name : RelativePath + "\\" + name;
        return new MoveDestination(DestinationKind.Folder, name, RootId, relative, FolderText + "\\" + name,
            PathText + " › " + name, Command, _fullPathOf, _hidesAuthors);
    }

    /// <summary>中のフォルダーを読み直す（ツリーで開いているとき）。残っているフォルダーは同じ項目を使い（開いたまま）、その中も読み直す。</summary>
    private async Task ReloadInPlaceAsync()
    {
        var version = ++_version;
        var full = _fullPathOf?.Invoke(RelativePath);
        var read = full is null ? FolderRead.None : await Task.Run(() => ReadFolder(full, _hidesAuthors));
        if (version != _version)
            return;
        var old = Children.Where(c => c.Kind == DestinationKind.Folder)
            .DistinctBy(c => c.Header, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(c => c.Header, StringComparer.OrdinalIgnoreCase);
        ClearToActions();
        var unknown = new List<MoveDestination>();
        for (var i = 0; i < read.Names.Count; i++)
        {
            if (old.TryGetValue(read.Names[i], out var child))
            {
                Children.Add(child);
                child.Forget(); // 開いたままなら、その中も読み直す
            }
            else
            {
                child = SubFolder(read.Names[i]);
                Children.Add(child);
            }
            if (read.Leaves[i] is { } leaf)
                child.ApplyLeafCheck(leaf);
            else
                unknown.Add(child);
        }
        if (full is not null && read.Names.Count == 0)
            BecomeLeaf();
        await CheckLeavesAsync(unknown);
    }

    /// <summary>
    /// folders のうち、中にフォルダーがないもの（いちばん下）を裏で確かめて、押すとすぐ移す項目にする（2026-11-20）。
    /// 確かめたものから順に変える。開いて中を読んだフォルダーは変えない（開いている下の段を消さない）。
    /// </summary>
    private async Task CheckLeavesAsync(IReadOnlyList<MoveDestination> folders)
    {
        var version = _version;
        for (var start = 0; start < folders.Count; start += LeafCheckBatch)
        {
            var batch = folders.Skip(start).Take(LeafCheckBatch)
                .Select(f => (Folder: f, Full: f.Kind == DestinationKind.Folder ? f._fullPathOf?.Invoke(f.RelativePath) : null))
                .Where(b => b.Full is not null)
                .ToList();
            if (batch.Count == 0)
                continue;
            var leaves = await Task.Run(() => batch.Select(b => !HasFolders(b.Full!, b.Folder._hidesAuthors)).ToList());
            if (version != _version)
                return; // 中を読み直した（この項目はもう出していない）
            for (var i = 0; i < batch.Count; i++)
                batch[i].Folder.ApplyLeafCheck(leaves[i]);
        }
    }

    /// <summary>確かめた結果を当てる（leaf: 中にフォルダーがない）。開いて中を読んだフォルダーはそのまま。</summary>
    private void ApplyLeafCheck(bool leaf)
    {
        if (Kind != DestinationKind.Folder || (!_leaf && _loading is not null))
            return;
        if (leaf)
            BecomeLeaf();
        else
            BecomeFolder();
    }

    /// <summary>いちばん下のフォルダーにする: 下の段を出さず、押すとすぐ移す。</summary>
    private void BecomeLeaf()
    {
        if (_leaf)
            return;
        _leaf = true;
        _version++;
        Children.Clear();
        OnPropertyChanged(nameof(IsLeaf));
        OnPropertyChanged(nameof(IsAction));
    }

    /// <summary>中にフォルダーができた: 開くフォルダーに戻す（ツリーで開いていれば中を読む）。</summary>
    private void BecomeFolder()
    {
        if (!_leaf)
            return;
        _leaf = false;
        _loading = null;
        _version++;
        ResetChildren();
        OnPropertyChanged(nameof(IsLeaf));
        OnPropertyChanged(nameof(IsAction));
        if (IsExpanded)
            _ = EnsureLoadedAsync();
    }

    /// <summary>読んだ中のフォルダーの名前と、それぞれがいちばん下か（時間内に確かめられなかったものは null）。</summary>
    private readonly record struct FolderRead(IReadOnlyList<string> Names, bool?[] Leaves)
    {
        public static FolderRead None => new([], []);
    }

    /// <summary>中のフォルダーを読み、はじめのほうから時間の許すかぎり「いちばん下か」も確かめる（裏のスレッドで呼ぶ）。</summary>
    private static FolderRead ReadFolder(string full, bool hidesAuthors)
    {
        var names = ListFolders(full, hidesAuthors);
        var leaves = new bool?[names.Count];
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < names.Count && watch.Elapsed < LeafCheckBeforeShowing; i++)
            leaves[i] = !HasFolders(Path.Combine(full, names[i]), hidesAuthors);
        return new FolderRead(names, leaves);
    }

    internal static IReadOnlyList<string> ListFolders(string path, bool hidesAuthors = false)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories()
                .Where(d => IsListed(d, hidesAuthors))
                .Select(d => d.Name)
                .Order(ExplorerOrder.Instance) // 2026-11-20: エクスプローラーと同じ名前の順
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }

    /// <summary>中に（隠し・システム・リンクでない）フォルダーがあるか。読めなければない（いちばん下）とする（読めないフォルダーは中も出せないので）。</summary>
    internal static bool HasFolders(string path, bool hidesAuthors = false)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories().Any(d => IsListed(d, hidesAuthors));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>入れる先に出すフォルダー（隠し・システム・リンクは出さない）。</summary>
    private static bool IsListed(DirectoryInfo folder, bool hidesAuthors) =>
        (folder.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0
        && !(hidesAuthors && AuthorFolders.NameOf(folder.Name) is not null);
}

// 受信箱の「入れる先」（v0.79.0。2026-11-06 ユーザー決定）: メディアに登録したフォルダー（とその中のフォルダー）を選ぶと、確認なしですぐ移す。番号のキーは付けない。
// v0.81.0（2026-11-06 ユーザー回答）: 帯はメディアごとの「動画 ▾」にまとめ、最近使った先を先頭に出し、名前で探せるようにし、
// 移し方は前と同じ（上書きしない・別ドライブはコピーして SHA-256 で照合してから元を消す・ジャーナル。§5.11）。
// 2026-11-20（ユーザー希望）: いちばん下のフォルダーは押すとすぐ移すようにした（MoveDestination.IsLeaf）。
// 2026-12-30（ユーザー希望「新着の整理でフォルダを追加できるようにしたい」・回答「移す先に新しく作る」）: 11/20 に外した
// 「新しいフォルダーを作って入れる…」を戻した（ShellViewModel.NewFolder.cs。いちばん下のフォルダーは、押すとすぐ移すまま）。
public sealed partial class ShellViewModel
{
    /// <summary>最近使った入れる先の数。</summary>
    public const int RecentDestinationLimit = 5;

    /// <summary>探した先を出す数。</summary>
    public const int DestinationResultLimit = 8;

    /// <summary>探すときに読むフォルダーの深さ（入れる先から何階層下まで）と数の上限。</summary>
    private const int DestinationSearchDepth = 3;
    private const int DestinationSearchLimit = 5000;

    /// <summary>入れる先（メディアに登録したフォルダー。メディアの並び → 対象フォルダーの並び。同じフォルダーは 1 つだけ）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDestinations), nameof(HasNoDestinations), nameof(PaneShowsDiskTree))]
    public partial IReadOnlyList<MoveDestination> Destinations { get; private set; } = [];

    /// <summary>受信箱の帯のメディアのまとまり（「動画 ▾」）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> DestinationGroups { get; private set; } = [];

    /// <summary>受信箱の帯の最近使った先（新しい順）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecentDestinations))]
    public partial IReadOnlyList<MoveDestination> RecentDestinations { get; private set; } = [];

    /// <summary>作品・グループの右クリックの「入れる先」（最近使った先 → メディアのまとまり）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> DestinationMenu { get; private set; } = [];

    /// <summary>ビューア・プレイヤーの右クリックの入れる先（見ている作品を移す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> ActionDestinationMenu { get; private set; } = [];

    /// <summary>ビューア・プレイヤーの仕分けの帯（受信箱で開いたとき。v1.4.0）の最近使った先（見ている作品を移す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> ActionRecentDestinations { get; private set; } = [];

    /// <summary>ビューア・プレイヤーの仕分けの帯のメディアのまとまり（「動画 ▾」。見ている作品を移す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> ActionDestinationGroups { get; private set; } = [];

    /// <summary>入れる先を名前で探す欄。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoDestinationResults))]
    public partial string DestinationQuery { get; set; } = "";

    /// <summary>探した先（最大 8 件）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDestinationResults), nameof(ShowNoDestinationResults))]
    public partial IReadOnlyList<MoveDestination> DestinationResults { get; private set; } = [];

    public bool HasDestinations => Destinations.Count > 0;

    public bool HasNoDestinations => Destinations.Count == 0;

    public bool HasRecentDestinations => RecentDestinations.Count > 0;

    public bool HasDestinationResults => DestinationResults.Count > 0;

    /// <summary>探したが見つからない（「見つかりません」を出す）。</summary>
    public bool ShowNoDestinationResults => DestinationResults.Count == 0 && DestinationQuery.Trim().Length > 0 && _destinationIndex is { IsCompleted: true };

    /// <summary>最近使った入れる先（ルートと相対パス。新しい順。settings.json の RecentDestinations）。</summary>
    private List<RecentDestinationState> _recentDestinations = [];

    /// <summary>探すときに使う、入れる先の中のフォルダーの一覧（作り直すまで使い回す）。</summary>
    private Task<IReadOnlyList<(string RootId, string RelativePath, string FolderText, string PathText)>>? _destinationIndex;

    /// <summary>
    /// 入れる先を絞るメディア（Id。null ならすべてのメディア）。v1.15.0（2026-11-11 ユーザー希望「入れる先もメディアごとに変えてほしい」）:
    /// 新着の整理でメディアのカードに入っている間は、そのメディアのフォルダーだけを入れる先にする（「その他」はすべて）。
    /// </summary>
    private string? _destinationMediaId;

    /// <summary>
    /// 入れる先に、作者のフォルダー（「作者^名前」）を並べない。新着の整理では、その作品の作者のフォルダーだけを先頭に出す
    /// （2026-12-31 ユーザー希望「整理で入れる先に作者別を出さないでほしい。出すなら、その動画の作者のみ」）。名前で探したときは出す。
    /// </summary>
    private bool _hidesAuthorFolders;

    /// <summary>今の画面に合わせて入れる先の範囲を決め、変わったら作り直す（グループに入る・出る・項目の切り替えのたび）。</summary>
    private void UpdateDestinationScope()
    {
        var scope = IsInboxPage && _openMedia is { Length: > 0 } id ? id : null;
        if (scope == _destinationMediaId && IsInboxPage == _hidesAuthorFolders)
            return;
        var index = scope == _destinationMediaId ? (_destinationIndex, _foldersByName) : default; // 範囲が同じなら、読んだ一覧をそのまま使う
        (_destinationMediaId, _hidesAuthorFolders) = (scope, IsInboxPage);
        BuildDestinations(index);
    }

    /// <summary>メディア・ルート・フォルダー設定が変わったら作り直す（中のフォルダーは開いたときに読み直す）。</summary>
    private void BuildDestinations() => BuildDestinations(default);

    private void BuildDestinations((Task<IReadOnlyList<(string RootId, string RelativePath, string FolderText, string PathText)>>? Folders,
        Task<ILookup<string, (string RootId, string RelativePath, string FolderText, string PathText)>>? ByName) index)
    {
        Destinations = MakeTops(MoveToCommand);
        DestinationGroups = MakeGroups(Destinations, MoveToCommand);
        (_destinationIndex, _foldersByName) = index;
        BuildRecentDestinations();
        if (DestinationQuery.Trim().Length > 0)
            _ = SearchDestinationsAsync(); // 探している途中なら、新しい入れる先で探し直す
        else
            UpdateDestinationResults();
    }

    /// <summary>最近使った先と右クリックのメニューを作り直す（入れる先が消えた先は出さない）。</summary>
    private void BuildRecentDestinations()
    {
        RecentDestinations = MakeRecents(Destinations, MoveToCommand);
        var actionTops = MakeTops(ActionMoveToCommand);
        ActionRecentDestinations = MakeRecents(actionTops, ActionMoveToCommand);
        ActionDestinationGroups = MakeGroups(actionTops, ActionMoveToCommand);
        RefreshAuthorDestinations(); // 2026-11-24: 作品の作者のフォルダーを先頭に（DestinationMenu・ActionDestinationMenu も作る）
    }

    private List<MoveDestination> MakeTops(ICommand command, bool everyMedia = false)
    {
        var list = new List<MoveDestination>();
        var seen = new HashSet<(string, string)>();
        foreach (var media in _media.Where(m => !m.Hidden && (everyMedia || _destinationMediaId is null || m.Id == _destinationMediaId)).OrderBy(m => m.SortOrder))
        {
            foreach (var folder in media.Folders)
            {
                if (!seen.Add((folder.RootId, folder.RelativePath.ToUpperInvariant())))
                    continue;
                if (_roots.FirstOrDefault(r => r.Root.Id == folder.RootId) is not { } root)
                    continue; // まだ登録していないフォルダー
                // 受信箱のフォルダーは入れる先にしない（入れても受信箱から出ない）
                if (_policies.Resolve(folder.RootId, folder.RelativePath).Handling == FolderHandling.Inbox)
                    continue;
                var name = folder.RelativePath.Length == 0 ? root.Root.DisplayName : Path.GetFileName(folder.RelativePath);
                var text = folder.RelativePath.Length == 0 ? root.Root.DisplayName : root.Root.DisplayName + "\\" + folder.RelativePath;
                var rootId = folder.RootId;
                list.Add(MoveDestination.Top($"{media.Name}: {name}", rootId, folder.RelativePath, text, command,
                    relative => _roots.FirstOrDefault(r => r.Root.Id == rootId) is { State: RootState.Online, CurrentPath: { } path }
                        ? Path.Combine(path, relative) : null, _hidesAuthorFolders));
            }
        }
        return list;
    }

    /// <summary>メディアごとのまとまり（メディアの名前は Top の「メディア: 」の前）。</summary>
    private static List<MoveDestination> MakeGroups(IReadOnlyList<MoveDestination> tops, ICommand command) =>
        tops.GroupBy(t => t.Header[..t.Header.IndexOf(": ", StringComparison.Ordinal)])
            .Select(g => MoveDestination.Group(g.Key, g, command))
            .ToList();

    private List<MoveDestination> MakeRecents(IReadOnlyList<MoveDestination> tops, ICommand command) =>
        _recentDestinations
            .Where(r => AuthorFolders.Find(r.Path) is null) // 前の版で覚えた、ほかの作者のフォルダー
            .Select(r => DescribeDestination(tops, r.RootId, r.Path) is { } d
                ? MoveDestination.Leaf(DestinationKind.Recent, d.PathText, r.RootId, r.Path, d.FolderText, command) : null)
            .OfType<MoveDestination>()
            .ToList();

    /// <summary>ルートと相対パスを「メディア: フォルダー › 中のフォルダー」にする。どの入れる先の中でもなければ null。</summary>
    private static (string PathText, string FolderText)? DescribeDestination(IReadOnlyList<MoveDestination> tops, string rootId, string path)
    {
        var top = tops
            .Where(t => t.RootId == rootId && (t.RelativePath.Length == 0
                || string.Equals(path, t.RelativePath, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(t.RelativePath + "\\", StringComparison.OrdinalIgnoreCase)))
            .MaxBy(t => t.RelativePath.Length);
        if (top is null)
            return null;
        var rest = top.RelativePath.Length == 0 ? path : path.Length > top.RelativePath.Length ? path[(top.RelativePath.Length + 1)..] : "";
        return rest.Length == 0
            ? (top.Header, top.FolderText)
            : (top.Header + " › " + rest.Replace("\\", " › ", StringComparison.Ordinal), top.FolderText + "\\" + rest);
    }

    /// <summary>移したあと: 最近使った先の先頭にする（同じ先は 1 つ。5 つまで）。作者のフォルダーは、ほかの作者の作品には使わないので覚えない。</summary>
    private void RememberDestination(string rootId, string path)
    {
        if (AuthorFolders.Find(path) is not null)
            return;
        _recentDestinations.RemoveAll(r => r.RootId == rootId && string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
        _recentDestinations.Insert(0, new RecentDestinationState(rootId, path));
        if (_recentDestinations.Count > RecentDestinationLimit)
            _recentDestinations.RemoveRange(RecentDestinationLimit, _recentDestinations.Count - RecentDestinationLimit);
        BuildRecentDestinations();
        SaveSettings();
    }

    /// <summary>画面の書き出し用: 最近使った先を 1 つ足す（ファイルは動かさない）。</summary>
    public void SeedRecentDestination(string rootId, string path) => RememberDestination(rootId, path);

    partial void OnDestinationQueryChanged(string value)
    {
        if (value.Trim().Length > 0)
        {
            _ = SearchDestinationsAsync();
            return;
        }
        if (_destinationFoldersChanged)
            ForgetDestinationFolders();
        UpdateDestinationResults();
    }

    private bool _destinationFoldersChanged;

    /// <summary>
    /// 入れた先にフォルダー（フォルダーの作品・作ったフォルダー）が増えたかもしれないので、中のフォルダーと探す一覧を、次に開く・探すときに読み直す。
    /// 次の先を探している途中なら、探し終わるまでは今の一覧のまま（読み直す間、Enter が効かなくなる）。
    /// </summary>
    private void ForgetDestinationFolders()
    {
        foreach (var top in Destinations)
            top.Forget();
        _destinationFoldersChanged = DestinationQuery.Trim().Length > 0;
        if (!_destinationFoldersChanged)
            _destinationIndex = null;
    }

    /// <summary>探す欄に文字があるとき: 入れる先の中のフォルダーを（初めてなら裏で読んでから）名前で絞る。</summary>
    public async Task SearchDestinationsAsync()
    {
        if (_destinationIndex is null)
        {
            var tops = DestinationTops();
            _destinationIndex = Task.Run(() => IndexDestinations(tops));
        }
        var index = _destinationIndex;
        await index;
        if (ReferenceEquals(index, _destinationIndex))
            UpdateDestinationResults();
    }

    /// <summary>中のフォルダーを読む、いちばん上の入れる先（つながっていないものは Full が null）。</summary>
    private List<(string RootId, string RelativePath, string FolderText, string PathText, string? Full)> DestinationTops() =>
        [.. Destinations.Select(t => (t.RootId, t.RelativePath, t.FolderText, t.PathText,
            _roots.FirstOrDefault(r => r.Root.Id == t.RootId) is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, t.RelativePath) : null))];

    private static IReadOnlyList<(string, string, string, string)> IndexDestinations(
        IReadOnlyList<(string RootId, string RelativePath, string FolderText, string PathText, string? Full)> tops)
    {
        // 同じフォルダーが 2 つの入れる先（ルート全体と、その中のフォルダー）の中にあれば、近いほう（深い入れる先）の名前で 1 つだけ出す
        var list = new List<(string, string, string, string)>();
        var seen = new HashSet<(string, string)>();
        foreach (var top in tops.OrderByDescending(t => t.RelativePath.Length))
        {
            if (!seen.Add((top.RootId, top.RelativePath.ToUpperInvariant())))
                continue;
            list.Add((top.RootId, top.RelativePath, top.FolderText, top.PathText));
            if (top.Full is null)
                continue;
            var queue = new Queue<(string Full, string Relative, string FolderText, string PathText, int Depth)>();
            queue.Enqueue((top.Full, top.RelativePath, top.FolderText, top.PathText, 0));
            while (queue.Count > 0 && list.Count < DestinationSearchLimit)
            {
                var (full, relative, folderText, pathText, depth) = queue.Dequeue();
                if (depth >= DestinationSearchDepth)
                    continue;
                foreach (var name in MoveDestination.ListFolders(full))
                {
                    var child = (Full: Path.Combine(full, name), Relative: relative.Length == 0 ? name : relative + "\\" + name,
                        FolderText: folderText + "\\" + name, PathText: pathText + " › " + name, Depth: depth + 1);
                    if (!seen.Add((top.RootId, child.Relative.ToUpperInvariant())))
                        continue; // 深い入れる先で読んだフォルダー（その中も読んである）
                    list.Add((top.RootId, child.Relative, child.FolderText, child.PathText));
                    queue.Enqueue(child);
                }
            }
        }
        return list;
    }

    /// <summary>探す欄の言葉（空白で区切るとすべてを含むもの）で絞る。フォルダー名が言葉で始まるものを先に出す。</summary>
    private void UpdateDestinationResults()
    {
        var words = DestinationQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || _destinationIndex is not { IsCompletedSuccessfully: true } index)
        {
            DestinationResults = [];
            return;
        }
        DestinationResults = index.Result
            .Where(e => words.All(w => e.PathText.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => Path.GetFileName(e.RelativePath).StartsWith(words[^1], StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(e => e.PathText.Length)
            .Take(DestinationResultLimit)
            .Select(e => MoveDestination.Leaf(DestinationKind.Found, e.PathText, e.RootId, e.RelativePath, e.FolderText, MoveToCommand))
            .ToList();
    }

    /// <summary>探す欄で Enter: いちばん上の先へ移す。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task MoveToFirstResultAsync()
    {
        // 出ている行が、今の言葉より前の言葉のもののことがある（裏で読んでいる間など）。違う先へ移さないよう、ここで絞り直す
        UpdateDestinationResults();
        return DestinationResults.FirstOrDefault() is { } first ? MoveToAsync(first) : Task.CompletedTask;
    }

    /// <summary>探す欄で Esc: 言葉を消す。</summary>
    [RelayCommand]
    private void ClearDestinationQuery() => DestinationQuery = "";

    /// <summary>
    /// 入れる先のメニューの 1 段を開いたとき: 中の階層の行にも同じ書式（押せる項目だけ押せる）を渡し、中のフォルダーを読む。
    /// 書式は開いた行の書式をそのまま使う（深さに決まりがないので、XAML の書式からは自分を指せない）。
    /// </summary>
    public static void OpenDestinationSubmenu(System.Windows.Controls.MenuItem item)
    {
        if (item.DataContext is not MoveDestination destination)
            return;
        if (item.ItemContainerStyle is null && item.Style is { } style)
            item.ItemContainerStyle = style;
        _ = destination.EnsureLoadedAsync();
    }

    /// <summary>
    /// 入れる先へすぐ移す（受信箱の帯・右クリックの「入れる先」・最近・探した先）。対象は選んでいる作品（複数選択ならすべて）。
    /// 保管フォルダーの作品とゲームは移さない。移す作品は一覧から外れ、同じ位置の次の作品が選ばれる。
    /// 新着の整理では、ファイルを移し終わるのを待たずに外し、続けて次の作品を移せる（ShellViewModel.FileWork）。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task MoveToAsync(MoveDestination? destination)
    {
        if (destination is null || !destination.CanMoveHere)
            return Task.CompletedTask;
        if (destination.Kind == DestinationKind.NewFolder)
            return MoveToNewFolderAsync(destination, IsMediaListVisible && !IsGalleryActive ? ActionTargets : TargetsOf(null), MoveToAsync);
        // ビューア・動画の帯の「探した先」もこのコマンド（見ている作品・左の一覧で選んだ作品を移す）。
        // 2026-11-22: ギャラリーと並べていて最後に左のギャラリーを押したなら、ギャラリーで選んだ作品を移す（見ている作品なら先に次の作品を開く）
        return IsMediaListVisible && !IsGalleryActive ? ActionMoveToAsync(destination)
            : !IsNewPress("move", SortPressGap) ? Task.CompletedTask
            : IsMediaListVisible ? MoveViewedTargetsAsync(TargetsOf(null), destination)
            : MoveTargetsAsync(TargetsOf(null), destination);
    }

    /// <summary>ビューア・プレイヤーの「入れる先」（帯・右クリック）。相手は ActionTargets。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ActionMoveToAsync(MoveDestination? destination) =>
        destination is { Kind: DestinationKind.NewFolder } ? MoveToNewFolderAsync(destination, ActionTargets, ActionMoveToAsync)
        : destination is not { CanMoveHere: true } || !IsNewPress("move", SortPressGap) ? Task.CompletedTask : MoveViewedTargetsAsync(ActionTargets, destination);

    /// <summary>
    /// ビューア・プレイヤーを出したまま targets を移す（帯・右クリック。2026-11-22 から、ギャラリーと並べた左のギャラリーからも）。
    /// 2026-11-08 ユーザー希望「ビュワーにいたまま」: 見ている作品を移すときは、先に次の作品を開いてから裏で移す（閉じない）。続けて押すと順に移す。
    /// 保管フォルダーの作品とゲームは移せないので、その作品を見ているときは次へ進まない。
    /// </summary>
    private async Task MoveViewedTargetsAsync(IReadOnlyList<WorkRow> targets, MoveDestination destination)
    {
        if (!destination.CanMoveHere || targets.Count == 0)
            return;
        if (LeavingOnMove(targets) is { Count: > 0 } leaving)
        {
            await MoveAtOnceAsync(leaving, destination, targets.Count(IsUnmovable));
            return;
        }
        var viewerBefore = (_viewerList, _viewerListLabel);
        var free = ClaimViewedTargets(targets);
        if (free.Count == 0)
            return;
        List<string?> blocked;
        try
        {
            blocked = await Task.Run(() => free.Select(t => _library.MoveBlockReason(t.Work)).ToList());
        }
        finally
        {
            ReleaseViewedTargets(free);
        }
        var movable = free.Where((_, i) => blocked[i] is null).ToList();
        if (movable.Count == 0)
        {
            StatusText = blocked.First(b => b is not null)!;
            return;
        }
        await ChangeViewedAsync(movable, settle => MoveAndShowAsync(free, destination, settle, viewerBefore));
        RebindViewedRows();
    }

    /// <summary>移さない作品（保管フォルダーの作品・ゲーム）。</summary>
    private static bool IsUnmovable(WorkRow row) => row.Work.IsKept || row.Work.Kind == MediaKind.Game;

    private Task MoveTargetsAsync(IReadOnlyList<WorkRow> targets, MoveDestination destination) =>
        LeavingOnMove(targets) is { Count: > 0 } leaving ? MoveAtOnceAsync(leaving, destination, targets.Count(IsUnmovable))
        : MoveAndShowAsync([.. targets.Where(t => !IsLeaving(t))], destination);

    /// <summary>移し終えてから、一覧を直す（新着の整理のほかの画面。移しても同じ一覧に残ることが多い）。</summary>
    private async Task MoveAndShowAsync(IReadOnlyList<WorkRow> targets, MoveDestination destination, Func<Task>? afterReload = null,
        (IReadOnlyList<WorkRow>? List, string Label) viewerBefore = default)
    {
        if (targets.Count == 0)
            return;
        var blocked = await Task.Run(() => targets.Select(t => _library.MoveBlockReason(t.Work)).ToList());
        var allowed = targets.Where((_, i) => blocked[i] is null).Select(t => t.Work).ToList();
        if (allowed.Count == 0)
        {
            StatusText = blocked.First(b => b is not null)!;
            return;
        }
        if (IsExecuting)
            StatusText = "前の移動が終わりしだい、続けて移します";
        while (IsExecuting)
            await Task.Delay(100);
        var next = FirstIndexOf(allowed.Select(w => w.Id).ToHashSet());
        await RunMovesAsync(allowed, destination, next, targets.Count - allowed.Count, afterReload, viewerBefore);
        if (destination.Kind == DestinationKind.Found)
            DestinationQuery = "";
    }

    /// <summary>ドラッグで移す作品: row が複数選択の一部なら選んだ作品すべて、そうでなければ row だけ。</summary>
    public IReadOnlyList<WorkRow> DragTargetsOf(WorkRow row) => TargetsOf(row);

    /// <summary>ツリーのフォルダーに落とした作品を移す（2026-11-22: ギャラリーと並べているときは、見ている作品なら先に次の作品を開く）。</summary>
    public Task DropOnDestinationAsync(IReadOnlyList<WorkRow> rows, MoveDestination destination) =>
        !destination.CanMoveHere || destination.Kind == DestinationKind.Placeholder ? Task.CompletedTask
        : IsBesideViewer ? MoveViewedTargetsAsync(rows, destination)
        : MoveTargetsAsync(rows, destination);
}
