using CommunityToolkit.Mvvm.ComponentModel;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「イベント › 即売会」のページ（2026-12-15 ユーザー希望「できればコミケモードが欲しいんだ。ツールあたりに」）。
/// 中身は Collect/ComikePage（作者の登録・サイトのログインを使うので、集めるの画面と一緒に作る。ShellView.xaml.cs が初めて開いたときに出す）。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string ComikeLabel = "即売会", EventSection = "イベント";

    public bool IsComikePage => SelectedNav?.IsComike == true;

    /// <summary>左下に出す数（お気に入りと保存したカット）。</summary>
    [ObservableProperty]
    public partial string ComikeCountText { get; set; } = "";
}
