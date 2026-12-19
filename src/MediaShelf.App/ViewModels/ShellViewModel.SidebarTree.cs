namespace MediaShelf.App.ViewModels;

/// <summary>サイドバーの、フォルダーを並べるまとまりの見出し（項目の見出しと同じ形で出す）。</summary>
public sealed record SideSection(string Name, int ItemCount);

// ---- サイドバーのフォルダーと、画面の左の目次 ----
// サイドバーはどの画面でも同じ並び: ホーム・お気に入り・ライブラリ・集める・作る・ツール・PC・設定
// （2026-12-17 ユーザー希望「サイドバーを完全に固定にしよう」。前は下の段が、画面ごとにその画面の一覧に替わっていた）。
// 設定の節・タグ・作者・重複の種類・バックアップの節は、画面の中の左（ScreenTreePane）に出す。
public sealed partial class ShellViewModel
{
    private const string PcGroup = "PC";

    /// <summary>お気に入りのフォルダー（エクスプローラーのピン留め）。</summary>
    public System.Collections.ObjectModel.ObservableCollection<SideTreeNode> PinnedFolders => FoldersOf(PinnedGroup);

    public bool HasPinnedFolders => PinnedFolders.Count > 0;

    /// <summary>PC のドライブ。</summary>
    public System.Collections.ObjectModel.ObservableCollection<SideTreeNode> PcDrives => FoldersOf(PcGroup);

    public SideSection PinnedSection => new(PinnedGroup, PinnedFolders.Count);

    public SideSection PcSection => new(PcGroup, PcDrives.Count);

    private System.Collections.ObjectModel.ObservableCollection<SideTreeNode> FoldersOf(string group) => DiskTree.FirstOrDefault(n => n.Key == group)?.Children ?? [];

    private void RaiseSideFolders()
    {
        OnPropertyChanged(nameof(PinnedFolders));
        OnPropertyChanged(nameof(HasPinnedFolders));
        OnPropertyChanged(nameof(PinnedSection));
        OnPropertyChanged(nameof(PcDrives));
        OnPropertyChanged(nameof(PcSection));
    }

    public bool PaneShowsTagTree => IsTagsPage || IsTagView;

    public bool PaneShowsAuthorTree => !PaneShowsTagTree && !PaneShowsArtistList && (IsAuthorCardsPage || ShowAuthorTreeInView);

    public bool PaneShowsDuplicateTree => IsDuplicatesPage;

    public bool PaneShowsBackupTree => IsBackupPage;

    public bool PaneShowsSettingsTree => IsSettingsPage;

    public bool PaneShowsRecoveryTree => IsRecoveryPage;

    /// <summary>作者のページの、ほかの作者へ移る一覧。</summary>
    public bool PaneShowsArtistList => ShowAuthorParts;

    /// <summary>サイドバーを閉じている間（アイコンだけで、フォルダーが見えない）だけ、作品の一覧の画面の左にフォルダーのツリーを出す。</summary>
    public bool PaneShowsDiskTree => IsSidebarCollapsed && IsGalleryPage && !IsInboxPage && !PaneShowsTagTree && !PaneShowsAuthorTree && !PaneShowsArtistList;

    /// <summary>画面の左の目次を出すか（ギャラリーとビューアを並べている間は、幅がないので出さない）。</summary>
    public bool ShowInnerTree => !IsSplitShown
        && (PaneShowsTagTree || PaneShowsAuthorTree || PaneShowsDuplicateTree || PaneShowsBackupTree || PaneShowsSettingsTree || PaneShowsRecoveryTree || PaneShowsArtistList || PaneShowsDiskTree);

    private void RaiseSidebarTree()
    {
        OnPropertyChanged(nameof(ShowInnerTree));
        OnPropertyChanged(nameof(PaneShowsTagTree));
        OnPropertyChanged(nameof(PaneShowsAuthorTree));
        OnPropertyChanged(nameof(PaneShowsDuplicateTree));
        OnPropertyChanged(nameof(PaneShowsBackupTree));
        OnPropertyChanged(nameof(PaneShowsSettingsTree));
        OnPropertyChanged(nameof(PaneShowsRecoveryTree));
        OnPropertyChanged(nameof(PaneShowsArtistList));
        RaisePageLayout(); // 2026-11-27: 検索バー・パンくず
        OnPropertyChanged(nameof(PaneShowsDiskTree));
    }

    /// <summary>フォルダーのツリーの行を押した: フォルダーの画面でなければ、フォルダーの画面に移ってから開く。</summary>
    private void OpenDiskNodeFromSidebar(FolderLocation location)
    {
        var entering = !IsFolderMode;
        if (entering && _nav.FirstOrDefault(n => n.IsFolderBrowser) is { } folders)
            SelectedNav = folders;
        if (!IsFolderMode)
            return;
        NavigateTo(location);
        if (entering)
        {
            _back.Clear(); // 戻るは、前に見ていたフォルダーではなく、来る前の画面へ
            OnPropertyChanged(nameof(CanGoBack));
        }
    }
}
