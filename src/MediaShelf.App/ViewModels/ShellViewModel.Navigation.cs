using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Games;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>フォルダーの中の行き来（パンくず・戻る・進む・上へ）と、左の一覧の切り替え。</summary>
public sealed partial class ShellViewModel
{
    // フォルダー画面の場所と、戻る・進むの履歴
    private FolderLocation _location = FolderLocation.Top;
    private readonly Stack<FolderLocation> _back = new();
    private readonly Stack<FolderLocation> _forward = new();

    /// <summary>フォルダー画面のアドレスバー。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<Breadcrumb> Breadcrumbs { get; private set; }

    public FolderLocation CurrentLocation => _location;

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    public bool CanGoUp => FolderParent(_location) is not null;

    partial void OnSelectedNavChanged(NavItem value)
    {
        _inboxStayOnCards = false; // 2026-11-23: 新着の整理を開き直したら、カードが 1 枚ならまた中に入る
        _tagJumpKey = null; // v0.69.1: 項目を切り替えたら、タグから来た一覧ではなくなる（タグを押したときは、このあとで付け直す）
        // 2026-11-13 ユーザー希望「タグが他の画面に行っても保持されるがこれはOFFで」: 項目を切り替えたら、タグの絞り込み（含む・除く）を外す。
        // タグから来た一覧（ShowTagJump）は、このあとでそのタグを付け直す
        ClearTagFilterStates();
        HideHoverPreview();
        RaisePageTabs(); // v0.66.0: 左の一覧の選択（タブなら持ち主）と画面の中のタブ
        OnPropertyChanged(nameof(ViewerItemsText));
        OnPropertyChanged(nameof(IsHoverPreviewPage));
        OnPropertyChanged(nameof(IsFolderMode));
        OnPropertyChanged(nameof(ShowWorkFilters));
        OnPropertyChanged(nameof(IsGalleryPage));
        OnPropertyChanged(nameof(ShowGroupBar));
        OnPropertyChanged(nameof(GroupCrumbs));
        OnPropertyChanged(nameof(IsSettingsPage));
        if (IsSettingsPage)
        {
            RefreshMediaRows(); // 2026-11-12: 右クリックで変えた一覧の分け方を、設定の行にも出す
            BookListing = ListBookMediaAsync();
        }
        OnPropertyChanged(nameof(IsPlaceholderPage));
        ResetRandomTag(); // 2026-11-24: タグ別を開くたびにランダムのタグを選び直す
        OnPropertyChanged(nameof(IsTagsPage));
        OnPropertyChanged(nameof(IsAuthorsPage));
        OnPropertyChanged(nameof(IsArtistsPage));
        OnPropertyChanged(nameof(IsAuthorCardsPage));
        OnPropertyChanged(nameof(VisibleAuthorItems)); // 作者のカードの画面のときだけ並べる
        NotifyBackgroundMenu();
        OnPropertyChanged(nameof(IsAuthorView));
        OnPropertyChanged(nameof(ShowAuthorParts));
        OnPropertyChanged(nameof(CanGroup));
        RaiseWall();
        if (!IsAuthorView)
            LeaveAuthorPage();
        OnPropertyChanged(nameof(IsTagView));
        OnPropertyChanged(nameof(IsInboxPage));
        OnPropertyChanged(nameof(ShowDiskTree));
        OnPropertyChanged(nameof(ShowTagTreeInView));
        OnPropertyChanged(nameof(ShowGalleryFilterBar));
        OnPropertyChanged(nameof(ShowMediaTree));
        OnPropertyChanged(nameof(ShowAuthorTreeInView));
        RaiseSidebarTree(); // 2026-11-27: サイドバーの下の段のツリー
        RaiseCardGrouping(); // 2026-11-27: カードのまとめ方（フォルダー画面・新着の整理）
        SelectMediaInTree();
        SelectAuthorInTree();
        CloseTagSuggestions();
        if (IsTagView)
            SelectTagInTree(TagViewName); // 2026-11-13: タグの作品の画面でも左のツリーでそのタグを選ぶ
        OnPropertyChanged(nameof(ShowInboxPreview));
        OnPropertyChanged(nameof(ShowDetailPane));
        OnPropertyChanged(nameof(IsBackupPage));
        OnPropertyChanged(nameof(IsDuplicatesPage));
        OnPropertyChanged(nameof(IsCleanupPage));
        OnPropertyChanged(nameof(IsShrinkPage));
        OnPropertyChanged(nameof(IsWatchPage));
        OnPropertyChanged(nameof(IsRecommendPage));
        RefreshRecommend();
        if (!IsCollectionView || CollectionPage?.Id != OpenCollectionId)
            LeaveCollectionView();
        OnPropertyChanged(nameof(IsCollectionsPage));
        OnPropertyChanged(nameof(IsCollectionView));
        OnPropertyChanged(nameof(IsHandCollection));
        RefreshCollections();
        OnPropertyChanged(nameof(IsStatsPage));
        RefreshStats();
        RaiseContentSearch();
        if (IsCarePage || IsShrinkPage)
            ShrinkLoading = LoadKeptOriginalsAsync();
        if (IsCarePage || IsWatchPage)
            WatchLoading = LoadWatchAsync();
        OnPropertyChanged(nameof(IsCarePage));
        OnPropertyChanged(nameof(IsRemotePage));
        OnPropertyChanged(nameof(IsComikePage));
        OnPropertyChanged(nameof(IsShootPage));
        OnPropertyChanged(nameof(IsEventGuidePage));
        OnPropertyChanged(nameof(IsRecoveryPage));
        OnPropertyChanged(nameof(IsLibrarySetupPage));
        RefreshLibrarySetup();
        RaiseCreate();
        OnPropertyChanged(nameof(IsCollectPage));
        OnPropertyChanged(nameof(CollectPageName));
        OnPropertyChanged(nameof(IsHomePage));
        OnPropertyChanged(nameof(IsHomeWelcome));
        OnPropertyChanged(nameof(IsHomeIntro));
        RefreshTagOriginsIfShown();
        if (IsTagsPage)
            RaiseRescanScope(); // 走査するものがないので、再走査を淡色にする（一覧の画面は、一覧を作るときに知らせる）
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(ShowAddFolders));
        OnPropertyChanged(nameof(EmptyMessage));
        if (value.IsSettings)
        {
            _ = LoadExcludedAsync();
            _ = LoadBackupsAsync();
        }
        if (value.IsBackup || value.IsCare)
        {
            _ = LoadInterruptedAsync();
            _ = LoadBackupsAsync();
        }
        if (value.IsDuplicates)
            _ = LoadDuplicateBackupTargetsAsync(); // 2026-11-20 重複画面の段階①: 完全バックアップの先のチップに印を付ける（裏で読む）
        RefreshMediaFilters(keepChecks: false); // 2026-11-13: 項目を切り替えたら、メディアの絞り込みを外す（v0.56.0〜 は拡張子）
        ApplyViewFor(value); // v0.64.0: メディアだけの表示があれば、その表示にする
        LeaveGroups(); // v0.69.0: 「すべて」のメディアのカードからも出る
        ResetShown();
        // 2026-11-25 ユーザー指摘「タブを外すときキュッとなる」: タブを切り替えている間は、このあとタブの場所（入っているメディア・グループ）にしてから
        // 一覧を作るので、ここでは作らない（前は 2 回作っていた。1 回目は入っていたメディアを外したままの一覧で、メディア別では全作品を当てはめ直していた）
        if (!_switchingTab)
            ApplyFilter();
        UpdateTabTitle(); // v0.71.0
    }

    /// <summary>フォルダー画面の「上へ」の先（ドライブの一番上からはドライブの一覧）。</summary>
    private static FolderLocation? FolderParent(FolderLocation location) => location.Parent;

    /// <summary>フォルダー画面の場所のパンくず（PC › ドライブ › フォルダー…）。</summary>
    private List<Breadcrumb> CrumbsOf(FolderLocation location)
    {
        var crumbs = new List<Breadcrumb> { new("PC", FolderLocation.Top) };
        if (location.IsDisk && Path.GetPathRoot(location.Path) is { Length: > 0 } drive)
        {
            crumbs.Add(new Breadcrumb(DriveLabel(drive), FolderLocation.OnDisk(drive)));
            var path = drive;
            foreach (var part in location.Path[drive.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                path = Path.Combine(path, part);
                crumbs.Add(new Breadcrumb(part, FolderLocation.OnDisk(path)));
            }
        }
        // 深いフォルダーは、PC・ドライブと最後の 3 つだけを出し、間は「…」にまとめる（押すとまとめた最後のフォルダーへ）
        if (crumbs.Count > 6)
            crumbs = [crumbs[0], crumbs[1], new Breadcrumb("…", crumbs[^4].Location), .. crumbs.TakeLast(3)];
        return crumbs;
    }

    private void UpdateBreadcrumbs()
    {
        UiActivity.Mark("UpdateBreadcrumbs"); // 2026-11-20 フリーズ対策の見張り（#3。ドライブの名前は裏で読んだ値を使う）
        Breadcrumbs = CrumbsOf(_location);
        OnPropertyChanged(nameof(CurrentLocation));
        RaiseRescanScope(); // フォルダーの画面は開いているフォルダーを走査し直す
        RestartFolderWatcher(); // 2026-11-22: 開いているフォルダーの変化を見張る
        _ = RefreshOpenFolderAsync(); // 2026-11-13: 開いたフォルダーの中身が変わっていたら、そのフォルダーだけを読み直す
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CanGoUp));
        UpdateTabTitle(); // v0.71.0: フォルダーを移る
    }

    /// <summary>フォルダー画面で場所を移る（履歴に積む）。</summary>
    public void NavigateTo(FolderLocation location)
    {
        if (location == _location)
            return;
        _back.Push(_location);
        _forward.Clear();
        MoveTo(location);
    }

    private void MoveTo(FolderLocation location)
    {
        _location = location;
        _diskPath = null; // 開くたびにディスクから読み直す
        SelectedItem = null;
        ResetShown();
        ApplyFilter();
    }

    /// <summary>戻る（Alt+← / マウスの戻るボタン）。</summary>
    [RelayCommand]
    private void GoBack()
    {
        if (!IsFolderMode || _back.Count == 0)
            return;
        _forward.Push(_location);
        MoveTo(_back.Pop());
    }

    /// <summary>進む（Alt+→ / マウスの進むボタン）。</summary>
    [RelayCommand]
    private void GoForward()
    {
        if (!IsFolderMode || _forward.Count == 0)
            return;
        _back.Push(_location);
        MoveTo(_forward.Pop());
    }

    /// <summary>上のフォルダーへ（Alt+↑ / Backspace）。</summary>
    [RelayCommand]
    private void GoUp()
    {
        if (IsInGroup)
        {
            CloseGroup();
            return;
        }
        if (IsFolderMode && FolderParent(_location) is { } parent)
            NavigateTo(parent);
    }

    /// <summary>アドレスバーの区切りを押したとき。</summary>
    [RelayCommand]
    private void GoToBreadcrumb(Breadcrumb? crumb)
    {
        if (crumb is not null)
            NavigateTo(crumb.Location);
    }

    /// <summary>ダブルクリック・Enter: フォルダーなら中に入り、作品なら開く。</summary>
    [RelayCommand]
    private async Task OpenItemAsync(GalleryItem? item)
    {
        item ??= SelectedItem;
        if (item is WorkRow)
            _galleryActive = false; // 2026-11-22: ギャラリーと並べているとき、開いたらキーは右のビューアに効かせる
        if (item is FolderItem folder)
            NavigateTo(folder.Location);
        else if (item is GroupCard { MediaId: { } mediaId })
            OpenMediaCard(mediaId); // v0.69.0: 「すべて」のメディアのカード
        else if (item is GroupCard { IsAlbum: true, Rows: [var track, ..] })
            await ShowContentsAsync(track, wholeAlbum: true);
        else if (item is GroupCard card)
            OpenGroup(card.GroupKey); // 2026-11-22: フォルダーの階層のカードはフォルダー（同じ名前のフォルダーがあっても見分ける）
        else if (item is WorkRow disk && IsFolderMode && IsLoose(disk.Work))
            await OpenDiskFileAsync(disk); // 2026-11-13: フォルダー画面のファイル
        else if (item is WorkRow row)
            await OpenAsync(row);
    }

    /// <summary>フォルダーの右クリック「エクスプローラーで開く」。</summary>
    [RelayCommand]
    private void OpenFolderInExplorer(FolderItem? folder)
    {
        var title = folder?.Title ?? "";
        string Said(OpenResult result) => result == OpenResult.Opened ? $"「{title}」を開きました" : $"「{title}」を開けませんでした";
        if (folder is { Location.IsDisk: true })
        {
            OpenPathInExplorer(folder.Location.Path, title);
            return;
        }
        if (folder?.Location.RootId is not { } rootId)
            return;
        var root = _roots.FirstOrDefault(r => r.Root.Id == rootId);
        if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
        {
            StatusText = $"「{folder.Title}」のドライブが接続されていません";
            return;
        }
        var path = Path.Combine(rootPath, folder.Location.Path);
        OpenInBackground(() => _opener.Open(path), Said);
    }

    /// <summary>PC のフォルダーをエクスプローラーで開く（2026-11-20 フリーズ対策 #3: 確かめと起動は裏で）。</summary>
    internal void OpenPathInExplorer(string path, string title) =>
        OpenInBackground(() => _opener.Open(path), result => result == OpenResult.Opened ? $"「{title}」を開きました" : $"「{title}」を開けませんでした");
}
