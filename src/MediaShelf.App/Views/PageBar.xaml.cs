namespace MediaShelf.App.Views;

/// <summary>画面の上の段のうち、その画面だけのもの。絞り込み・コミケモードの検索の段・新着の整理のタブと帯（ShellView の部品）。</summary>
public partial class PageBar : ShellPage
{
    public PageBar() => InitializeComponent();

    /// <summary>条件の札は、いつも「選んでいる」色にする（FilterButton は Tag が true のとき色を付ける）。</summary>
    public static object On { get; } = true;

    /// <summary>入れる先を探す欄: Enter でいちばん上の先へ移し、Esc で言葉を消す。遅らせている文字の反映を待たずに行う（前の言葉の先へ移さない）。</summary>
    private void OnDestinationSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Escape) || DataContext is not ViewModels.ShellViewModel shell)
            return;
        System.Windows.Data.BindingOperations.GetBindingExpression(DestinationSearchBox, System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        if (e.Key == System.Windows.Input.Key.Escape)
            shell.ClearDestinationQueryCommand.Execute(null);
        else if (!e.IsRepeat)
            shell.MoveToFirstResultCommand.Execute(null);
        e.Handled = true;
    }
}
