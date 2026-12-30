using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>ふつうのパンくずの区切り（Target があれば押すとその画面へ。最後は今いる画面）。</summary>
public sealed record PageCrumb(string Label, NavItem? Target, bool IsCurrent);

// ---- すべての画面で同じ形（2026-11-27 ユーザー希望「全ての画面で検索バーのレイアウトを一致させて」「後全ての画面でパンくずリストを出して」
//      「ダウンロードやバックアップ重複もギャラリーと同じような表示にしてトップバー、検索バー、パンくずリストを出すようにして。全ての画面のレイアウトを統一させたい」）----
// タブの下の 2 段（NavBar）: 戻る・進む・アドレスバー（パンくず）・検索と、操作のボタン。どの画面でも同じ場所に出し、使えないものは淡色。
public sealed partial class ShellViewModel
{
    /// <summary>
    /// 作品の検索欄を出すか: 一覧と、ホーム（Enter でメディア別へ移り、全部の作品から探す。<see cref="SearchEverything"/>）。
    /// 2026-12-15: ホームでは、使えない検索欄を淡色で出しているだけだった。
    /// </summary>
    public bool ShowSearchBox => ShowGalleryFilterBar || IsHomePage;

    /// <summary>検索バーを、その画面で使えない形（淡色）で出す（一覧・ホーム・タグ別・作者別のほか）。
    /// 新着の整理も出す（タブと操作の帯はパンくずの下。2026-11-27 ユーザー指摘「新着の整理が望んだとおりになっていない。パンくずリストの下においてほしいという意図だった」）。
    /// 設定では出さない（2026-12-15 ユーザー「設定についてはかくそう」）。</summary>
    public bool ShowPlaceholderSearch => !ShowSearchBox && !IsTagsPage && !IsAuthorCardsPage && !IsSettingsPage
        && !IsArtistsPage && !IsComikePage && !IsShootPage && !IsEventGuidePage && !HasCreateSearch; // 作者の画面・コミケモードは自分の検索の段（ArtistsPage.PlaceParts・ComikePage.PlaceParts）

    /// <summary>画面の名前のパンくずを出す（ほかのパンくず・アドレスバーがない画面）。サイトの画面では、代わりに URL の欄。</summary>
    public bool ShowPlainCrumb => !(IsTagsPage || IsAuthorCardsPage || IsBackupPage || IsDuplicatesPage || IsSettingsPage || IsFolderMode || ShowGroupBar || ShowSiteAddress);

    private ISiteBrowser? _siteBrowser;

    /// <summary>この窓に出しているサイトの画面のブラウザ（ShellView が入れる。ほかの窓に出していれば null）。</summary>
    public ISiteBrowser? SiteBrowser
    {
        get => _siteBrowser;
        set
        {
            if (ReferenceEquals(_siteBrowser, value))
                return;
            if (_siteBrowser is not null)
                _siteBrowser.BrowserChanged -= RaisePageLayout;
            _siteBrowser = value;
            if (value is not null)
                value.BrowserChanged += RaisePageLayout;
            RaisePageLayout();
        }
    }

    /// <summary>
    /// サイトの画面をこの窓に出している（2026-12-16）: アドレスバーをサイトの URL の欄にし、← → ⟳ は開いているページの戻る・進む・読み直すにする。
    /// </summary>
    public bool ShowSiteAddress => CollectPageName is SitesLabel or CreateSitesLabel && SiteBrowser is { IsReady: true };

    /// <summary>画面の名前のパンくず（メディアは「メディア別 › 動画」、新着の整理の中の画面は「新着の整理 › 要確認」）。</summary>
    public IReadOnlyList<PageCrumb> PlainCrumbs
    {
        get
        {
            if (SelectedNav is not { } nav)
                return [];
            if (IsInSalvage)
                return [new PageCrumb(nav.Label, nav, false), new PageCrumb(Recovery.StepTitle, null, true)];
            NavItem? parent = nav.IsMedia ? _nav.FirstOrDefault(n => n is { Label: MediaHubLabel, IsMedia: false, IsFolderBrowser: false })
                : nav.Host is { } host ? _nav.FirstOrDefault(n => n.Label == host && n.Host is null) : null;
            return parent is null || ReferenceEquals(parent, nav)
                ? [new PageCrumb(nav.Label, null, true)]
                : [new PageCrumb(parent.Label, parent, false), new PageCrumb(nav.Label, null, true)];
        }
    }

