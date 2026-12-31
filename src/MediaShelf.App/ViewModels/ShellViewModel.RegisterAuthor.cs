using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

// ---- 新着の整理から作者を登録する（2026-11-24 ユーザー希望「作品の整理でビュワーからも右クリックからも作者を登録できるようにもしてほしい。
// その時に、自動で X は探して埋めてほしい。そして入れる先の候補に対応するメディア種別の作者のフォルダを出してほしい」。
// 同日の回答: 集めるの作者に登録し、フォルダーも作る。X はアプリ内の X（ログイン済みのブラウザ）で名前をユーザー検索し、いちばん上のアカウントを入れる）----
// 1. 名前の候補は作品の作者（@tmp の下のフォルダー・「作者^名前」・名前から読んだ作者。新着の整理の「作者別」と同じ）。
// 2. 集めるの「作者を追加」の窓を、X のアカウントを入れた状態で出す（集めるの画面の AuthorRegistrar。違えば直せる）。
//    集めるを使っていない・タブを分けた窓では、名前だけを聞く。
// 3. 作品の入っているメディア（なければ同じ種類のメディア）の対象フォルダーに「作者^名前」のフォルダーを作る。
// 4. 入れる先の候補（右クリック・ビューアの帯）の先頭に、その作品のメディアにある作者のフォルダーを出す（DestinationKind.Author）。
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 集めるの作者の登録（名前の候補・R-18 か・作品のファイル → 登録した名前。キャンセルなら null）。集めるの画面があるメインの窓で ShellView が入れる。
    /// </summary>
    public Func<string, bool, IReadOnlyList<string>, Task<string?>>? AuthorRegistrar { get; set; }

    /// <summary>作者の登録（と、選んだ作品の移動）が済んだ。集めるが、その作者の保存済みの作品を作者のフォルダーへ移し始める。</summary>
    public Action? AuthorRegistered { get; set; }

    /// <summary>作品のフォルダー（親フォルダー）ごとに、このセッションで登録した作者の名前（作者のフォルダーの名前が作品のフォルダーと違うとき）。</summary>
    private readonly Dictionary<string, string> _registeredAuthors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>新着の整理の一覧で選んだ作品の作者のフォルダーと、タグと同じ名前のフォルダー（右クリックの「入れる先」の先頭）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> AuthorDestinations { get; private set; } = [];

    /// <summary>ビューアで見ている作品の作者のフォルダーと、タグと同じ名前のフォルダー（仕分けの帯・右クリックの「入れる先」の先頭）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionAuthorDestinations))]
    public partial IReadOnlyList<MoveDestination> ActionAuthorDestinations { get; private set; } = [];

    public bool HasActionAuthorDestinations => ActionAuthorDestinations.Count > 0;

    /// <summary>作者を登録する（row がなければ、ビューアの相手か選んだ作品）。</summary>
    [RelayCommand]
    private async Task RegisterAuthorAsync(WorkRow? row)
    {
        row ??= IsViewerOpen || IsVideoOpen ? ActionSingle : SelectedWork;
        if (row is null || await RegisterAuthorOfAsync(row) is not { } author)
            return;
        StatusText = author.Folder is { } folder
            ? $"「{author.Name}」を作者に登録し、{folder.Header} を作りました。入れる先の候補の先頭に出ます"
            : $"「{author.Name}」を作者に登録しました（作者のフォルダーを作るメディアのフォルダーが見つかりません）";
        AuthorRegistered?.Invoke();
    }

    /// <summary>右の欄のボタンに出す文。押すと、選んだ作品の作者を登録して、作者のフォルダーへ入れる。</summary>
    public string RegisterAndMoveText => IsInboxPage && SelectedWork is { } row && AuthorNameOf(row) is { } name
        ? $"「{(name.Length > 16 ? name.Cut(16) + "…" : name)}」を登録して入れる…" : "作者を登録して入れる…";

    /// <summary>
    /// 新着の整理: 作者を登録し、そのまま作者のフォルダーへ作品を移す。もう登録してある作者なら、窓を出さずに移す。
    /// 複数選んでいるときは、押した作品と同じ作者の作品だけを移す。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RegisterAuthorAndMoveAsync(WorkRow? row)
    {
        var viewed = IsMediaListVisible && !IsGalleryActive;
        row ??= viewed ? ActionSingle : SelectedWork;
        if (row is null || !IsInboxPage || !IsNewPress("move", SortPressGap))
            return;
        var before = AuthorNameOf(row);
        var chosen = viewed ? ActionTargets : TargetsOf(null);
        var targets = chosen.Contains(row) ? chosen.Where(t => t == row || (before is not null && AuthorNameOf(t) == before)).ToList() : [row];
        if (await RegisterAuthorOfAsync(row) is not { } author)
            return;
        try
        {
            if (author.Folder is not { } folder)
            {
                StatusText = $"「{author.Name}」を作者に登録しました。作者のフォルダーを作れるメディアのフォルダーがないので、作品は移していません";
                return;
            }
            await (IsMediaListVisible ? MoveViewedTargetsAsync(targets, folder) : MoveTargetsAsync(targets, folder));
        }
        finally
        {
            AuthorRegistered?.Invoke();
        }
    }

    /// <summary>作者を登録し、作品のメディアに作者のフォルダーを作る。やめたときは null、フォルダーを作れなければ Folder が null。</summary>
    private async Task<(string Name, MoveDestination? Folder)?> RegisterAuthorOfAsync(WorkRow row)
    {
        if (IsLoose(row.Work))
            return null;
        var guess = AuthorNameOf(row) ?? "";
        string? name;
        if (AuthorRegistrar is { } register && ArtistsAvailable && !IsDetachedWindow)
        {
            var roots = _roots;
            var files = await Task.Run(() => _library.SomeFilesOf(row.Work, roots));
            name = await register(guess, row.EffectiveAgeRating >= AgeRating.R18, files);
        }
        else
            name = _dialogs.PromptText("作者を登録", "作者の名前（メディアのフォルダーに「作者^名前」のフォルダーを作ります）", guess, "登録",
                [], text => string.IsNullOrWhiteSpace(text) ? "名前を入れてください" : null);
        if (string.IsNullOrWhiteSpace(name))
            return null;
        name = name.Trim();
        if (Path.GetDirectoryName(row.Work.SourcePath) is { Length: > 0 } parent)
            _registeredAuthors[row.Work.RootId + "|" + parent] = name;
        MoveDestination? made = null;
        if (AuthorFolderTarget(row.Work) is { } target)
        {
            var path = Path.Combine(target.FullPath, AuthorFolderName(name));
            if (await Task.Run(() => MakeFolder(path)))
            {
                _authorFolders.Add(path);
                _foldersByName = null;
                made = AuthorDestination(target, AuthorFolderName(name), MoveToCommand);
            }
        }
        RefreshAuthorDestinations();
        return (name, made);
    }

    /// <summary>作品の作者の名前の候補（新着の整理の「作者別」と同じ。分からなければ null）。</summary>
    private string? AuthorNameOf(WorkRow row)
    {
        if (Path.GetDirectoryName(row.Work.SourcePath) is { Length: > 0 } parent && _registeredAuthors.TryGetValue(row.Work.RootId + "|" + parent, out var registered))
            return registered;
        var name = InboxAuthorOf(row);
        return name is "作者なし" || name == AutoGrouping.NoAuthorFolderLabel ? null : name;
    }

    /// <summary>作者のフォルダー「作者^名前」の名前（集めるの保存と同じ。使えない文字は置き換える）。</summary>
    private static string AuthorFolderName(string name) => MediaShelf.Collecting.CreatorFolders.Prefix + MediaShelf.Collecting.CreatorFolders.Name(name);

    /// <summary>
    /// 作品のメディアの対象フォルダー（ルートと相対パス・フルパス）。作品の入っているメディア、なければ作品と同じ種類のメディア。
    /// 新着の整理のフォルダーは除く。つながっていないルートも除く。
    /// </summary>
    private List<(string RootId, string RelativePath, string FullPath, string MediaName)> AuthorMediaFolders(WorkSummary work)
    {
        var shown = _media.Where(m => !m.Hidden).OrderBy(m => m.SortOrder).ToList();
        var containing = _matchers.Where(m => !m.Media.Hidden && m.Contains(work)).Select(m => m.Media.Id).ToHashSet(StringComparer.Ordinal);
        var medias = shown.Where(m => containing.Contains(m.Id)).ToList();
        if (medias.Count == 0)
            medias = shown.Where(m => m.OpenAs == work.Kind).ToList();
        var list = new List<(string, string, string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var media in medias)
        {
            foreach (var folder in media.Folders)
            {
                if (_roots.FirstOrDefault(r => r.Root.Id == folder.RootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
                    continue;
                if (_policies.Resolve(folder.RootId, folder.RelativePath).Handling == FolderHandling.Inbox)
                    continue;
                var full = folder.RelativePath.Length == 0 ? rootPath : Path.Combine(rootPath, folder.RelativePath);
                if (seen.Add(full))
                    list.Add((folder.RootId, folder.RelativePath, full, media.Name));
            }
        }
        return list;
    }

    /// <summary>作者のフォルダーを作る（作品をしまう）対象フォルダー（なければ null）。</summary>
    private (string RootId, string RelativePath, string FullPath, string MediaName)? AuthorFolderTarget(WorkSummary work)
    {
        // 作品の入っているフォルダーと同じ対象フォルダーがあればそこだけ（マンガの @tmp の作品はマンガのフォルダー）。なければ最初の 1 つ
        var folders = AuthorMediaFolders(work);
        var target = folders.Where(f => work.RootId == f.RootId
                && (f.RelativePath.Length == 0 || work.SourcePath.StartsWith(f.RelativePath + "\\", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(f => f.RelativePath.Length).FirstOrDefault(); // いちばん近い（深い）対象フォルダー
        return target.FullPath is not null ? target : folders.Count > 0 ? folders[0] : null;
    }

    /// <summary>裏で: フォルダーを作る（あれば何もしない）。作れなければ false（集めるの登録は済んでいる）。</summary>
    private bool MakeFolder(string path)
    {
        try
        {
            using var own = _library.OwnChanges.Begin();
            if (!Directory.Exists(path))
                Directory.CreateDirectory(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>あると分かっている作者のフォルダー（フルパス）。選ぶたびに裏で確かめ直す。</summary>
    private readonly HashSet<string> _authorFolders = new(StringComparer.OrdinalIgnoreCase);

    private int _authorFolderCheck;

    /// <summary>作品の作者のフォルダーの候補（作品のメディアの対象フォルダーのすぐ下の「作者^名前」。あるとは限らない）。</summary>
    private List<(string FullPath, MoveDestination Destination)> AuthorDestinationsFor(WorkRow? row, System.Windows.Input.ICommand command) =>
        row is null || !IsInboxPage ? [] : AuthorFoldersOf(row, command);

    private List<(string FullPath, MoveDestination Destination)> AuthorFoldersOf(WorkRow row, System.Windows.Input.ICommand command)
    {
        if (IsLoose(row.Work) || AuthorNamesOf(row) is not { Count: > 0 } names)
            return [];
        // ページに作者が何人も載っていれば、フォルダーのある人をみな出す
        return [.. names.Select(AuthorFolderName).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(n => AuthorMediaFolders(row.Work).Select(f => (Path.Combine(f.FullPath, n), AuthorDestination(f, n, command))))];
    }

    private MoveDestination AuthorDestination((string RootId, string RelativePath, string FullPath, string MediaName) folder, string folderName,
        System.Windows.Input.ICommand command)
    {
        var relative = folder.RelativePath.Length == 0 ? folderName : folder.RelativePath + "\\" + folderName;
        var rootName = _roots.FirstOrDefault(r => r.Root.Id == folder.RootId)?.Root.DisplayName ?? "";
        return MoveDestination.Leaf(DestinationKind.Author, $"{folder.MediaName}: {folderName}", folder.RootId, relative, rootName + "\\" + relative, command);
    }

    /// <summary>新着の整理の右の欄に並べる入れる先の数の上限。</summary>
    internal const int PaneDestinationLimit = 5;

    /// <summary>新着の整理の右の欄に並べる入れる先の数。窓が低いときは、選んだ作品の絵と下のボタンが隠れないように、画面が減らす。</summary>
    internal int PaneDestinationCount
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            ShowPaneDestinations();
        }
    } = PaneDestinationLimit;

    /// <summary>新着の整理の右の欄の入れる先: 作品の作者のフォルダー・タグと同じ名前のフォルダー・最近使った先・メディアのフォルダーの順。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> PaneDestinations { get; private set; } = [];

    /// <summary>入れる先の候補の先頭の作者のフォルダーを作り直す（選んだ作品・ビューアの作品が変わったとき）。</summary>
    private void RefreshAuthorDestinations()
    {
        OnPropertyChanged(nameof(RegisterAndMoveText));
        OnPropertyChanged(nameof(ShelfPlaceText));
        var check = ++_authorFolderCheck;
        var listed = AuthorDestinationsFor(IsInboxPage ? SelectedWork : null, MoveToCommand);
        var viewed = AuthorDestinationsFor(IsInboxPage ? ActionSingle : null, ActionMoveToCommand);
        ShowAuthorDestinations(listed, viewed); // まず、前に確かめたもので出す
        List<string> paths = [.. listed.Concat(viewed).Select(d => d.FullPath).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (paths.Count > 0)
            _ = CheckAsync();

        async Task CheckAsync()
        {
            // 眠っている HDD は回り出すまで返らないので、画面の外で確かめる
            var found = await _drives.QueryAsync(() => check == Volatile.Read(ref _authorFolderCheck) ? paths.Where(Directory.Exists).ToList() : null);
            if (found is null || check != _authorFolderCheck || found.Count == paths.Count(_authorFolders.Contains) && found.All(_authorFolders.Contains))
                return;
            _authorFolders.ExceptWith(paths);
            _authorFolders.UnionWith(found);
            ShowAuthorDestinations(listed, viewed);
        }
    }

    private void ShowAuthorDestinations(List<(string FullPath, MoveDestination Destination)> listed, List<(string FullPath, MoveDestination Destination)> viewed)
    {
        AuthorDestinations = WithTags(listed, IsInboxPage ? SelectedWork : null, MoveToCommand);
        ActionAuthorDestinations = WithTags(viewed, IsInboxPage ? ActionSingle : null, ActionMoveToCommand);
        DestinationMenu = [.. AuthorDestinations, .. RecentDestinations, .. DestinationGroups, .. NewFolderItems(NewFolderDestination)];
        ShowPaneDestinations();
        ActionDestinationMenu = [.. ActionAuthorDestinations, .. ActionRecentDestinations, .. ActionDestinationGroups, .. NewFolderItems(ActionNewFolderDestination)];

        // 作者のフォルダー（あるもの）→ タグと同じ名前のフォルダー
        List<MoveDestination> WithTags(List<(string FullPath, MoveDestination Destination)> authors, WorkRow? row, System.Windows.Input.ICommand command) =>
            [.. authors.Where(d => _authorFolders.Contains(d.FullPath)).Select(d => d.Destination).Concat(TagDestinationsFor(row, command))
                .DistinctBy(d => (d.RootId, d.RelativePath.ToUpperInvariant()))];
    }

    private void ShowPaneDestinations() => PaneDestinations = [.. AuthorDestinations.Concat(RecentDestinations).Concat(Destinations)
        .DistinctBy(d => (d.RootId, d.RelativePath.ToUpperInvariant())).Take(PaneDestinationCount)];
}
