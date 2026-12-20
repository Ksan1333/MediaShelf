using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- 検索欄の案内と、絞り込み ----
// お気に入り・年齢区分・メディアは「フィルター」のメニュー（FilterMenu）で選ぶ。絞り込んでいる間だけ、今の条件を札で並べた段を出す。
public sealed partial class ShellViewModel
{
    /// <summary>検索欄の案内（「動画 を検索（Ctrl+F）」。ホームでは全部の作品から探す）。</summary>
    public string SearchHint => IsHomePage ? "ライブラリ全体を検索（Enter）"
        : IsAuthorView ? $"{AuthorViewName} の作品を検索{KeyNote("go.search")}"
        : IsCollectionView ? $"{CollectionViewName} の中を検索{KeyNote("go.search")}"
        : IsTagView ? $"タグ「{TagViewName}」の作品を検索{KeyNote("go.search")}"
        : $"{PageTitleNav?.Label} を検索{KeyNote("go.search")}";

    /// <summary>絞り込みのできる画面か（フォルダー画面は PC のファイルなので、できない）。</summary>
    public bool CanShowFilters => (ShowGalleryFilterBar && ShowWorkFilters) || IsTagsPage;

    private bool IsFiltering => IsTagsPage ? HasWorkFilter : HasActiveFilter;

    /// <summary>今の条件の段を出すか（絞り込んでいる間だけ）。印も同じときに付ける。</summary>
    public bool ShowFilterRow => CanShowFilters && IsFiltering;

    /// <summary>条件の段に、タグの札も出すか（タグの一覧は、お気に入り・年齢区分・メディアだけ）。</summary>
    public bool ShowTagChips => ShowFilterRow && !IsTagsPage;

    /// <summary>条件の段の「年齢区分」の札を外す。</summary>
    [RelayCommand]
    private void ClearAgeFilter() => ShowUnrated = ShowGeneral = ShowR15 = ShowR18 = true;

    /// <summary>条件の段の「メディア」の札を外す。</summary>
    [RelayCommand]
    private void ClearMediaFilter()
    {
        ClearMediaFilters();
        OnPropertyChanged(nameof(HasActiveFilter));
        ApplyFilter();
    }

    private void RaiseTopBar()
    {
        OnPropertyChanged(nameof(SearchHint));
        OnPropertyChanged(nameof(CanShowFilters));
        OnPropertyChanged(nameof(ShowFilterRow));
        OnPropertyChanged(nameof(ShowTagChips));
    }
}
