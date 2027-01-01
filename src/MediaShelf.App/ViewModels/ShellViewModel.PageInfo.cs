using System.IO;
using System.Windows.Input;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Services;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

// 保存したページの作者とタグ（2026-12-30 ユーザー希望「rule34videoから動画をDLするときにタグや作者も一緒に入れて、移行先の候補に表示する」）:
// 1. 保存したファイルがライブラリに入ったら、ページにあった作者・タグ・投稿した日を作品に付ける。
// 2. 入れる先の候補に、作品のタグと同じ名前のフォルダーを出す（作者のフォルダーは ShellViewModel.RegisterAuthor）。
// 3. 「新しいフォルダーを作って入れる…」の窓に、作者とタグを名前の候補として出す。
// 4. 前に hitomi.la から保存した作品は、保存した番号で記録を読んで、裏で少しずつ付ける。題名が番号のままの作品は、ファイルの名前も直す。
public sealed partial class ShellViewModel
{
    /// <summary>右クリックの「入れる先」に出す、タグと同じ名前のフォルダーの数。</summary>
    private const int TagDestinationLimit = 2;

    /// <summary>新しいフォルダーの名前の候補の数。</summary>
    private const int FolderIdeaLimit = 12;

    /// <summary>サイトのタグの名前（英語）を、AI のタグと同じ日本語の名前にそろえる（表にないものは英語のまま）。</summary>
    private static readonly Lazy<AiTagNames> PageTagNames = new(() => AiTagNames.Create(null));

    internal static string PageTagName(string tag)
    {
        if (!tag.StartsWith(HitomiWords.Character, StringComparison.Ordinal))
            return tag.Contains(':') ? tag : PageTagNames.Value.Translate(tag.Trim().Replace(' ', '_'));
        var name = tag[HitomiWords.Character.Length..];
        return PageTagNames.Value.Translate(name.Replace(' ', '_')) is var known && known.Contains('(') ? known : tag; // 表のキャラクターは「名前 (作品)」。ほかの意味の同じ綴りには直さない
    }

