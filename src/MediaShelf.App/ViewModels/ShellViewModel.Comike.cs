using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「ツール › コミケモード」のページ（2026-12-15 ユーザー希望「できればコミケモードが欲しいんだ。ツールあたりに」）。
/// 中身は Collect/ComikePage（作者の登録・サイトのログインを使うので、集めるの画面と一緒に作る。ShellView.xaml.cs が初めて開いたときに出す）。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string ComikeLabel = "コミケモード";

    public bool IsComikePage => SelectedNav?.IsComike == true;

    /// <summary>サークルの一覧をサイドバーの下の段に出す（作者別の作者の一覧と同じ）。</summary>
    public bool SidebarShowsComikeList => IsComikePage;

    /// <summary>左下に出す数（お気に入りと保存したカット）。</summary>
    [ObservableProperty]
    public partial string ComikeCountText { get; set; } = "";
}
