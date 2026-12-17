using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- 最上段の検索と、操作の行の絞り込み（2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…だいぶすっきりすると思う」）----
// お気に入り・年齢区分・メディアの絞り込みの段は、ふだんは隠し、絞り込みのボタンで開く。絞り込んでいる間は、開いていなくても出す。
// 操作のアイコンは、1 つも使えない画面（サイト・ダウンロード・設定など）では出さない。出すときは、どの画面でも同じ位置。
public sealed partial class ShellViewModel
{
    /// <summary>検索欄の案内（「動画 を検索（Ctrl+F）」。ホームでは全部の作品から探す）。</summary>
    public string SearchHint => IsHomePage ? "ライブラリ全体を検索（Enter）"
        : IsAuthorView ? $"{AuthorViewName} の作品を検索{KeyNote("go.search")}"
        : IsTagView ? $"タグ「{TagViewName}」の作品を検索{KeyNote("go.search")}"
        : $"{PageTitleNav?.Label} を検索{KeyNote("go.search")}";

    /// <summary>絞り込みの段をボタンで開いている（この窓の間だけ覚える）。</summary>
    private bool _filterRowOpen;

    /// <summary>絞り込んでいるのに、ボタンで段を隠している（絞り込みを変えたら、また出す）。</summary>
    private bool _filterRowHidden;

    /// <summary>絞り込みの段のある画面か。</summary>
    public bool CanShowFilters => ShowGalleryFilterBar || IsTagsPage;

    private bool IsFiltering => IsTagsPage ? HasWorkFilter : HasActiveFilter;

    private bool ShowFilterRow => _filterRowOpen || (IsFiltering && !_filterRowHidden);

    /// <summary>一覧の絞り込みの段を出すか。</summary>
    public bool ShowGalleryFilterRow => ShowGalleryFilterBar && ShowFilterRow;

    /// <summary>タグ別の絞り込みの段を出すか。</summary>
    public bool ShowTagFilterRow => IsTagsPage && ShowFilterRow;

    /// <summary>絞り込みのボタンに印を付けるか（段が出ているか、絞り込んでいる）。</summary>
    public bool IsFilterLit => CanShowFilters && (ShowFilterRow || IsFiltering);

    /// <summary>絞り込みのボタン: 段を出す・隠す。絞り込んでいる間も隠せる（ボタンの印は残る）。</summary>
    [RelayCommand]
    private void ToggleFilterBar()
    {
        _filterRowOpen = !ShowFilterRow;
        _filterRowHidden = !_filterRowOpen;
        RaiseTopBar();
    }

    /// <summary>絞り込み〜詳細ペインのアイコンを出す画面か（その中で使えないものは、淡色で残す）。</summary>
    public bool ShowPageTools => CanShowFilters || IsGalleryPage;

    /// <summary>再走査（走査中は中止）を出す画面か。一覧では、使えないフォルダーでも薄く出しておく（フォルダーを移るたびに出たり消えたりしないように）。</summary>
    public bool ShowRescanTool => IsGalleryPage || IsHomePage || IsAuthorsPage || IsTagsPage;

    /// <summary>操作のアイコンを 1 つでも出すか（出さない画面では、パンくずを右端まで広げる）。</summary>
    public bool HasPageTools => ShowPageTools || ShowRescanTool || ShowArrivalParts || IsCreatePage;

    private void RaiseTopBar()
    {
        if (!IsFiltering)
            _filterRowHidden = false;
        OnPropertyChanged(nameof(SearchHint));
        OnPropertyChanged(nameof(CanShowFilters));
        OnPropertyChanged(nameof(ShowGalleryFilterRow));
        OnPropertyChanged(nameof(ShowTagFilterRow));
        OnPropertyChanged(nameof(IsFilterLit));
        OnPropertyChanged(nameof(ShowPageTools));
        OnPropertyChanged(nameof(ShowRescanTool));
        OnPropertyChanged(nameof(HasPageTools));
    }
}