    /// <summary>裏で: 走査したフォルダーに入った保存したファイルへ、ページの作者・タグ・投稿した日を付ける。集めるを使っていなければ何もしない。</summary>
    private IReadOnlyCollection<string> ApplyPageInfo(IReadOnlyList<(RootStatus Root, IReadOnlyCollection<string> Folders)> scopes, IReadOnlyList<(string Path, PageInfo Info)>? read = null)
    {
        if (_dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return [];
        var places = scopes.Where(s => s.Root.CurrentPath is not null)
            .Select(s => (s.Root.Root.Id, Root: Path.GetFullPath(s.Root.CurrentPath!).TrimEnd('\\'), s.Folders)).ToList();
        (string RootId, string RelativePath)? PlaceOf(string path)
        {
            foreach (var (id, root, folders) in places)
            {
                if (path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase) && path[(root.Length + 1)..] is var relative
                    && folders.Any(f => MediaShelf.Data.CatalogStore.IsUnder(relative, f)))
                    return (id, relative);
            }
            return null;
        }
        try
        {
            var saved = read?.Where(r => PlaceOf(r.Path) is not null).ToList() ?? new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).GetSavedPageInfo(p => PlaceOf(p) is not null);
            if (saved.Count > 0)
                return _library.ApplyPageInfo(saved.Select(s => (Place: PlaceOf(s.Path)!.Value, s.Info)).Select(s => (s.Place.RootId, s.Place.RelativePath, s.Info)), PageTagName);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            CrashLog.Write($"保存したページのタグを付けられなかった（次の走査で付ける）: {ex.Message}");
        }
        return [];
    }

    // ---- 前に hitomi.la から保存した作品 ----

    /// <summary>この数だけ読むたびに、作品に付ける。</summary>
    private const int SavedInfoBatch = 40;

    /// <summary>読み終えるまで（テスト用）。</summary>
    internal Task<int> SavedInfoRead { get; private set; } = Task.FromResult(0);

    /// <summary>前に hitomi.la から保存した作品の、原作・キャラクター・ジャンルと投稿した日を、裏で読んで付ける。断られたら、次に開いたときに続ける。</summary>
    internal void StartSavedInfo(HitomiReader? reader = null, TimeSpan? delay = null)
    {
        if (!IsDetachedWindow && _dataDirectory is not null && CollectTakeover.IsOwned(_dataDirectory))
            SavedInfoRead = ReadSavedInfoAsync(new Store(Path.Combine(_dataDirectory, CollectImport.FileName)), reader, delay ?? TimeSpan.FromSeconds(90));
    }

    private async Task<int> ReadSavedInfoAsync(Store store, HitomiReader? reader, TimeSpan delay)
    {
        var (read, gone, count) = (new List<(string Path, PageInfo Info)>(), new List<string>(), 0);
        try
        {
            await Task.Delay(delay);
            reader ??= new HitomiReader();
            await NameSavedWorksAsync(store, reader);
            var find = SavedWorkFinder();
            var roots = _roots;
            var left = await Task.Run(() => store.GetSavedWithoutPageInfo(Sources.Hitomi)
                .Select(s => File.Exists(s.Path) ? (s.Id, s.Path, Moved: null) : (s.Id, Path: find(s.Path) is { } work ? _library.FullPathOf(work, roots) : null, Moved: find(s.Path)))
                .Where(s => s.Path is not null).ToList());
            foreach (var (id, path, moved) in left)
            {
                if (!int.TryParse(id, out var number))
                    continue;
                if (await reader.GalleryAsync(number, CancellationToken.None) is not { } gallery)
                {
                    gone.Add(id);
                    continue;
                }
                var info = PageInfo.Of(gallery);
                await Task.Run(() =>
                {
                    store.RecordPageInfo(Sources.Hitomi, id, info);
                    // ほかの作品は読めるので、サイトの側で消えた作品と分かる。もう聞かない
                    foreach (var missing in gone)
                        store.RecordPageInfo(Sources.Hitomi, missing, new([], []));
                });
                gone.Clear();
                if (moved is not null && await Task.Run(() => MediaLength.PagesOf(path!)) != gallery.Pages.Count)
                    continue; // 名前が同じだけの、別の本かもしれない
                read.Add((path!, moved is null || moved.Facts.Any(f => f.Field == "author") ? info : info with { Authors = AuthorsOf(store, gallery) }));
                count++;
                if (read.Count >= SavedInfoBatch)
                    await ApplySavedInfoAsync(read);
            }
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or SqliteException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write($"保存した作品の情報を {count} 件まで読んだ（続きは次に開いたとき）: {ex.Message}");
        }
        await ApplySavedInfoAsync(read);
        return count;
    }

    /// <summary>移したあとの作者は、フォルダーの名前からは分からないので、記録の作家かサークルにする（日本語の名前が分かっていれば、それ）。</summary>
    private static IReadOnlyList<string> AuthorsOf(Store store, HitomiGallery gallery) =>
        CreatorFolders.LocalName(store, Sources.Hitomi, [.. (gallery.Accounts ?? []).Select(a => new AccountRef(Sources.Hitomi, a, ""))], gallery.Author) is { Length: > 0 } name ? [name] : [];

    /// <summary>保存したあとで別のフォルダーへ移した本を、ファイルの名前で探す関数（同じ名前のものが 2 つ以上あれば null）。</summary>
    private Func<string, WorkSummary?> SavedWorkFinder()
    {
        var works = _allWorks;
        var byName = new Lazy<Dictionary<string, WorkSummary?>>(() =>
        {
            var names = new Dictionary<string, WorkSummary?>(StringComparer.OrdinalIgnoreCase);
            foreach (var work in works.Where(w => w is { Kind: MediaKind.Manga, Unit: WorkUnit.File, Availability: Availability.Online }))
                names[Path.GetFileName(work.SourcePath)] = names.ContainsKey(Path.GetFileName(work.SourcePath)) ? null : work;
            return names;
        });
        return path => byName.Value.GetValueOrDefault(Path.GetFileName(path));
    }

    /// <summary>題名が出る前に保存が始まり、番号の名前になった本（「123.zip」）を、hitomi.la の題名に直す。ライブラリにないものは、保存の記録だけを直す。</summary>
    private async Task NameSavedWorksAsync(Store store, HitomiReader reader)
    {
        var (find, roots, renamed) = (SavedWorkFinder(), _roots, new List<string>());
        foreach (var (id, path, known) in await Task.Run(() => store.GetSavedByNumber(Sources.Hitomi)))
        {
            var asked = "hitomi_title_asked_" + id;
            if (known is null && (!int.TryParse(id, out _) || await Task.Run(() => store.GetSetting(asked)) is not null))
                continue;
            var title = known ?? (await reader.GalleryAsync(int.Parse(id, System.Globalization.CultureInfo.InvariantCulture), CancellationToken.None))?.Title;
            await Task.Run(() =>
            {
                if (FileNames.IsNameless(title, id))
                {
                    store.SetSetting(asked, "1"); // 消えた作品と、題名が本当に番号の作品。もう聞かない
                    return;
                }
                if (known is null)
                    store.NameSaved(Sources.Hitomi, id, title!);
                // 移した先は、名前だけで探す。短い番号は、別の本の名前（巻の番号など）かもしれないので触らない
                if (find(path) is not { } work || (id.Length < 6 && !string.Equals(_library.FullPathOf(work, roots), path, StringComparison.OrdinalIgnoreCase)))
                    return;
                if (Enumerable.Range(1, 9).Select(n => _library.PlanRename(work, roots, FileNames.Sanitize(title) + (n > 1 ? $" ({n})" : ""))).FirstOrDefault(p => p.IsValid) is not { } plan)
                    return;
                if (_library.Rename(work, plan) is { } error)
                {
                    CrashLog.Write($"番号の名前で保存した本の名前を直せなかった: {error}");
                    return;
                }
                renamed.Add(work.Id);
                store.MoveAssetPath(Sources.Hitomi, id, path, Path.Combine(plan.RootPath, plan.ToSourcePath));
            });
        }
        if (renamed.Count == 0)
            return;
        await MergeWorksAsync(renamed);
        StatusText = $"題名が番号になっていた hitomi.la の本 {renamed.Count:N0} 冊の名前を直しました";
    }

    private async Task ApplySavedInfoAsync(List<(string Path, PageInfo Info)> read)
    {
        if (read.Count == 0)
            return;
        var (infos, scopes) = (read.ToList(), _roots.Select(r => (r, (IReadOnlyCollection<string>)[""])).ToList());
        read.Clear();
        if (await Task.Run(() => ApplyPageInfo(scopes, infos)) is { Count: > 0 } works)
            await RefreshWorksAsync(works, select: false);
    }

    // ---- 入れる先の候補：タグと同じ名前のフォルダー ----

    /// <summary>入れる先の中のフォルダーを、名前のキーから引く表（入れる先かフォルダーが変わるまで使い回す）。</summary>
    private Task<ILookup<string, (string RootId, string RelativePath, string FolderText, string PathText)>>? _foldersByName;

    /// <summary>フォルダーの表を読んで、候補を出し直すまで（画面の見本で待つ）。</summary>
    internal Task FolderNamesRead { get; private set; } = Task.CompletedTask;

    /// <summary>作品のタグと同じ名前のフォルダー。フォルダーの表をまだ読んでいなければ、裏で読んでから出し直す。</summary>
    private List<MoveDestination> TagDestinationsFor(WorkRow? row, ICommand command)
    {
        if (row is null || !IsInboxPage || row.Work.Tags.Count == 0 || !HasDestinations)
            return [];
        if (_foldersByName is not { IsCompletedSuccessfully: true } folders)
        {
            if (_foldersByName is null)
                FolderNamesRead = ReadFolderNamesAsync();
            return [];
        }
        return
        [
            .. row.Work.Tags.Where(tag => AuthorTags.NameOf(tag) is null).SelectMany(tag => FolderKeys(WithoutAxis(tag)).SelectMany(key => folders.Result[key]).Select(f => (Tag: tag, Folder: f)))
                .DistinctBy(f => (f.Folder.RootId, f.Folder.RelativePath.ToUpperInvariant()))
                .Where(f => AuthorFolders.Find(f.Folder.RelativePath) is null // 同じ名前の作者のフォルダーは、その作者の作品にだけ出す
                    && _policies.Resolve(f.Folder.RootId, f.Folder.RelativePath).Handling != FolderHandling.Inbox)
                .Take(TagDestinationLimit)
                .Select(f => MoveDestination.OfTag(f.Tag, f.Folder.PathText, f.Folder.RootId, f.Folder.RelativePath, f.Folder.FolderText, command)),
        ];
    }

    private async Task ReadFolderNamesAsync()
    {
        var index = DestinationIndex(); // 1 度だけ読む
        var reading = _foldersByName = Task.Run(async () => (await index)
            .SelectMany(f => FolderKeys(Path.GetFileName(f.Item2)).Select(k => (Key: k, Folder: (f.Item1, f.Item2, f.Item3, f.Item4))))
            .ToLookup(f => f.Key, f => f.Folder, StringComparer.Ordinal));
        try
        {
            await reading;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ReferenceEquals(reading, _foldersByName))
                _foldersByName = null;
            return;
        }
        if (ReferenceEquals(reading, _foldersByName))
            RefreshAuthorDestinations();
    }

    /// <summary>
    /// フォルダーの名前とタグを比べるキー。「作者^」「原作^」のような前の印・大文字小文字・空白と「_」「-」の違いは見ない。
    /// 「架空の子 (架空の作品)」は、全体・かっこの外・かっこの中のどれでも合う。短すぎる名前（英数字 2 文字・1 文字）は比べない。
    /// </summary>
    internal static IEnumerable<string> FolderKeys(string name)
    {
        var text = UnicodeForm.Nfkc(name[(name.LastIndexOf('^') + 1)..]);
        var open = text.IndexOf('(');
        IEnumerable<string> parts = open > 0 && text.IndexOf(')', open) is > 0 and var close ? [text, text[..open], text[(open + 1)..close]] : [text];
        return parts.Select(p => string.Concat(p.Where(c => !char.IsWhiteSpace(c) && c is not ('_' or '-' or '・' or '\''))).ToLowerInvariant())
            .Where(k => k.Length >= (k.All(char.IsAscii) ? 3 : 2)).Distinct();
    }

    /// <summary>「シリーズ:架空の作品」→「架空の作品」。</summary>
    private static string WithoutAxis(string tag) => tag[(tag.IndexOf(':') + 1)..];

    // ---- 新しいフォルダーの名前の候補 ----

    /// <summary>作者（「作者^名前」）と、自動で付けたタグ（サイトのタグ・シリーズ・原作）。フォルダーの名前に使えない文字は直す。</summary>
    private async Task<IReadOnlyList<string>> FolderIdeasAsync(WorkRow row)
    {
        var tags = await Task.Run(() => _library.AutoTagsOf(row.Work.Id));
        return
        [
            .. AuthorNamesOf(row).Select(AuthorFolderName)
                .Concat(tags.Where(t => TagNames.Axis(t) is null or "シリーズ" or "原作").Select(t => CreatorFolders.Name(WithoutAxis(t)))) // 「作者:」「フォルダー:」などは、名前にならない
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(FolderIdeaLimit),
        ];
    }

    /// <summary>作品の作者の名前: 新着の整理のフォルダーの名前（登録したなら、その名前）→ ページや名前から分かった作者。</summary>
    private List<string> AuthorNamesOf(WorkRow row) =>
        [.. new[] { AuthorNameOf(row) }.OfType<string>().Concat(AuthorTags.In(row.Work.Tags)).Concat(row.Work.Facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value)).Distinct(StringComparer.OrdinalIgnoreCase)];
}
