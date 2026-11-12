using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>入れる先の項目の種類（v0.81.0）。</summary>
public enum DestinationKind
{
    /// <summary>フォルダー（メニューを開くと「ここに入れる」「新しいフォルダーを作って入れる…」と中のフォルダー）。</summary>
    Folder,
    /// <summary>「ここに入れる」（押すとそのフォルダーへ移す）。</summary>
    Here,
    /// <summary>「新しいフォルダーを作って入れる…」（名前を聞いて、そのフォルダーの中に作って移す）。</summary>
    NewFolder,
    /// <summary>読み込み中の目印（押せない）。</summary>
    Placeholder,
    /// <summary>メディアのまとまり（「動画 ▾」。中はそのメディアのフォルダー）。</summary>
    Group,
    /// <summary>最近使った入れる先（押すとすぐ移す）。</summary>
    Recent,
    /// <summary>名前で探した入れる先（押すとすぐ移す）。</summary>
    Found,
}

/// <summary>
/// 「入れる先」の 1 つ（v0.79.0。v0.81.0 でメディアごとのまとまり・最近使った先・探した先・新しいフォルダーを足した）。
/// フォルダーの項目は、メニューを開いたときに中のフォルダーを裏で読む（UI スレッドでフォルダーを読まない）。
/// 押せるのは IsAction の項目（ここに入れる・新しいフォルダー・最近・探した先）だけ。
/// </summary>
public sealed partial class MoveDestination : ObservableObject
{
    private readonly Func<string, string?>? _fullPathOf;
    private Task? _loading;

    private MoveDestination(DestinationKind kind, string header, string rootId, string relativePath, string folderText, string pathText,
        ICommand command, Func<string, string?>? fullPathOf)
    {
        Kind = kind;
        Header = header;
        RootId = rootId;
        RelativePath = relativePath;
        FolderText = folderText;
        PathText = pathText;
        Command = command;
        _fullPathOf = fullPathOf;
        if (kind == DestinationKind.Folder)
        {
            Children.Add(Here());
            Children.Add(NewFolderItem());
            Children.Add(Make(DestinationKind.Placeholder, "読み込み中…"));
        }
    }

    /// <summary>一番上の入れる先（メディアの対象フォルダー）。fullPathOf はルートからの相対パスを今のフルパスにする（つながっていなければ null）。</summary>
    public static MoveDestination Top(string header, string rootId, string relativePath, string folderText, ICommand command,
        Func<string, string?> fullPathOf) =>
        new(DestinationKind.Folder, header, rootId, relativePath, folderText, header, command, fullPathOf);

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

    public DestinationKind Kind { get; }

