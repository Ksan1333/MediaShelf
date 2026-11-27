using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

// 左の一覧（サイドバー）を閉じる・開く（2026-11-13 ユーザー希望「サイドバーを閉じれるようにしてほしい」）。
// サイドバーのいちばん上の ≡ か Ctrl+B で切り替える。閉じたままかどうかは設定に残し、次に起動したときも同じにする。
// 2026-11-27 ユーザー希望「Youtubeみたいにしたい」: 閉じても ≡ の幅の列を残し、項目はアイコンだけ出す。下の段のツリーは画面の中（ShowInnerTree）に出す。
public sealed partial class ShellViewModel
{
    /// <summary>左の一覧を閉じている。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarToggleText), nameof(ShowInnerTree))]
    public partial bool IsSidebarCollapsed { get; set; }

    /// <summary>切り替えのボタンの説明。</summary>
    public string SidebarToggleText => IsSidebarCollapsed ? "サイドバーを開く (Ctrl+B)" : "サイドバーを閉じる (Ctrl+B)";

    partial void OnIsSidebarCollapsedChanged(bool value) => SaveSettings();

    /// <remarks>ギャラリーと並べている間（2026-11-22）はサイドバーを出さないので、切り替えない（つまみも隠している）。</remarks>
    [RelayCommand]
    private void ToggleSidebar()
    {
        if (!IsSplitShown)
            IsSidebarCollapsed = !IsSidebarCollapsed;
    }
}
