using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「入れる先」の 1 つ（v0.79.0）。一番上はメディアに登録したフォルダー（「ドキュメント: マンガ」）で、右クリックのメニューでは
/// 中のフォルダーへ階層でたどれる。中のフォルダーはメニューを開いたときに裏で読む（UI スレッドでフォルダーを読まない）。
/// IsHere の項目は「ここに入れる」（押すとこのフォルダーへすぐ移す）。IsPlaceholder は読み込み中の目印（押せない）。
/// </summary>
public sealed partial class MoveDestination : ObservableObject
{
    private readonly Func<string, string?>? _fullPathOf;
    private Task? _loading;

    private MoveDestination(string header, string rootId, string relativePath, string folderText, ICommand command,
        Func<string, string?>? fullPathOf, bool isHere, bool isPlaceholder)
    {
        Header = header;
        RootId = rootId;
        RelativePath = relativePath;
        FolderText = folderText;
        Command = command;
        _fullPathOf = fullPathOf;
        IsHere = isHere;
        IsPlaceholder = isPlaceholder;
        if (!isHere && !isPlaceholder)
        {
            Children.Add(Here());
            Children.Add(new MoveDestination("読み込み中…", rootId, relativePath, folderText, command, null, false, true));
        }
    }

    /// <summary>一番上の入れる先（メディアの対象フォルダー）。fullPathOf はルートからの相対パスを今のフルパスにする（つながっていなければ null）。</summary>
    public static MoveDestination Top(string header, string rootId, string relativePath, string folderText, ICommand command,
        Func<string, string?> fullPathOf) =>
        new(header, rootId, relativePath, folderText, command, fullPathOf, false, false);

    /// <summary>メニューに出す名前。</summary>
    public string Header { get; }

    /// <summary>メニューの名前（_ をアクセスキーにしない）。</summary>
    public string MenuHeader => Header.Replace("_", "__", StringComparison.Ordinal);

    public string RootId { get; }

    /// <summary>ルートからの相対パス（空はルートそのもの）。</summary>
    public string RelativePath { get; }

    /// <summary>「ルート名＼相対パス」（ボタンの説明に出す）。</summary>
    public string FolderText { get; }

    /// <summary>押すと移す（ShellViewModel.MoveToCommand か ActionMoveToCommand。parameter はこの項目）。</summary>
    public ICommand Command { get; }

    public bool IsHere { get; }

    public bool IsPlaceholder { get; }

    public bool IsEnabled => !IsPlaceholder;

    /// <summary>メニューの中身（「ここに入れる」と中のフォルダー）。</summary>
    public ObservableCollection<MoveDestination> Children { get; } = [];

    private MoveDestination Here() =>
        new("ここに入れる", RootId, RelativePath, FolderText, Command, null, true, false);

    /// <summary>中のフォルダーを裏で読んで、メニューに足す（一度だけ）。隠し・システム・リンクのフォルダーは出さない。</summary>
    public Task EnsureLoadedAsync() => _loading ??= LoadAsync();

    private async Task LoadAsync()
    {
        if (IsHere || IsPlaceholder)
            return;
        var full = _fullPathOf?.Invoke(RelativePath);
        var names = full is null ? [] : await Task.Run(() => ListFolders(full));
        Children.Clear();
        Children.Add(Here());
        foreach (var name in names)
        {
            var relative = RelativePath.Length == 0 ? name : RelativePath + "\\" + name;
            Children.Add(new MoveDestination(name, RootId, relative, FolderText + "\\" + name, Command, _fullPathOf, false, false));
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

// 受信箱の「入れる先」（v0.79.0。2026-11-06 ユーザー決定）: 移動先プリセット・移動の計画・タグの規則・整理の画面をやめ、
// メディアに登録したフォルダー（とその中のフォルダー）を選ぶと、確認なしですぐ移す。番号のキーは付けない。
// 移し方は前と同じ（上書きしない・別ドライブはコピーして SHA-256 で照合してから元を消す・ジャーナルに残す。§5.11）。
public sealed partial class ShellViewModel
{
    /// <summary>入れる先（選んでいる作品を移す）。メディアの並び → 対象フォルダーの並び。同じフォルダーは 1 つだけ。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDestinations), nameof(HasNoDestinations))]
    public partial IReadOnlyList<MoveDestination> Destinations { get; private set; } = [];

    /// <summary>ビューア・プレイヤーの右クリックの入れる先（見ている作品を移す）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> ActionDestinations { get; private set; } = [];

    public bool HasDestinations => Destinations.Count > 0;

    public bool HasNoDestinations => Destinations.Count == 0;

    /// <summary>メディア・ルート・フォルダー設定が変わったら作り直す（中のフォルダーは開いたときに読み直す）。</summary>
    private void BuildDestinations()
    {
        Destinations = MakeDestinations(MoveToCommand);
        ActionDestinations = MakeDestinations(ActionMoveToCommand);
    }

    private List<MoveDestination> MakeDestinations(ICommand command)
    {
        var list = new List<MoveDestination>();
        var seen = new HashSet<(string, string)>();
        foreach (var media in _media.Where(m => !m.Hidden).OrderBy(m => m.SortOrder))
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

    /// <summary>メニューを開いたとき（ShellView のコードから）: 中のフォルダーを読む。</summary>
    public static void LoadDestination(object? item)
    {
        if (item is MoveDestination destination)
            _ = destination.EnsureLoadedAsync();
    }

    /// <summary>
    /// 入れる先のメニューの 1 段を開いたとき: 中の階層の行にも同じ書式（「ここに入れる」だけ押せる）を渡し、中のフォルダーを読む。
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
    /// 入れる先へすぐ移す（受信箱の帯のボタン・右クリックの「入れる先」）。対象は選んでいる作品（複数選択ならすべて）。
    /// 保管フォルダーの作品とゲームは移さない。移せた作品は一覧から外れ、同じ位置の次の作品が選ばれる。
    /// </summary>
    [RelayCommand]
    private Task MoveToAsync(MoveDestination? destination) =>
        destination is null || destination.IsPlaceholder ? Task.CompletedTask : MoveTargetsAsync(TargetsOf(null), destination);

    /// <summary>ビューア・プレイヤーの右クリックの「入れる先」。ファイルを動かすので、先にビューア・プレイヤーを閉じる。</summary>
    [RelayCommand]
    private async Task ActionMoveToAsync(MoveDestination? destination)
    {
        if (destination is null || destination.IsPlaceholder || ActionWork is not { } row)
            return;
        FocusViewedWork(row);
        CloseViewed();
        await MoveTargetsAsync([row], destination);
    }

    private async Task MoveTargetsAsync(IReadOnlyList<WorkRow> targets, MoveDestination destination)
    {
        if (targets.Count == 0 || IsExecuting)
            return;
        var blocked = await Task.Run(() => targets.Select(t => _library.MoveBlockReason(t.Work)).ToList());
        var allowed = targets.Where((_, i) => blocked[i] is null).Select(t => t.Work).ToList();
        if (allowed.Count == 0)
        {
            StatusText = blocked.First(b => b is not null)!;
            return;
        }
        var next = FirstIndexOf(allowed.Select(w => w.Id).ToHashSet());
        await RunMovesAsync(allowed, destination, next, targets.Count - allowed.Count);
    }
}
