using System.IO;
using System.Windows.Input;
using MediaShelf.App.AiTagging;
using MediaShelf.App.Services;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.ViewModels;

// 保存したページの作者とタグ（2026-12-30 ユーザー希望「rule34videoから動画をDLするときにタグや作者も一緒に入れて、移行先の候補に表示する」）:
// 1. 保存したファイルがライブラリに入ったら、ページにあった作者・タグ・投稿した日を作品に付ける。
// 2. 入れる先の候補に、作品のタグと同じ名前のフォルダーを出す（作者のフォルダーは ShellViewModel.RegisterAuthor）。
// 3. 「新しいフォルダーを作って入れる…」の窓に、作者とタグを名前の候補として出す。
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
    private void ApplyPageInfo(IReadOnlyList<(RootStatus Root, IReadOnlyCollection<string> Folders)> scopes)
    {
        if (_dataDirectory is null || !CollectTakeover.IsOwned(_dataDirectory))
            return;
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
            var saved = new Store(Path.Combine(_dataDirectory, CollectImport.FileName)).GetSavedPageInfo(p => PlaceOf(p) is not null);
            if (saved.Count > 0)
                _library.ApplyPageInfo(saved.Select(s => (Place: PlaceOf(s.Path)!.Value, s.Info)).Select(s => (s.Place.RootId, s.Place.RelativePath, s.Info)), PageTagName);
        }
        catch (Exception ex) when (ex is SqliteException or IOException)
        {
            CrashLog.Write($"保存したページのタグを付けられなかった（次の走査で付ける）: {ex.Message}");
        }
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
            .. row.Work.Tags.SelectMany(tag => FolderKeys(WithoutAxis(tag)).SelectMany(key => folders.Result[key]).Select(f => (Tag: tag, Folder: f)))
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
        [.. new[] { AuthorNameOf(row) }.OfType<string>().Concat(row.Work.Facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value)).Distinct(StringComparer.OrdinalIgnoreCase)];
}
