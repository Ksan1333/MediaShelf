namespace MediaShelf.App.ViewModels;

/// <summary>
/// 「ツール › スマホから見る」のページ（2026-11-30 ユーザー「スマホから見るはツールに組み込んで、別ウインドウで開かないように」）。
/// 中身は Remote/RemotePage（ShellView.xaml.cs が初めて開いたときに作る）。トレイの「設定を開く」・設定の「その他」からもここへ来る。
/// </summary>
public sealed partial class ShellViewModel
{
    public const string RemoteLabel = "スマホから見る";

    public bool IsRemotePage => SelectedNav?.IsRemote == true;

    /// <summary>このページを開く。</summary>
    public void OpenRemotePage() => SelectedNav = _nav.First(n => n.IsRemote);
}
