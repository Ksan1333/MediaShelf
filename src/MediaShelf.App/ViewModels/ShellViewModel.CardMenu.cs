using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.ViewModels;

/// <summary>アーティストの画面の詳しい欄の「メディア」のカード 1 枚（右クリックで CardMenu。2026-11-13 ユーザー指摘「タグ別とアーティスト別がまだ置き換わってない」「メディアの枠」）。</summary>
public sealed record AuthorMediaCard(string Key, string Name, ArtistMediaFolder Media);

/// <summary>タグ別の左の「すべて・AI タグ・自分で付けたタグ・フォルダータグ」のまとまり（右クリックで CardMenu）。</summary>
public sealed record TagGroupCard(string Group);

// フォルダー・作者・タグのカードの右クリック（2026-11-13 ユーザー希望「フォルダー、作者、タグでの右クリックメニューをメディア別と同じにしてほしい」）。
// メディア別のカード（GroupMenu）と同じく、開く・新しいタブで開く・お気に入り・タグを編集・AI・年齢区分・入れる先を、カードの中の作品にまとめて行う。
// そのあとに、それぞれだけの操作（エクスプローラーで開く・フォルダーの設定・作者の再走査・タグの名前の変更など）を置く（ShellView.xaml の CardMenu）。
//
// 相手の作品はメニューを開いたときに決め（PrepareCardMenu）、閉じたあと少し遅らせて忘れる（EndCardMenu）。
// メニューの項目は閉じてから実行されるので、閉じたときにすぐ忘れると相手がなくなる。
public sealed partial class ShellViewModel
{
    /// <summary>右クリックしたカード（FolderItem・AuthorItem・TagItem）。</summary>
    private object? _menuCard;

    /// <summary>右クリックしたカードの中の作品（メニューを開いている間だけ。TargetsOf が読む）。</summary>
    private IReadOnlyList<WorkRow>? _cardTargets;

    /// <summary>メニューの先頭の「「名前」の N 件をまとめて変更」。</summary>
    /// <remarks>メニューの見出しでは「_」が下線の印になって消えるので、「__」にする（20_anime など）。</remarks>
    public string CardSelectionText => _menuCard is null ? "" : $"「{CardTitle(_menuCard).Replace("_", "__", StringComparison.Ordinal)}」の {_cardTargets?.Count ?? 0:N0} 件をまとめて変更";

    /// <summary>それぞれだけの操作がある（タグのまとまりにはないので、その前の区切りも出さない）。</summary>
    public bool CardHasOwnActions => _menuCard is not TagGroupCard;

    public bool CardIsFolder => _menuCard is FolderItem;

    /// <summary>作者の再走査を出す（作者のカード・作者のメディアのカード）。</summary>
    public bool CardIsAuthor => _menuCard is AuthorItem or AuthorMediaCard;

    /// <summary>「新しいタブで開く」を出す（タグのまとまりは、タグ別の中で切り替えるだけなので出さない）。</summary>
    public bool CardCanOpenInNewTab => _menuCard is not TagGroupCard;

    public bool CardIsTag => _menuCard is TagItem;

    /// <summary>フォルダーの設定（扱い・既定の年齢区分など）を付けられるフォルダー（登録したフォルダーの中）。</summary>
    public bool CardHasFolderSettings => _menuCard is FolderItem { HasSettings: true };

    public bool CardHasTagAliases => _menuCard is TagItem { HasAliases: true };

    /// <summary>名前を変えられるフォルダー（登録したフォルダーそのものとドライブは除く。一覧のカードからだけ: MenuFolderIsSelected）。</summary>
    public bool CardCanRenameFolder => _menuCard is FolderItem folder && MenuFolderIsSelected && CanRenameFolder(folder);

    /// <summary>「フォルダーの設定」を出す（設定は選んだフォルダーに付けるので、一覧のカードからだけ: MenuFolderIsSelected）。</summary>
    public bool CardCanChangeFolderSettings => MenuFolderIsSelected;

