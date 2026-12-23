namespace MediaShelf.App.ViewModels;

// ---- 画面の背景の右クリック（2026-11-13 ユーザー希望「背景への右クリックメニューも同じにしてほしい」）----
// どの画面でも同じメニュー（ShellView の GalleryMenu）を出し、その画面で使えない項目だけ隠す。
// 表示（カードの大きさ）は一覧・タグ別・作者別、詳細（リスト）・並べ替え・グループは一覧だけ。再走査・ごみ箱を開くはどこでも。
public sealed partial class ShellViewModel
{
    /// <summary>背景のメニューに「表示」（カードの大きさ）を出すか。</summary>
    public bool BackgroundHasSizes => IsGalleryPage || IsTagsPage || IsAuthorCardsPage || IsCollectionsPage || IsRecommendPage;

    /// <summary>背景のメニューに「詳細（リスト）」「並べ替え」「グループで表示」を出すか（作品の一覧だけ）。</summary>
    public bool BackgroundHasListOptions => IsGalleryPage;

    /// <summary>背景のメニューの「表示」のチェック: 一覧は表示のしかた、カードだけの画面はカードの大きさ。</summary>
    public string BackgroundViewMode => IsGalleryPage ? ViewMode : CardSize.ToString();

    private void NotifyBackgroundMenu()
    {
        OnPropertyChanged(nameof(BackgroundHasSizes));
        OnPropertyChanged(nameof(BackgroundHasMediaSettings));
        OnPropertyChanged(nameof(BackgroundCanAddMedia));
        OnPropertyChanged(nameof(BackgroundHasHiddenMedia));
        OnPropertyChanged(nameof(BackgroundHasListOptions));
        OnPropertyChanged(nameof(BackgroundViewMode));
    }
}