    /// <summary>
    /// 新着の整理の左のツリーで開いているか（2026-11-12）。開くと中のフォルダーを裏で読む。
    /// 開いたままのフォルダーは、移したあとも閉じずにその場で読み直す（Forget）。
    /// </summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
            _ = EnsureLoadedAsync();
    }

    /// <summary>ツリーに出す名前（一番上のフォルダーは「メディア: 」を付けない。まとまりの下に出すので）。</summary>
    public string TreeHeader => Kind == DestinationKind.Folder && Header.IndexOf(": ", StringComparison.Ordinal) is > 0 and var i ? Header[(i + 2)..] : Header;

    /// <summary>ツリーに出す項目（フォルダー・まとまり・読み込み中）。「ここに入れる」「新しいフォルダー…」はツリーでは右クリックに出す。</summary>
    public bool IsTreeNode => Kind is DestinationKind.Folder or DestinationKind.Group or DestinationKind.Placeholder;

    /// <summary>このフォルダーの「新しいフォルダーを作って入れる…」（ツリーの右クリック）。</summary>
    public MoveDestination? NewFolderEntry => Children.FirstOrDefault(c => c.IsNewFolder);

    /// <summary>メニュー・ボタンに出す名前。</summary>
    public string Header { get; }

    /// <summary>メニューの名前（_ をアクセスキーにしない）。</summary>
    public string MenuHeader => (Kind == DestinationKind.Recent ? "最近: " : "") + Header.Replace("_", "__", StringComparison.Ordinal);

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

    public bool IsNewFolder => Kind == DestinationKind.NewFolder;

    public bool IsPlaceholder => Kind == DestinationKind.Placeholder;

    /// <summary>押すと移す項目（メニューで Command を付ける）。</summary>
    public bool IsAction => Kind is DestinationKind.Here or DestinationKind.NewFolder or DestinationKind.Recent or DestinationKind.Found;

    public bool IsEnabled => !IsPlaceholder;

    /// <summary>移す先になれる（押せる項目と、フォルダーそのもの）。まとまり・読み込み中は移す先にならない。</summary>
    public bool CanMoveHere => IsAction || Kind == DestinationKind.Folder;

    /// <summary>メニューの中身（フォルダー: 「ここに入れる」「新しいフォルダー…」と中のフォルダー。まとまり: フォルダー）。</summary>
    public ObservableCollection<MoveDestination> Children { get; } = [];

    private MoveDestination Make(DestinationKind kind, string header) =>
        new(kind, header, RootId, RelativePath, FolderText, PathText, Command, null);

    private MoveDestination Here() => Make(DestinationKind.Here, "ここに入れる");

    private MoveDestination NewFolderItem() => Make(DestinationKind.NewFolder, "新しいフォルダーを作って入れる…");

    /// <summary>中のフォルダーを裏で読んで、メニューに足す（一度だけ）。隠し・システム・リンクのフォルダーは出さない。</summary>
    public Task EnsureLoadedAsync() => _loading ??= LoadAsync();

    /// <summary>読んだ中のフォルダーを忘れる（v1.4.2: 移したあと。次にメニューを開いたときに読み直す）。</summary>
    public void Forget()
    {
        if (Kind != DestinationKind.Folder || _loading is null)
            return;
        if (IsExpanded)
        {
            _loading = ReloadInPlaceAsync(); // ツリーで開いている: 閉じずに読み直す
            return;
        }
        _loading = null;
        Children.Clear();
        Children.Add(Here());
        Children.Add(NewFolderItem());
        Children.Add(Make(DestinationKind.Placeholder, "読み込み中…"));
    }

    private async Task LoadAsync()
    {
        if (Kind != DestinationKind.Folder)
            return;
        var full = _fullPathOf?.Invoke(RelativePath);
        var names = full is null ? [] : await Task.Run(() => ListFolders(full));
        Children.Clear();
        Children.Add(Here());
        Children.Add(NewFolderItem());
        foreach (var name in names)
            Children.Add(SubFolder(name));
    }

    /// <summary>中のフォルダー name の項目。</summary>
    private MoveDestination SubFolder(string name)
    {
        var relative = RelativePath.Length == 0 ? name : RelativePath + "\\" + name;
        return new MoveDestination(DestinationKind.Folder, name, RootId, relative, FolderText + "\\" + name,
            PathText + " › " + name, Command, _fullPathOf);
    }

    /// <summary>中のフォルダーを読み直す。残っているフォルダーは同じ項目を使い（開いたまま）、その中も読み直す。</summary>
    private async Task ReloadInPlaceAsync()
    {
        var full = _fullPathOf?.Invoke(RelativePath);
        var names = full is null ? [] : await Task.Run(() => ListFolders(full));
        var old = Children.Where(c => c.Kind == DestinationKind.Folder)
            .DistinctBy(c => c.Header, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(c => c.Header, StringComparer.OrdinalIgnoreCase);
        Children.Clear();
        Children.Add(Here());
        Children.Add(NewFolderItem());
        foreach (var name in names)
        {
            if (old.TryGetValue(name, out var keep))
            {
                Children.Add(keep);
                keep.Forget();
                continue;
            }
            Children.Add(SubFolder(name));
        }
    }

    internal static IReadOnlyList<string> ListFolders(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateDirectories()
                .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0)
                .Select(d => d.Name)
                .Order(NaturalStringComparer.Instance)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return [];
        }
    }
}