    /// <summary>
    /// 右クリックしたフォルダーが一覧で選んだ項目（一覧のカード）。左のツリーのフォルダーから開いたメニュー（2026-11-22）では偽:
    /// フォルダーの設定は選んだ項目に付け、名前を変えたあとはツリーを読み直さないので、どちらも一覧のカードからだけにする。
    /// </summary>
    private bool MenuFolderIsSelected => _menuCard is FolderItem folder && ReferenceEquals(SelectedItem, folder);

    /// <summary>エクスプローラーで開ける（フォルダー・作者）。</summary>
    public bool CardCanReveal => _menuCard is FolderItem or AuthorItem or AuthorMediaCard;

    private static string CardTitle(object card) => card switch
    {
        FolderItem f => f.Title,
        AuthorItem a => a.Name,
        TagItem t => t.Name,
        AuthorMediaCard m => m.Media.Label, // 作者の画面の中なので、メディアの名前だけ（長いと見出しが切れる）
        TagGroupCard g => g.Group,
        _ => "",
    };

    /// <summary>作者のキーから作者のカード（アーティストの画面の一覧の右クリック）。</summary>
    public AuthorItem? AuthorItemFor(string key) => AuthorItems.FirstOrDefault(a => a.Key == key);

    /// <summary>
    /// 左のツリーの作者・タグの行のカード（右クリックで CardMenu を出す）。ほかの行は null。2026-11-22 ユーザー希望「フォルダ別でもAI分析できるようにしてほしい」:
    /// フォルダー画面のツリーのフォルダー・ドライブも、一覧のフォルダーのカードと同じメニュー（中の作品に AI でタグを付けるなど）。
    /// </summary>
    public object? CardForTreeNode(SideTreeNode node) => node.Kind switch
    {
        SideNodeKind.Folder or SideNodeKind.Drive when IsFolderMode && node.Key is { } path => DiskFolder(new DiskEntry(path, node.Header, IsFolder: true, 0, default)),
        SideNodeKind.Author when node.Key is { } key => AuthorItemFor(key),
        SideNodeKind.Tag when node.Key is { } name => BaseTagItems.FirstOrDefault(t => t.Name == name) ?? TagItems.FirstOrDefault(t => t.Name == name),
        SideNodeKind.Group when node.Key is { } group && (IsTagsPage || IsTagView) && TagGroups.Contains(group) => new TagGroupCard(group),
        _ => null,
    };

    /// <summary>カードのメニューを開いた: 相手の作品を決め、メニューの文字を作り直す。</summary>
    public void PrepareCardMenu(object? card)
    {
        _menuCard = card;
        _cardTargets = card is null ? null : WorksInCard(card).Select(RowFor).ToList();
        if (card is FolderItem folder && !ReferenceEquals(SelectedItem, folder) && Items.Contains(folder))
            SelectedItem = folder; // フォルダーの設定は選んだフォルダーに付ける（右クリックで選ぶのと同じ）
        foreach (var name in new[]
        {
            nameof(CardSelectionText), nameof(CardIsFolder), nameof(CardCanDeleteFolder), nameof(CardIsAuthor), nameof(CardIsTag), nameof(CardHasFolderSettings),
            nameof(CardHasTagAliases), nameof(CardCanReveal), nameof(CardCanOpenInNewTab), nameof(CardHasOwnActions), nameof(CardCanRenameFolder), nameof(CardCanChangeFolderSettings), nameof(FavoriteMenuText), nameof(EditTagsMenuText),
            nameof(TagWithAiMenuText), nameof(CanTagWithAiMenu), nameof(HasAiTagsInTargets),
        })
            OnPropertyChanged(name);
    }

    /// <summary>カードのメニューを閉じて、項目の実行も済んだ: 相手を忘れる（ほかの操作の相手にしない）。</summary>
    public void EndCardMenu(object? card)
    {
        if (!ReferenceEquals(_menuCard, card))
            return; // もう次のカードのメニューを開いている
        _menuCard = null;
        _cardTargets = null;
    }