    /// <summary>パンくずの区切りを押した: その画面へ。</summary>
    [RelayCommand]
    private void GoToPageCrumb(PageCrumb? crumb)
    {
        if (crumb?.Target is { } target && ReferenceEquals(target, SelectedNav) && IsInSalvage)
            Recovery.BackToCards();
        else if (crumb?.Target is { } other)
            SelectedNav = other;
    }

    /// <summary>
    /// ホームの検索欄で Enter: 入れた言葉のまま「メディア別」（全部の作品）を開く。一覧に残っていたお気に入り・評価の絞り込みは外す
    /// （年齢区分は、見せないために使っていることがあるので外さない）。開いたら true。
    /// </summary>
    public bool SearchEverything()
    {
        if (!IsHomePage || string.IsNullOrWhiteSpace(SearchText))
            return false;
        FavoritesOnly = false;
        SpeechFilter = SpeechFilter.All;
        ClearRatingFilters();
        SelectedNav = _nav.First(n => n is { Label: MediaHubLabel, IsMedia: false, IsFolderBrowser: false });
        return true;
    }

    private void RaisePageLayout()
    {
        OnPropertyChanged(nameof(ShowSearchBox));
        OnPropertyChanged(nameof(ShowSiteAddress));
        OnPropertyChanged(nameof(HasCreateTools));
        OnPropertyChanged(nameof(ShowPlaceholderSearch));
        OnPropertyChanged(nameof(ShowPlainCrumb));
        OnPropertyChanged(nameof(PlainCrumbs));
        RaisePageArrows();
    }

    // ---- パンくずの帯の矢印（2026-11-27 ユーザー希望「パンくずリストのレイアウトが微妙に異なる矢印がないとか」）----
    // どの帯も、左に 戻る・進む・上へ、右に 最新の状態にする を同じ形で出す（使えないときは淡色）。
    // 上へは、1 つ前の区切りを押したのと同じ。戻る・進むは、前に見た画面へ（ShellViewModel.PageHistory）。最新の状態にするはフォルダー画面と、サイトの画面（開いているページ。2026-12-16）だけ。

    /// <summary>上へ（1 つ前の区切りへ）行けるか。</summary>
    public bool CanPageUp =>
        ShowGroupBar ? true
        : IsFolderMode ? CanGoUp
        : IsTagsPage ? true // いちばん上は設定の「タグ」
        : IsAuthorCardsPage ? AuthorGroup != AllAuthorsGroup
        : IsBackupPage || IsDuplicatesPage ? true // いちばん上はお手入れ（2026-12-16）
        : IsSettingsPage ? IsSearchingSettings || SettingsSection != SettingsSections[0]
        : PlainCrumbs.Count > 1;

    /// <summary>
    /// 戻る・進むを、その画面の中だけにする画面（2026-12-30 ユーザー希望「サイトだったら、サイトまでしか。即売会だったら即売までしか」）。
    /// サイトは開いているページの履歴、即売会は重ねて出しているもの（<see cref="SetInside"/>）だけを戻る。
    /// </summary>
    private bool StaysOnPage => IsComikePage || CollectPageName is SitesLabel or CreateSitesLabel;

    /// <summary>戻れるか（画面の中の 1 段・フォルダーの履歴・前に見た画面の順。前に見た画面がなければ、上へと同じ）。</summary>
    public bool CanPageBack => _inside is not null || (StaysOnPage ? ShowSiteAddress && SiteBrowser!.CanGoBack : HasPageBack || (IsFolderMode && !ShowGroupBar ? CanGoBack : CanPageUp));

    public bool CanPageForward => StaysOnPage ? ShowSiteAddress && SiteBrowser!.CanGoForward : IsFolderMode && CanGoForward || HasPageForward;

