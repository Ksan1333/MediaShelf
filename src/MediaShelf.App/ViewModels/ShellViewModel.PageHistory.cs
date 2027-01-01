namespace MediaShelf.App.ViewModels;

// 2026-12-19 ユーザー希望「マウスの戻るボタンで画面が戻らないので、戻るようにしたい」:
// 画面（左の一覧の項目・作者・タグなど）を移るたびに、移る前の場所をタブごとに覚え、戻る・進むで行き来する。
public sealed partial class ShellViewModel
{
    private const int MaxPages = 50;

    /// <summary>戻る・進むで移っている間（覚えない）。</summary>
    private bool _returning;

    partial void OnSelectedNavChanging(NavItem oldValue, NavItem newValue)
    {
        if (oldValue is null || newValue is null || _switchingTab || _returning || oldValue.Label == newValue.Label)
            return; // 同じ名前は、一覧を作り直しただけ
        if (IsContentsOpen)
            CloseContents(); // 音声の画面は画面をすっかり覆うので、ほかの画面へ移ったらしまう
        _activeTab.PagesBack.Add(PlaceNow());
        if (_activeTab.PagesBack.Count > MaxPages)
            _activeTab.PagesBack.RemoveAt(0);
        _activeTab.PagesForward.Clear();
        if (newValue.IsFolderBrowser)
        {
            // フォルダー画面に入り直した: 前に見たフォルダーの履歴は、覚えた場所のほうにある。戻るは、来る前の画面へ
            _back.Clear();
            _forward.Clear();
        }
    }

    internal ScreenTab PlaceNow()
    {
        var place = new ScreenTab();
        CapturePlace(place);
        return place;
    }

    /// <summary>起動したときの画面の用意は、戻る先にしない。</summary>
    public void ForgetPages()
    {
        _activeTab.PagesBack.Clear();
        _activeTab.PagesForward.Clear();
        RaisePageArrows();
    }

    private bool HasPageBack => _activeTab.PagesBack.Exists(p => NavOf(p.NavLabel) is not null);

    private bool HasPageForward => _activeTab.PagesForward.Exists(p => NavOf(p.NavLabel) is not null);

    /// <summary>覚えた場所へ移る。なくなった画面（消したメディアなど）は飛ばす。移れなければ false。</summary>
    private bool MoveToPage(List<ScreenTab> from, List<ScreenTab> to)
    {
        while (from.Count > 0)
        {
            var place = from[^1];
            from.RemoveAt(from.Count - 1);
            if (NavOf(place.NavLabel) is null)
                continue;
            to.Add(PlaceNow());
            ApplyTabState(place);
            return true;
        }
        return false;
    }

    /// <summary>移った先を開けず、元の画面へ戻す（移ったことは覚えない）。</summary>
    private void ReturnTo(NavItem nav)
    {
        var pages = _activeTab.PagesBack;
        if (pages.Count > 0 && pages[^1].NavLabel == nav.Label)
            pages.RemoveAt(pages.Count - 1);
        _returning = true;
        try
        {
            SelectedNav = nav;
        }
        finally
        {
            _returning = false;
        }
    }

    /// <summary>今の画面の中に、戻れる段があるか（グループ・作者の絞り込み・設定の検索など）。あれば、画面を移る前に 1 段戻る。</summary>
    private bool IsInsidePage =>
        ShowGroupBar ? IsInGroup
        : IsTagsPage ? TagGroup != AllTagsGroup
        : IsAuthorCardsPage ? AuthorGroup != AllAuthorsGroup
        : IsBackupPage ? BackupSection != BackupStatusSection
        : IsDuplicatesPage ? DuplicateCrumbText != AllDuplicatesKind
        : IsSettingsPage ? IsSearchingSettings
        : IsInSalvage;
}
