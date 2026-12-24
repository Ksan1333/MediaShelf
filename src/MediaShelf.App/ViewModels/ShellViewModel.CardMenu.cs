using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;

namespace MediaShelf.App.ViewModels;

/// <summary>作者のページのメディアの札 1 枚（右クリックで CardMenu。2026-11-13 ユーザー指摘「タグ別とアーティスト別がまだ置き換わってない」「メディアの枠」）。</summary>
public sealed record AuthorMediaCard(string Name, string Label);

/// <summary>タグ別の左の「すべて・AI タグ・自分で付けたタグ・フォルダータグ」のまとまり（右クリックで CardMenu）。</summary>
public sealed record TagGroupCard(string Group);

// まとまりの右クリック（ShellView.xaml の CardMenu）。2026-11-13 ユーザー希望「フォルダー、作者、タグでの右クリックメニューをメディア別と同じにしてほしい」。
// 2026-11-24 ユーザー希望「全ての画面でできる操作を統一してほしい。フォルダー、メディア別、タグ別、作者別でグループを右クリックしたときの動きは共通化できる」:
// 前はメディア別などのグループのカード（GroupMenu）・見出し（ごみ箱へだけ）と、フォルダー・作者・タグのカード（CardMenu）で別のメニューだったのを、CardMenu 1 つにした。
// 開く・新しいタブで開く・お気に入り・タグを編集・AI・年齢区分・評価・色ラベル・入れる先・中の作品をごみ箱へを、どのまとまりでも中の作品にまとめて行い、
// そのあとに、それぞれだけの操作（エクスプローラーで開く・フォルダーの設定・作者の再走査・タグの名前の変更など）を置く。
//
// 相手の作品はメニューを開いたときに決め（PrepareCardMenu）、閉じたあと少し遅らせて忘れる（EndCardMenu）。
// メニューの項目は閉じてから実行されるので、閉じたときにすぐ忘れると相手がなくなる。
public sealed partial class ShellViewModel
{
    /// <summary>右クリックしたまとまり（FolderItem・GroupCard・GroupHeaderRow・AuthorItem・AuthorMediaCard・TagItem・TagGroupCard）。</summary>
    private object? _menuCard;

    /// <summary>右クリックしたカードの中の作品（メニューを開いている間だけ。TargetsOf が読む）。</summary>
    private IReadOnlyList<WorkRow>? _cardTargets;

    /// <summary>メニューの先頭の「「名前」の N 件をまとめて変更」。</summary>
    /// <remarks>メニューの見出しでは「_」が下線の印になって消えるので、「__」にする（20_anime など）。</remarks>
    public string CardSelectionText => _menuCard switch
    {
        null => "",
        GroupCard => GroupSelectionText, // 複数選んだグループ・フォルダーの階層でいっしょに選んだ作品も数える
        _ => $"「{MenuTitle(_menuCard)}」の {_cardTargets?.Count ?? 0:N0} 件をまとめて変更",
    };

    /// <summary>「ごみ箱へ」の文字。フォルダー画面のフォルダーはフォルダーそのもの、ほかは中の作品をごみ箱へ移す。</summary>
    public string CardDeleteText => _menuCard switch
    {
        _ when CardCanDeleteFolder => "ごみ箱へ",
        GroupCard => Items.OfType<GroupCard>().Count(c => c.IsSelected) is > 1 and var n
            ? $"{n:N0} グループの {_cardTargets?.Count ?? 0:N0} 件をごみ箱へ"
            : $"「{MenuTitle(_menuCard)}」の {_cardTargets?.Count ?? 0:N0} 件をごみ箱へ",
        { } card => $"「{MenuTitle(card)}」の {_cardTargets?.Count ?? 0:N0} 件をごみ箱へ",
        _ => "ごみ箱へ",
    };

    /// <summary>メニューの見出しでは「_」が下線の印になって消えるので、「__」にする（20_anime など）。</summary>
    private static string MenuTitle(object card) => CardTitle(card).Replace("_", "__", StringComparison.Ordinal);

    /// <summary>
    /// 「ごみ箱へ」で中の作品をまとめて移す（2026-11-23 のグループのカード・見出しの「ごみ箱へ」を、作者・タグのカードにも広げた）。
    /// タグのまとまり（すべて・AI タグなど）とメディア別のメディアのカード（動画なら全部の動画。確認なしで消える）は広すぎるので出さない。
    /// フォルダーのカードはフォルダー画面でフォルダーそのものを消す（CardCanDeleteFolder）。
    /// </summary>
    public bool CardCanDeleteWorks => _menuCard is GroupCard { IsMediaCard: false } or GroupHeaderRow or AuthorItem or AuthorMediaCard or TagItem && _cardTargets is { Count: > 0 };

