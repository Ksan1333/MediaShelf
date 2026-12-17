namespace MediaShelf.App.Views;

/// <summary>画面の上の段のうち、その画面だけのもの。絞り込み・コミケモードの検索の段・新着の整理のタブと帯（ShellView の部品）。</summary>
public partial class PageBar : ShellPage
{
    public PageBar() => InitializeComponent();

    /// <summary>条件の札は、いつも「選んでいる」色にする（FilterButton は Tag が true のとき色を付ける）。</summary>
    public static object On { get; } = true;
}