// 受信箱の「入れる先」（v0.79.0。2026-11-06 ユーザー決定）: メディアに登録したフォルダー（とその中のフォルダー）を選ぶと、確認なしですぐ移す。番号のキーは付けない。
// v0.81.0（2026-11-06 ユーザー回答）: 帯はメディアごとの「動画 ▾」にまとめ、最近使った先を先頭に出し、名前で探せるようにし、
// 「新しいフォルダーを作って入れる…」を足した。移し方は前と同じ（上書きしない・別ドライブはコピーして SHA-256 で照合してから元を消す・ジャーナル。§5.11）。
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
    [NotifyPropertyChangedFor(nameof(HasDestinations), nameof(HasNoDestinations), nameof(ShowFolderTree))]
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

    /// <summary>今の画面に合わせて入れる先の範囲を決め、変わったら作り直す（グループに入る・出る・項目の切り替えのたび）。</summary>
    private void UpdateDestinationScope()
    {
        var scope = IsInboxPage && _openMedia is { Length: > 0 } id ? id : null;
        if (scope == _destinationMediaId)
            return;
        _destinationMediaId = scope;
        BuildDestinations();
    }

    /// <summary>メディア・ルート・フォルダー設定が変わったら作り直す（中のフォルダーは開いたときに読み直す）。</summary>
    private void BuildDestinations()
    {
        Destinations = MakeTops(MoveToCommand);
        DestinationGroups = MakeGroups(Destinations, MoveToCommand);
        _destinationIndex = null;
        BuildRecentDestinations();
        UpdateDestinationResults();
    }

    /// <summary>最近使った先と右クリックのメニューを作り直す（入れる先が消えた先は出さない）。</summary>
    private void BuildRecentDestinations()
    {
        RecentDestinations = MakeRecents(Destinations, MoveToCommand);
        DestinationMenu = [.. RecentDestinations, .. DestinationGroups];
        var actionTops = MakeTops(ActionMoveToCommand);
        ActionRecentDestinations = MakeRecents(actionTops, ActionMoveToCommand);
        ActionDestinationGroups = MakeGroups(actionTops, ActionMoveToCommand);
        ActionDestinationMenu = [.. ActionRecentDestinations, .. ActionDestinationGroups];
    }

    private List<MoveDestination> MakeTops(ICommand command)
    {
        var list = new List<MoveDestination>();
        var seen = new HashSet<(string, string)>();
        foreach (var media in _media.Where(m => !m.Hidden && (_destinationMediaId is null || m.Id == _destinationMediaId)).OrderBy(m => m.SortOrder))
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
                        ? Path.Combine(path, relative) : null));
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

    /// <summary>移したあと: 最近使った先の先頭にする（同じ先は 1 つ。5 つまで）。</summary>
    private void RememberDestination(string rootId, string path)
    {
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
            _ = SearchDestinationsAsync();
        else
            UpdateDestinationResults();
    }

    /// <summary>探す欄に文字があるとき: 入れる先の中のフォルダーを（初めてなら裏で読んでから）名前で絞る。</summary>
    public async Task SearchDestinationsAsync()
    {
        if (_destinationIndex is null)
        {
            var tops = Destinations.Select(t => (t.RootId, t.RelativePath, t.FolderText, t.PathText,
                Full: _roots.FirstOrDefault(r => r.Root.Id == t.RootId) is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, t.RelativePath) : null)).ToList();
            _destinationIndex = Task.Run(() => IndexDestinations(tops));
        }
        await _destinationIndex;
        UpdateDestinationResults();
    }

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
    [RelayCommand]
    private Task MoveToFirstResultAsync() =>
        DestinationResults.FirstOrDefault() is { } first ? MoveToAsync(first) : Task.CompletedTask;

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
    /// 保管フォルダーの作品とゲームは移さない。移せた作品は一覧から外れ、同じ位置の次の作品が選ばれる。
    /// </summary>
    [RelayCommand]
    private Task MoveToAsync(MoveDestination? destination)
    {
        if (destination is null || !destination.CanMoveHere)
            return Task.CompletedTask;
        // ビューア・動画の帯の「探した先」もこのコマンド（見ている作品・左の一覧で選んだ作品を移す）
        return IsMediaListVisible ? ActionMoveToAsync(destination) : MoveTargetsAsync(TargetsOf(null), destination);
    }

    /// <summary>
    /// ビューア・プレイヤーの「入れる先」（帯・右クリック）。相手は ActionTargets。
    /// 2026-11-08 ユーザー希望「ビュワーにいたまま」: 見ている作品を移すときは、先に次の作品を開いてから裏で移す（閉じない）。続けて押すと順に移す。
    /// 保管フォルダーの作品とゲームは移せないので、その作品を見ているときは次へ進まない。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ActionMoveToAsync(MoveDestination? destination)
    {
        var targets = ActionTargets;
        if (destination is null || !destination.CanMoveHere || targets.Count == 0)
            return;
        string? newFolder = null;
        if (destination.IsNewFolder && (newFolder = AskNewFolder(destination)) is null)
            return;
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
        await ChangeViewedAsync(movable, settle => MoveTargetsAsync(free, destination, newFolder, settle));
        RebindViewedRows();
    }

    /// <summary>「新しいフォルダーを作って入れる…」: 作るフォルダーの名前を聞く（キャンセルは null）。同じ名前のフォルダーがあればその中へ入れる。</summary>
    private string? AskNewFolder(MoveDestination destination) =>
        _dialogs.PromptText("新しいフォルダーを作って入れる",
            $"「{destination.FolderText}」の中に作るフォルダーの名前（同じ名前のフォルダーがあれば、その中へ入れます）",
            "", "作って移す", [], name => name.Trim().Length == 0 ? "名前を入れてください" : WorkFileOperations.ValidateName(name.Trim()))?.Trim();

    private async Task MoveTargetsAsync(IReadOnlyList<WorkRow> targets, MoveDestination destination, string? newFolder = null, Func<Task>? afterReload = null)
    {
        if (targets.Count == 0 || IsExecuting)
            return;
        if (destination.IsNewFolder && newFolder is null && (newFolder = AskNewFolder(destination)) is null)
            return;
        var blocked = await Task.Run(() => targets.Select(t => _library.MoveBlockReason(t.Work)).ToList());
        var allowed = targets.Where((_, i) => blocked[i] is null).Select(t => t.Work).ToList();
        if (allowed.Count == 0)
        {
            StatusText = blocked.First(b => b is not null)!;
            return;
        }
        var next = FirstIndexOf(allowed.Select(w => w.Id).ToHashSet());
        await RunMovesAsync(allowed, destination, next, targets.Count - allowed.Count, newFolder, afterReload);
        if (destination.Kind == DestinationKind.Found)
            DestinationQuery = "";
    }

    // （2026-11-12 ユーザー希望「整理の画面に、Android Studio のプロジェクトのような入れる先のフォルダーのツリーを出して、
    // 複数選んでドラッグで移したい」）: 新着の整理では左に入れる先のツリー（メディア › 対象フォルダー › 中のフォルダー）を出し、
    // 作品をドラッグしてフォルダーに落とすとそこへ移す。移し方は「入れる先」と同じ（確認なし・上書きしない・別ドライブは照合してから元を消す）。

    /// <summary>新着の整理の左に入れる先のツリーを出すか。</summary>
    public bool ShowFolderTree => IsInboxPage && HasDestinations;

    /// <summary>ドラッグで移す作品: row が複数選択の一部なら選んだ作品すべて、そうでなければ row だけ。</summary>
    public IReadOnlyList<WorkRow> DragTargetsOf(WorkRow row) => TargetsOf(row);

    /// <summary>ツリーのフォルダーに落とした作品を移す（新しいフォルダーの項目なら名前を聞く）。</summary>
    public Task DropOnDestinationAsync(IReadOnlyList<WorkRow> rows, MoveDestination destination) =>
        destination.CanMoveHere && destination.Kind != DestinationKind.Placeholder ? MoveTargetsAsync(rows, destination) : Task.CompletedTask;
}
