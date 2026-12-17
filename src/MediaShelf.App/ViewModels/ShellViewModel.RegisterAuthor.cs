using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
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
    /// 集めるの作者の登録（名前の候補・R-18 か → 登録した名前。キャンセルなら null）。集めるの画面があるメインの窓で ShellView が入れる。
    /// </summary>
    public Func<string, bool, Task<string?>>? AuthorRegistrar { get; set; }

    /// <summary>作品のフォルダー（親フォルダー）ごとに、このセッションで登録した作者の名前（作者のフォルダーの名前が作品のフォルダーと違うとき）。</summary>
    private readonly Dictionary<string, string> _registeredAuthors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>新着の整理の一覧で選んだ作品の作者のフォルダー（右クリックの「入れる先」の先頭）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> AuthorDestinations { get; private set; } = [];

    /// <summary>ビューアで見ている作品の作者のフォルダー（仕分けの帯・右クリックの「入れる先」の先頭）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionAuthorDestinations))]
    public partial IReadOnlyList<MoveDestination> ActionAuthorDestinations { get; private set; } = [];

    public bool HasActionAuthorDestinations => ActionAuthorDestinations.Count > 0;

    /// <summary>作者を登録する（row がなければ、ビューアの相手か選んだ作品）。</summary>
    [RelayCommand]
    private async Task RegisterAuthorAsync(WorkRow? row)
    {
        row ??= IsViewerOpen || IsVideoOpen ? ActionSingle : SelectedWork;
        if (row is null || IsLoose(row.Work))
            return;
        var guess = AuthorNameOf(row) ?? "";
        string? name;
        if (AuthorRegistrar is { } register && ArtistsAvailable && !IsDetachedWindow)
            name = await register(guess, row.EffectiveAgeRating >= AgeRating.R18);
        else
            name = _dialogs.PromptText("作者を登録", "作者の名前（メディアのフォルダーに「作者^名前」のフォルダーを作ります）", guess, "登録",
                [], text => string.IsNullOrWhiteSpace(text) ? "名前を入れてください" : null);
        if (string.IsNullOrWhiteSpace(name))
            return;
        name = name.Trim();
        if (Path.GetDirectoryName(row.Work.SourcePath) is { Length: > 0 } parent)
            _registeredAuthors[row.Work.RootId + "|" + parent] = name;
        var made = await Task.Run(() => CreateAuthorFolders(row, name));
        RefreshAuthorDestinations();
        StatusText = made.Count > 0
            ? $"「{name}」を作者に登録し、{string.Join("・", made)} を作りました。入れる先の候補の先頭に出ます"
            : $"「{name}」を作者に登録しました（作者のフォルダーを作るメディアのフォルダーが見つかりません）";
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
    private List<(string RootId, string RelativePath, string FullPath, string MediaName)> AuthorMediaFolders(WorkRow row)
    {
        var shown = _media.Where(m => !m.Hidden).OrderBy(m => m.SortOrder).ToList();
        var containing = _matchers.Where(m => !m.Media.Hidden && m.Contains(row.Work)).Select(m => m.Media.Id).ToHashSet(StringComparer.Ordinal);
        var medias = shown.Where(m => containing.Contains(m.Id)).ToList();
        if (medias.Count == 0)
            medias = shown.Where(m => m.OpenAs == row.Work.Kind).ToList();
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

    /// <summary>裏で: 作品のメディアの対象フォルダーに「作者^名前」を作る（あれば何もしない）。作ったフォルダーの「メディア › 名前」を返す。</summary>
    private List<string> CreateAuthorFolders(WorkRow row, string name)
    {
        var made = new List<string>();
        var folderName = AuthorFolderName(name);
        // 作品の入っているフォルダーと同じ対象フォルダーがあればそこだけ（マンガの @tmp の作品はマンガのフォルダー）。なければ最初の 1 つ
        var folders = AuthorMediaFolders(row);
        var target = folders.Where(f => row.Work.RootId == f.RootId
                && (f.RelativePath.Length == 0 || row.Work.SourcePath.StartsWith(f.RelativePath + "\\", StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(f => f.RelativePath.Length).FirstOrDefault(); // いちばん近い（深い）対象フォルダー
        if (target.FullPath is null && folders.Count > 0)
            target = folders[0];
        if (target.FullPath is null)
            return made;
        var path = Path.Combine(target.FullPath, folderName);
        try
        {
            using var own = _library.OwnChanges.Begin();
            if (!Directory.Exists(path))
                Directory.CreateDirectory(path);
            made.Add($"{target.MediaName} › {folderName}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 作れなくても、集めるの登録は済んでいる
        }
        return made;
    }

    /// <summary>作品の作者のフォルダー（作品のメディアの対象フォルダーのすぐ下の「作者^名前」で、あるもの）。</summary>
    private List<MoveDestination> AuthorDestinationsFor(WorkRow? row, System.Windows.Input.ICommand command)
    {
        if (row is null || !IsInboxPage || IsLoose(row.Work) || AuthorNameOf(row) is not { } name)
            return [];
        var folderName = AuthorFolderName(name);
        var list = new List<MoveDestination>();
        foreach (var folder in AuthorMediaFolders(row))
        {
            if (!Directory.Exists(Path.Combine(folder.FullPath, folderName)))
                continue;
            var relative = folder.RelativePath.Length == 0 ? folderName : folder.RelativePath + "\\" + folderName;
            var rootName = _roots.FirstOrDefault(r => r.Root.Id == folder.RootId)?.Root.DisplayName ?? "";
            list.Add(MoveDestination.Leaf(DestinationKind.Author, $"{folder.MediaName}: {folderName}", folder.RootId, relative,
                rootName + "\\" + relative, command));
        }
        return list;
    }

    /// <summary>新着の整理の右の欄に並べる入れる先の数。これより多いと、低い窓で選んだ作品の絵が見えなくなる。</summary>
    private const int PaneDestinationCount = 5;

    /// <summary>新着の整理の右の欄の入れる先: 作品の作者のフォルダー・最近使った先・メディアのフォルダーの順。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<MoveDestination> PaneDestinations { get; private set; } = [];

    /// <summary>入れる先の候補の先頭の作者のフォルダーを作り直す（選んだ作品・ビューアの作品が変わったとき）。</summary>
    private void RefreshAuthorDestinations()
    {
        AuthorDestinations = AuthorDestinationsFor(IsInboxPage ? SelectedWork : null, MoveToCommand);
        ActionAuthorDestinations = AuthorDestinationsFor(IsInboxPage ? ActionSingle : null, ActionMoveToCommand);
        DestinationMenu = [.. AuthorDestinations, .. RecentDestinations, .. DestinationGroups];
        PaneDestinations = [.. AuthorDestinations.Concat(RecentDestinations).Concat(Destinations)
            .DistinctBy(d => (d.RootId, d.RelativePath.ToUpperInvariant())).Take(PaneDestinationCount)];
        ActionDestinationMenu = [.. ActionAuthorDestinations, .. ActionRecentDestinations, .. ActionDestinationGroups];
    }
}