    public bool CanPageReload => ShowSiteAddress ? SiteBrowser!.CanReload : IsFolderMode;

    private const string AllDuplicatesKind = "すべて";

    [RelayCommand]
    private void PageUp()
    {
        if (ShowGroupBar)
            CloseGroup();
        else if (IsFolderMode)
            GoUp();
        else if (IsTagsPage && TagGroup != AllTagsGroup)
            SelectTagGroup(AllTagsGroup);
        else if (IsTagsPage)
            OpenTagSettings();
        else if (IsAuthorCardsPage)
            SelectAuthorGroup(AllAuthorsGroup);
        else if (IsBackupPage && BackupSection != BackupStatusSection)
            SelectBackupSection(BackupStatusSection);
        else if (IsBackupPage || IsDuplicatesPage && DuplicateCrumbText == AllDuplicatesKind)
            ShowCarePage(CareLabel);
        else if (IsDuplicatesPage)
            SetDuplicateKind(AllDuplicatesKind);
        else if (IsSettingsPage)
            SelectSettingsSection(IsSearchingSettings ? SettingsSection : SettingsSections[0]);
        else if (IsInSalvage)
            Recovery.GoUp(); // フォルダーを 1 つ上へ。いちばん上なら、カードへ
        else if (PlainCrumbs is { Count: > 1 } crumbs)
            GoToPageCrumb(crumbs[^2]);
        RaisePageArrows();
    }

    /// <summary>画面の中に重ねて出しているもの（即売会のサイトなど）と、その閉じ方。</summary>
    private (object Owner, Action Close)? _inside;

    /// <summary>重ねて出しているものを知らせる（なくなったら null）。「戻る」は、画面を移る前に、まずこれを閉じる。</summary>
    internal void SetInside(object owner, Action? close)
    {
        if (close is null && (_inside is null || !ReferenceEquals(_inside.Value.Owner, owner)))
            return;
        _inside = close is null ? null : (owner, close);
        RaisePageArrows();
    }

    [RelayCommand]
    private void PageBack()
    {
        if (_inside is { } inside)
            inside.Close();
        else if (StaysOnPage)
        {
            if (ShowSiteAddress && SiteBrowser!.CanGoBack)
                SiteBrowser.GoBack();
        }
        else if (IsFolderMode && !ShowGroupBar && CanGoBack)
            GoBack();
        else if (IsInsidePage)
            PageUp();
        else if (!MoveToPage(_activeTab.PagesBack, _activeTab.PagesForward) && (!IsFolderMode || ShowGroupBar))
            PageUp();
        RaisePageArrows();
    }

    [RelayCommand]
    private void PageForward()
    {
        if (StaysOnPage)
        {
            if (ShowSiteAddress)
                SiteBrowser!.GoForward();
        }
        else if (IsFolderMode && CanGoForward)
            GoForward();
        else
            MoveToPage(_activeTab.PagesForward, _activeTab.PagesBack);
        RaisePageArrows();
    }

    [RelayCommand]
    private void PageReload()
    {
        if (ShowSiteAddress)
            SiteBrowser!.Reload();
        else if (IsFolderMode)
            ReloadFolder();
    }

    private void RaisePageArrows()
    {
        OnPropertyChanged(nameof(CanPageUp));
        OnPropertyChanged(nameof(CanPageBack));
        OnPropertyChanged(nameof(CanPageForward));
        OnPropertyChanged(nameof(CanPageReload));
    }

    /// <summary>矢印の状態が変わりうる値（OnPropertyChanged から呼ぶ）。</summary>
    private static bool AffectsPageArrows(string? name) => name is nameof(SelectedNav) or nameof(Breadcrumbs) or nameof(GroupCrumbs) or nameof(ShowGroupBar)
        or nameof(TagGroup) or nameof(AuthorGroup) or nameof(BackupSection) or nameof(SettingsSection) or nameof(SettingsSearch) or nameof(DuplicateCrumbText)
        or nameof(Items) or nameof(IsInGroup) or nameof(CanGoBack) or nameof(CanGoForward) or nameof(CanGoUp);
}
