namespace MediaShelf.App.ViewModels;

// ---- サイドバーの下の段のツリー（2026-11-27 ユーザー希望「フォルダはサイドバーの下の方に移動してみて。つまり、サイドバーを一つにする。
//      サイドバーの真ん中あたりで分割線」。ユーザー回答「いつもフォルダーのツリー」）----
// 前は画面の左にもう 1 つの欄（フォルダー・メディア別・作者・タグのツリー）を出していた。今はサイドバーの区切り線の下に出す。
// ふだんはフォルダーのツリー（登録したフォルダーと PC。押すとフォルダーの画面で開く）。タグ別・タグの作品の画面はタグのツリー、
// 作者別・作者の画面は作者のツリー（メディア別もフォルダーのツリー）、新着の整理は入れる先のツリー、重複は種類のツリー、バックアップは節のツリー。
public sealed partial class ShellViewModel
{
    public bool SidebarShowsTagTree => IsTagsPage || IsTagView;

    public bool SidebarShowsAuthorTree => !SidebarShowsTagTree && (IsAuthorCardsPage || ShowAuthorTreeInView);

    /// <summary>新着の整理の入れる先のツリー（同日ユーザー希望「新着の整理、重複のときは内側のサイドバーを外側のサイドバーのフォルダに置き換えてほしい」）。</summary>
    public bool SidebarShowsInboxTree => ShowFolderTree;

    public bool SidebarShowsDuplicateTree => IsDuplicatesPage;

    /// <summary>バックアップの節のツリー（2026-11-27 ユーザー希望「バックアップのサイドバーもサイドバーに入れて」）。</summary>
    public bool SidebarShowsBackupTree => IsBackupPage;

    /// <summary>設定の節のツリー（2026-11-27。前は設定の画面の左の欄）。</summary>
    public bool SidebarShowsSettingsTree => IsSettingsPage;

    /// <summary>作者の画面（集めるを引き継いだあとの作者別）の作者の一覧（2026-11-27 ユーザー希望「作者別のレイアウトが大きく違うのが少し気になる。どうにかして統一できないだろうか？作者一覧をサイドバーに移してしまうとか」）。</summary>
    public bool SidebarShowsArtistList => IsArtistsPage;

    public bool SidebarShowsDiskTree => !SidebarShowsTagTree && !SidebarShowsAuthorTree && !SidebarShowsInboxTree && !SidebarShowsDuplicateTree && !SidebarShowsBackupTree && !SidebarShowsSettingsTree && !SidebarShowsArtistList && !SidebarShowsComikeList;

    /// <summary>
    /// サイドバーを閉じている間、下の段のツリーを画面の左に出すか（2026-11-27 ユーザー希望「フォルダは非表示になるので、内側にフォルダを表示する」）。
    /// 作品の一覧・タグ別・作者別・重複の画面だけ（設定・バックアップは自分のツリー、ホーム・集めるは出さない）。
    /// </summary>
    public bool ShowInnerTree => IsSidebarCollapsed && !IsSplitShown && (IsGalleryPage || IsTagsPage || IsAuthorCardsPage || IsArtistsPage || IsComikePage || IsDuplicatesPage || IsBackupPage || IsSettingsPage);

    /// <summary>右上のボタン（カードとリスト・並べ替え・グループ・表示・再走査）を出す一覧の画面（2026-11-27 ユーザー希望「トップバーはすべての画面で共通にして」。回答「一覧の画面で同じ形」）。
    /// タグ別・作者別では、使えないボタンは淡色。</summary>
    public bool ShowListTopBar => IsGalleryPage || IsTagsPage || IsAuthorCardsPage || IsArtistsPage;

    private void RaiseSidebarTree()
    {
        OnPropertyChanged(nameof(ShowListTopBar));
        OnPropertyChanged(nameof(ShowInnerTree));
        OnPropertyChanged(nameof(SidebarShowsTagTree));
        OnPropertyChanged(nameof(SidebarShowsAuthorTree));
        OnPropertyChanged(nameof(SidebarShowsDuplicateTree));
        OnPropertyChanged(nameof(SidebarShowsBackupTree));
        OnPropertyChanged(nameof(SidebarShowsSettingsTree));
        OnPropertyChanged(nameof(SidebarShowsArtistList));
        OnPropertyChanged(nameof(SidebarShowsComikeList));
        RaisePageLayout(); // 2026-11-27: 検索バー・パンくず
        OnPropertyChanged(nameof(SidebarShowsDiskTree));
    }

    /// <summary>フォルダーのツリーの行を押した: フォルダーの画面でなければ、フォルダーの画面に移ってから開く。</summary>
    private void OpenDiskNodeFromSidebar(FolderLocation location)
    {
        if (!IsFolderMode && _nav.FirstOrDefault(n => n.IsFolderBrowser) is { } folders)
            SelectedNav = folders;
        if (IsFolderMode)
            NavigateTo(location);
    }
}
