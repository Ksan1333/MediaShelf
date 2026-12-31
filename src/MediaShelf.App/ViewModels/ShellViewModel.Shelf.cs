using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Scanning.Naming;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

// 新着の整理の「しまう」（2026-12-31 ユーザー希望「作者別に入れるとかもいらないかも。移動先の指定もしなくていいかも。ジャンルとか作者の情報は MediaShelf だけで持っておくように
// すれば、ワンクリックで移動できるので楽なはず」。ADR 0026）。場所は作品ごとに決め、作者のフォルダーは作らない。作者は作品に付けて残し、ファイルのメモにも書く（ShellViewModel.Memos）。
public sealed partial class ShellViewModel
{
    /// <summary>スマホから「しまう」を頼むときの、場所の代わりの印（web/js/desk.js の SHELF と同じ）。</summary>
    private const string PhoneShelf = "*shelf*";

    /// <summary>作者が分からない作品を入れる、サイトの名前のフォルダー（@tmp\hitomi.la など）。作者の名前ではない。</summary>
    private static readonly HashSet<string> SiteFolders = new(Sources.Downloadable.Select(FileNames.SiteFolderName).OfType<string>(), StringComparer.OrdinalIgnoreCase);

    /// <summary>「しまう」（一覧で選んだ作品）。</summary>
    public MoveDestination ShelfDestination => field ??= MoveDestination.Shelf(MoveToCommand);

    /// <summary>「しまう」（ビューア・プレイヤーで見ている作品）。</summary>
    public MoveDestination ActionShelfDestination => field ??= MoveDestination.Shelf(ActionMoveToCommand);

    /// <summary>選んだ作品をしまうメディアの名前（なければ空）。</summary>
    public string ShelfPlaceText => IsInboxPage && SelectedWork is { } row && ShelfPlaceOf(row.Work) is { } place ? $"→ {place.Header}" : "";

    /// <summary>作品をしまう所: 作品の入っているメディアの対象フォルダーのすぐ下（どのメディアのフォルダーの中でもなければ、同じ種類のメディアの初めのもの）。なければ null。</summary>
    internal MoveDestination? ShelfPlaceOf(WorkSummary work) =>
        AuthorFolderTarget(work) is not { } target ? null
        : MoveDestination.Leaf(DestinationKind.Found, target.MediaName, target.RootId, target.RelativePath,
            (_roots.FirstOrDefault(r => r.Root.Id == target.RootId)?.Root.DisplayName ?? "") + (target.RelativePath.Length == 0 ? "" : "\\" + target.RelativePath), MoveToCommand);

    /// <summary>「2 階層目のフォルダーで 1 作品」のように、フォルダーの階層で作品を決めている所か（すぐ下に置くと、作品の分かれ方が変わる）。</summary>
    private bool KeepsWorksByFolder(MoveDestination place) =>
        _policies.Resolve(place.RootId, place.RelativePath).Grouping is { Depth: >= 2 } grouping && grouping.Has(GroupingRules.Folder);

    /// <summary>裏で: 保存した作品の、保存したページと投稿した人（作品の ID ごと。集めるで保存したものだけ）。</summary>
    private IReadOnlyDictionary<string, SavedOrigin> SavedOriginsOf(IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var found = new Dictionary<string, SavedOrigin>(StringComparer.Ordinal);
        if (works.Count == 0 || _dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return found;
        var files = works.ToDictionary(w => w.Id, w => _library.SomeFilesOf(w, roots));
        try
        {
            var origins = new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).OriginsOfFiles(files.Values.SelectMany(f => f));
            foreach (var (id, paths) in files)
                if (paths.Select(p => origins.GetValueOrDefault(p)).FirstOrDefault(o => o is not null) is { } origin)
                    found[id] = origin;
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            CrashLog.Write($"保存したページを読めなかった（メモには書かない）: {ex.Message}");
        }
        return found;
    }

    /// <summary>裏で: 新着の整理から出した作品に、作者を付けて残す（場所からは、もう読めない）。もう作者を付けてある作品はそのまま。</summary>
    /// <param name="registered">新着の整理で登録した作者（<see cref="_registeredAuthors"/> の控え）。</param>
    private void KeepAuthorsOf(IReadOnlyList<WorkSummary> works, IReadOnlyDictionary<string, SavedOrigin> origins, IReadOnlyDictionary<string, string> registered)
    {
        var authors = works.Where(w => w.IsInInbox && !w.Facts.Any(RegisteredAuthors.IsAttached))
            .Select(w => (w.Id, Names: AuthorsToKeep(w, origins.GetValueOrDefault(w.Id), registered))).Where(w => w.Names.Count > 0).ToDictionary(w => w.Id, w => w.Names);
        try
        {
            _library.KeepAuthors(authors);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            CrashLog.Write($"しまった作品に作者を付けられなかった: {ex.Message}");
        }
    }

    /// <summary>作者別に登録してある人なら、その名前。ほかは @tmp の下の作者のフォルダーの名前。</summary>
    private static IReadOnlyList<string> AuthorsToKeep(WorkSummary work, SavedOrigin? origin, IReadOnlyDictionary<string, string> registered) =>
        origin is { Authors.Count: > 0 } ? origin.Authors
        : Path.GetDirectoryName(work.SourcePath) is { Length: > 0 } parent && registered.TryGetValue(work.RootId + "|" + parent, out var chosen) ? [chosen]
        : InboxAuthorFolders.PlaceOf(work) is { Name: var name } && !SiteFolders.Contains(name) ? [name] : [];
}