    /// <summary>「ごみ箱へ」を出す。</summary>
    public bool CardCanDelete => CardCanDeleteFolder || CardCanDeleteWorks;

    /// <summary>それぞれだけの操作・ごみ箱へのどれかがある（なければ、その前の区切りも出さない）。</summary>
    public bool CardHasOwnActions => CardIsMedia || CardIsDiskFolder || CardCanReveal ||CardIsAuthor || CardIsTag || CardCanRenameFolder || CardCanChangeFolderSettings || CardCanDelete || CardCanPin;

    /// <summary>
    /// フォルダー画面のフォルダー（一覧のカード・左のツリーの行）に「新しいフォルダー…」「貼り付け」を出す（2026-11-24 ユーザー指摘
    /// 「フォルダー画面でサイドバー右クリックでフォルダ追加とかできない」「フォルダー上で Ctrl+X や C、V がきかない」）。
    /// </summary>
    public bool CardIsDiskFolder => MenuDiskFolder is not null;

    /// <summary>「切り取り」「コピー」「パスをコピー」を出す（ドライブそのものは除く）。メディア別などのフォルダーの階層のカードも（2026-12-25 ユーザー希望）。</summary>
    public bool CardCanCopyFolder => CardFolderPaths().Count > 0;

    /// <summary>右クリックしたフォルダーと、一緒に選んだもののフルパス（フォルダーでなければ空。つながっていないドライブのものは除く）。</summary>
    private List<string> CardFolderPaths()
    {
        var paths = _menuCard switch
        {
            FolderItem => MenuPaths(viewed: false),
            GroupCard { IsTreeFolder: true } or GroupCard { IsAlbum: true } => TreeFolderPaths(Items.OfType<GroupCard>().Where(c => c.IsSelected).Append((GroupCard)_menuCard)),
            _ => [],
        };
        return [.. paths.Where(p => System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(p)).Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>「開く」を出す（見出しは押すと折りたたむだけで、開く先がない）。</summary>
    public bool CardCanOpen => _menuCard is not GroupHeaderRow;

    public bool CardIsFolder => _menuCard is FolderItem;

    /// <summary>作者の再走査を出す（作者のカード・作者のメディアのカード）。</summary>
    public bool CardIsAuthor => _menuCard is AuthorItem or AuthorMediaCard;

    /// <summary>「新しいタブで開く」を出す（タグのまとまりは、タグ別の中で切り替えるだけなので出さない）。</summary>
    public bool CardCanOpenInNewTab => _menuCard is not (TagGroupCard or GroupHeaderRow or GroupCard { IsAlbum: true });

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

    /// <summary>エクスプローラーで開ける（フォルダー・フォルダーの階層のカード・作者）。</summary>
    /// <summary>作者のカードは、作者のフォルダーをアプリの中で開く（フォルダーのカードはもう中にいるので、エクスプローラーで開く）。</summary>
    public string CardRevealText => _menuCard is AuthorItem or AuthorMediaCard ? "フォルダーを開く" : "エクスプローラーで開く";

    public bool CardCanReveal => _menuCard is FolderItem or AuthorItem or AuthorMediaCard or GroupCard { IsTreeFolder: true } or GroupCard { IsAlbum: true };

    private static string CardTitle(object card) => card switch
    {
        FolderItem f => f.Title,
        AuthorItem a => a.Name,
        TagItem t => t.Name,
        AuthorMediaCard m => m.Label, // 作者のページの中なので、メディアの名前だけ（長いと見出しが切れる）
        TagGroupCard g => g.Group,
        GroupCard g => g.Title,
        GroupHeaderRow h => h.Label.Length > 0 ? h.Label : "（なし）", // グループのカードの Title と同じ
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
        if (card is GroupCard group && !group.IsSelected && !ReferenceEquals(SelectedItem, group) && Items.Contains(group))
            ContextSelect(group); // 右クリックで選ぶのと同じ（キーボードのメニューキーで開いたときも、そのカードを相手にする）
        _cardTargets = card switch
        {
            null => null,
            GroupCard => WorksInSelectedGroups(), // 右クリックで選んだカード（複数選択ならすべて）の中の作品
            GroupHeaderRow header => [.. Works.Where(w => w.GroupLabel == header.Label)],
            _ => [.. WorksInCard(card).Select(RowFor)],
        };
        if (card is FolderItem folder && !ReferenceEquals(SelectedItem, folder) && Items.Contains(folder))
            SelectedItem = folder; // フォルダーの設定は選んだフォルダーに付ける（右クリックで選ぶのと同じ）
        foreach (var name in new[]
        {
            nameof(CardSelectionText), nameof(CardIsFolder), nameof(CardCanPin), nameof(CardPinText), nameof(CardCanDeleteFolder), nameof(CardIsAuthor), nameof(CardIsTag), nameof(CardHasFolderSettings),
            nameof(CardHasTagAliases), nameof(CardCanReveal), nameof(CardRevealText), nameof(CardCanOpenInNewTab), nameof(CardCanListTracks), nameof(CardHasOwnActions), nameof(CardCanRenameFolder), nameof(CardCanChangeFolderSettings), nameof(FavoriteMenuText), nameof(EditTagsMenuText),
            nameof(CardIsMedia), nameof(CardCanArrangeMedia), nameof(CardCanHideMedia), nameof(CardCanDeleteMedia), nameof(CardCanMergeMedia), nameof(CardCanMarkMediaAdult), nameof(CardMediaAdultText), nameof(CardCanOpen), nameof(CardCanDelete), nameof(CardCanDeleteWorks), nameof(CardDeleteText), nameof(CardIsDiskFolder), nameof(CardCanCopyFolder),
            nameof(TagWithAiMenuText), nameof(CanTagWithAiMenu), nameof(TranscribeMenuText), nameof(TranscribeEnglishMenuText), nameof(CanTranscribeMenu), nameof(HasAiTagsInTargets),
        })
            OnPropertyChanged(name);
    }

    /// <summary>
    /// 一覧の外（作者別のメディアの欄）の作品の右クリックのメニューを開いた: その作品をメニューの相手にする（閉じたあと EndCardMenu で忘れる）。
    /// 2026-12-01 ユーザー指摘「F4U の作者別で性処理メイドさんを移そうとすると、今日はダメって言いましたよねが移されそうになる」:
    /// 作者別の欄の作品は一覧の選択にならないので、前は「入れる先」などが一覧で選んでいた別の作品を相手にしていた（「開く」だけ欄の作品だった）。
    /// </summary>
    public void PrepareWorkMenu(WorkRow work)
    {
        _menuCard = work;
        _cardTargets = [work];
    }

    /// <summary>カードのメニューを閉じて、項目の実行も済んだ: 相手を忘れる（ほかの操作の相手にしない）。</summary>
    public void EndCardMenu(object? card)
    {
        if (!ReferenceEquals(_menuCard, card))
            return; // もう次のカードのメニューを開いている
        ForgetCardMenu();
    }

    /// <summary>
    /// カードのメニューの相手を忘れる（作品の右クリックのメニューを開いたときにも呼ぶ。2026-12-01 ユーザー指摘「その他へ移したのに Chichichichi を移した」:
    /// 前に右クリックしたカードの作品が残っていると、作品の右クリックの「入れる先」が選んだ作品ではなくその作品を移していた）。
    /// </summary>
    public void ForgetCardMenu()
    {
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
                return FilterWorks(_allWorks, w => w.Tags.Any(t => TagNames.Key(t) == key));
            case AuthorItem author:
                return WorksOfAuthor(FolderAuthorKey(author.Key)).Select(w => w.Work);
            case AuthorMediaCard media:
                return WorksOfAuthor(AuthorKeysOf(media.Name)).Where(w => w.Label == media.Label).Select(w => w.Work);
            case TagGroupCard group:
                var keys = BaseTagItems.Where(t => InTagGroup(t, group.Group)).Select(t => TagNames.Key(t.Name)).ToHashSet(StringComparer.Ordinal);
                return FilterWorks(_allWorks, w => w.Tags.Any(t => keys.Contains(TagNames.Key(t))));
            case FolderItem { Location.IsDisk: true } disk when IsFolderMode:
                // 2026-11-22: フォルダー画面のフォルダーは、その中（下も）にあるライブラリの作品すべて（中にある登録したフォルダーの作品も。
                // フォルダーそのものが作品ならそれも）。前は登録したフォルダーの中のフォルダーだけで、ドライブ・その上のフォルダーでは 0 件だった
                return WorksUnderDiskFolder(disk.Location.Path);
            case FolderItem { SettingLocation: { RootId: { } rootId, Path: var path } }:
                var prefix = path.Length == 0 ? "" : path.TrimEnd('\\') + "\\";
                return FilterWorks(_allWorks, w => w.RootId == rootId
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
        var before = library is { RootId: not null } ? check.FullPath : folder.Location.Path;
        var taken = before is null ? new HashSet<string>() : await NamesInAsync(System.IO.Path.GetDirectoryName(before) ?? "");
        (string? Error, string? Target) Plan(string input) => before is null ? (check.Error, null)
            : LibraryService.PlanLooseRename(before, input, isFolder: true, p => taken.Contains(System.IO.Path.GetFileName(p)));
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
        var place = Plan(name).Target;
        var error = await Task.Run(() =>
        {
            if (library is { RootId: { } rootId, Path: var path })
                return _library.RenameFolder(rootId, path, name, roots);
            var (refused, target) = LibraryService.PlanLooseRename(folder.Location.Path, name);
            return target is null ? refused : _library.RenameDiskFolder(folder.Location.Path, target, roots);
        });
        StatusText = error ?? $"フォルダーの名前を「{name}」に変更しました";
        if (error is null && before is not null && place is not null)
            await MovedAsync(before, place);
        if (library is not { RootId: not null } && roots.Any(r => r.CurrentPath is { } path && CatalogStore.IsUnder(path, folder.Location.Path)))
            await ReloadAsync(); // 中の登録の場所が変わった
        // 2026-11-17: 中の作品（ID はそのまま。パスが変わる）とフォルダーの設定だけを読み直す（前はライブラリ全体を読み直していた）
        if (library is { RootId: { } renamedRoot, Path: var renamedPath })
            await MergeAsync(new WorksChange { Select = w => w.RootId == renamedRoot && CatalogStore.IsUnder(w.SourcePath, renamedPath), Policies = true });
        ReloadFolder();
    }

    /// <summary>カードの「開く」。</summary>
    [RelayCommand]
    private async Task OpenCardAsync(object? card)
    {
        switch (card)
        {
            case FolderItem or GroupCard:
                await OpenItemAsync((GalleryItem)card);
                break;
            case AuthorItem author:
                OpenAuthor(author);
                break;
            case TagItem tag:
                ShowTagWorks(tag);
                break;
            case AuthorMediaCard media:
                OpenAuthorMedia(media.Name, media.Label);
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
            case FolderItem or GroupCard:
                OpenItemInNewTab((GalleryItem)card);
                break;
            case AuthorItem author:
                OpenAuthorInNewTab(author);
                break;
            case TagItem tag:
                OpenTagInNewTab(tag);
                break;
            case AuthorMediaCard media:
                OpenAuthorNameInNewTab(media.Name, media.Label);
                break;
        }
    }

    /// <summary>
    /// カードだけの操作（それぞれの画面の前のメニューと同じ）。action は reveal（エクスプローラーで開く。作者はフォルダー画面で）/ rescan（作者の再走査）/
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
            case ("reveal", GroupCard group):
                RevealTreeFolder(group);
                break;
            // 2026-11-24: フォルダー画面のフォルダー（一覧のカード・左のツリーの行）の新しいフォルダー・切り取り・コピー・貼り付け（エクスプローラーと同じ）
            case ("new-folder", FolderItem folder) when IsFolderMode && folder.Location.IsDisk:
                await CreateDiskFolderAsync(folder.Location.Path);
                break;
            case ("cut" or "copy", FolderItem or GroupCard):
                PutOnClipboard(CardFolderPaths(), action == "cut");
                break;
            case ("copy-path", FolderItem or GroupCard) when CardFolderPaths() is { Count: > 0 } paths:
                CopyPaths(paths);
                break;
            case ("paste", FolderItem folder) when IsFolderMode && folder.Location.IsDisk:
                await PasteIntoAsync(folder.Location.Path);
                break;
            case ("pin", FolderItem { Location.IsDisk: true } folder): // 2026-12-16: エクスプローラーのクイック アクセス
                await TogglePinAsync(folder.Location.Path);
                break;
            case ("pin", _) when PlaceOf(card) is { } place: // 2026-12-23: メディア・作者・タグなど
                TogglePlace(place);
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
                RevealAuthorFolders(AuthorFolders.Key(media.Name), media.Name, media.Label);
                break;
            case ("rescan", AuthorMediaCard media):
                await RescanAuthorFoldersAsync(AuthorFolders.Key(media.Name), media.Name);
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

    /// <summary>
    /// まとまりの右クリックの「ごみ箱へ」: フォルダー画面のフォルダーはフォルダーそのもの、ほかは中の作品をまとめて（確認なし。Ctrl+Z で戻せる。
    /// 空になった作品の親フォルダー（作者のフォルダー）も消す: ShellViewModel.GroupDelete）。
    /// </summary>
    [RelayCommand]
    private Task DeleteCardAsync() =>
        CardCanDeleteFolder ? DeleteCardFolderAsync()
        : CardCanDeleteWorks ? DeleteGroupWorksAsync(_cardTargets ?? [])
        : Task.CompletedTask;
}