    /// <summary>カードの中の作品（一覧に出す作品と同じく、見つからない作品も含めて DB の作品から探す）。</summary>
    private IEnumerable<WorkSummary> WorksInCard(object card)
    {
        switch (card)
        {
            case TagItem tag:
                var key = TagNames.Key(tag.Name);
                return _allWorks.Where(w => w.Tags.Any(t => TagNames.Key(t) == key));
            case AuthorItem author:
                return _allWorks.Where(w => AuthorFolders.Find(w.SourcePath) is { } folder && folder.Key == author.Key);
            case AuthorMediaCard media:
                return (AuthorIndex().GetValueOrDefault(media.Key) ?? []).Where(w => w.Label == media.Media.Label).Select(w => w.Work);
            case TagGroupCard group:
                var keys = BaseTagItems.Where(t => InTagGroup(t, group.Group)).Select(t => TagNames.Key(t.Name)).ToHashSet(StringComparer.Ordinal);
                return _allWorks.Where(w => w.Tags.Any(t => keys.Contains(TagNames.Key(t))));
            case FolderItem { Location.IsDisk: true } disk when IsFolderMode:
                // 2026-11-22: フォルダー画面のフォルダーは、その中（下も）にあるライブラリの作品すべて（中にある登録したフォルダーの作品も。
                // フォルダーそのものが作品ならそれも）。前は登録したフォルダーの中のフォルダーだけで、ドライブ・その上のフォルダーでは 0 件だった
                return WorksUnderDiskFolder(disk.Location.Path);
            case FolderItem { SettingLocation: { RootId: { } rootId, Path: var path } }:
                var prefix = path.Length == 0 ? "" : path.TrimEnd('\\') + "\\";
                return _allWorks.Where(w => w.RootId == rootId
                    && (prefix.Length == 0 || w.SourcePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
            default:
                return [];
        }
    }

    /// <summary>登録したフォルダーの中のフォルダー（中の作品も付け替える）か、PC のフォルダー（ドライブの一番上は除く）。</summary>
    private static bool CanRenameFolder(FolderItem folder) =>
        (folder.Location.IsDisk ? folder.LibraryLocation : folder.Location) is { RootId: not null } library
            ? library.Path.Length > 0
            : folder.Location.IsDisk && System.IO.Path.GetDirectoryName(folder.Location.Path) is { Length: > 0 };

    /// <summary>
    /// フォルダーの「名前の変更…」（2026-11-13 ユーザー希望「フォルダの名前を変えれるようにしたい」）。
    /// 登録したフォルダーの中なら、中の作品（タグ・お気に入りなど）とフォルダーの設定も新しい名前に付け替える。保管フォルダーは変えない。
    /// </summary>
    private async Task RenameFolderAsync(FolderItem folder)
    {
        if (!CanRenameFolder(folder))
            return;
        var library = folder.Location.IsDisk ? folder.LibraryLocation : folder.Location;
        var roots = _roots;
        var current = folder.Title;
        // 名前によらない確かめ（中の作品を DB から読む）は、名前の画面を出す前に 1 回だけ（2026-11-17。前は 1 文字打つたびに、
        // ライブラリ全体を読み直していて、そのたびに画面が止まっていた）
        var check = library is { RootId: { } checkRoot, Path: var checkPath }
            ? await Task.Run(() => _library.CheckFolderRename(checkRoot, checkPath, roots))
            : default;
        (string? Error, string? Target) Plan(string input) => library is { RootId: not null }
            ? check.FullPath is { } full ? LibraryService.PlanLooseRename(full, input) : (check.Error, null)
            : LibraryService.PlanLooseRename(folder.Location.Path, input);
        var name = _dialogs.PromptRename($"フォルダー「{current}」の名前を変更", current, null, input =>
        {
            if (input == current)
                return new RenamePreview("", []);
            var (error, target) = Plan(input);
            return new RenamePreview(error, target is null ? [] : [$"{current}  →  {System.IO.Path.GetFileName(target)}"]);
        });
        if (name is null || name == current)
            return;
        // 2026-11-22: ギャラリーと並べているとき、見ているファイルがこのフォルダーの中にあれば、ビューアを閉じてから変える（開いているファイルを放す）
        if (IsBesideViewer && (library is { RootId: not null } ? check.FullPath : folder.Location.Path) is { Length: > 0 } fullPath)
            CloseViewedInside(fullPath);
        var error = await Task.Run(() => library is { RootId: { } rootId, Path: var path }
            ? _library.RenameFolder(rootId, path, name, roots)
            : Plan(name) is { Target: { } target } ? _library.OwnChanges.Run(() => LibraryService.RenameLoose(folder.Location.Path, target)) : Plan(name).Error);
        StatusText = error ?? $"フォルダーの名前を「{name}」に変更しました";
        // 2026-11-17: 中の作品（ID はそのまま。パスが変わる）とフォルダーの設定だけを読み直す（前はライブラリ全体を読み直していた）
        if (library is { RootId: { } renamedRoot, Path: var renamedPath })
            await MergeAsync(new WorksChange { Select = w => w.RootId == renamedRoot && MediaShelf.Data.CatalogStore.IsUnder(w.SourcePath, renamedPath), Policies = true });
        ReloadFolder();
    }

    /// <summary>カードの「開く」。</summary>
    [RelayCommand]
    private async Task OpenCardAsync(object? card)
    {
        switch (card)
        {
            case FolderItem folder:
                await OpenItemAsync(folder);
                break;
            case AuthorItem author:
                OpenAuthor(author);
                break;
            case TagItem tag:
                ShowTagWorks(tag);
                break;
            case AuthorMediaCard media:
                OpenAuthorMedia(media.Key, media.Name, media.Media.Label);
                break;
            case TagGroupCard group:
                SelectTagGroup(group.Group);
                if (IsTagView)
                    CloseTagView();
                break;
        }
    }

    /// <summary>カードの「新しいタブで開く」。</summary>
    [RelayCommand]
    private void OpenCardInNewTab(object? card)
    {
        switch (card)
        {
            case FolderItem folder:
                OpenItemInNewTab(folder);
                break;
            case AuthorItem author:
                OpenAuthorInNewTab(author);
                break;
            case TagItem tag:
                OpenTagInNewTab(tag);
                break;
            case AuthorMediaCard media:
                OpenAuthorNameInNewTab(media.Name);
                break;
        }
    }

    /// <summary>
    /// カードだけの操作（それぞれの画面の前のメニューと同じ）。action は reveal（エクスプローラーで開く）/ rescan（作者の再走査）/
    /// rename・merge・aliases・delete（タグ）。
    /// </summary>
    [RelayCommand]
    private async Task CardActionAsync(string? action)
    {
        var card = _menuCard;
        switch (action, card)
        {
            case ("reveal", FolderItem folder):
                OpenFolderInExplorer(folder);
                break;
            case ("rename-folder", FolderItem folder):
                await RenameFolderAsync(folder);
                break;
            case ("reveal", AuthorItem author):
                RevealAuthor(author);
                break;
            case ("rescan", AuthorItem author):
                await RescanAuthorAsync(author);
                break;
            case ("reveal", AuthorMediaCard media):
                RevealAuthorFolders(media.Key, media.Name, media.Media.Label);
                break;
            case ("rescan", AuthorMediaCard media):
                await RescanAuthorAsync(AuthorItemFor(media.Key));
                break;
            case ("rename", TagItem tag):
                await RenameTagAsync(tag);
                break;
            case ("merge", TagItem tag):
                await MergeTagAsync(tag);
                break;
            case ("aliases", TagItem tag):
                await RemoveTagAliasesAsync(tag);
                break;
            case ("delete", TagItem tag):
                await DeleteTagAsync(tag);
                break;
        }
    }
}
