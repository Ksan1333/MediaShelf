using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// ---- 最上段の検索と、操作の行の絞り込み（2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…だいぶすっきりすると思う」）----
// お気に入り・年齢区分・メディアの絞り込みの段は、ふだんは隠し、絞り込みのボタンで開く（絞り込んでいる間は、いつも出す）。
public sealed partial class ShellViewModel
{
    /// <summary>検索欄の案内（「動画 を検索（Ctrl+F）」）。</summary>
    public string SearchHint => $"{PageTitleNav?.Label} を検索（Ctrl+F）";

    /// <summary>絞り込みの段を開いている（この窓の間だけ覚える）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterLit))]
    public partial bool IsFilterBarOpen { get; set; }

    /// <summary>絞り込みの段のある画面か（ない画面ではボタンを淡色にする）。</summary>
    public bool CanShowFilters => ShowGalleryFilterBar || IsTagsPage;

    /// <summary>絞り込みのボタンに印を付けるか（開いているか、絞り込んでいる）。</summary>
    public bool IsFilterLit => CanShowFilters && (IsFilterBarOpen || (IsTagsPage ? HasWorkFilter : HasActiveFilter));

    [RelayCommand]
    private void ToggleFilterBar() => IsFilterBarOpen = !IsFilterBarOpen;

    private void RaiseTopBar()
    {
        OnPropertyChanged(nameof(SearchHint));
        OnPropertyChanged(nameof(CanShowFilters));
        OnPropertyChanged(nameof(IsFilterLit));
    }
}
