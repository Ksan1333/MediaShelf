using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>作品の一覧。カード・段組み・詳細・投稿・右の詳細ペイン・日付の列（ShellView の部品）。キー操作・日付の列は WorkListPane.*.cs。</summary>
public partial class WorkListPane : ShellPage
{
    public WorkListPane()
    {
        InitializeComponent();
        PrepareDateRail();
        PrepareMarquee();
    }

    /// <summary>新着の整理の右の欄: 窓が低いときは入れる先の行を減らして、選んだ作品の絵と、下の「確認済みにする」「ごみ箱へ」が隠れないようにする。</summary>
    private void OnInboxPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        const double row = 41, picture = 120; // 入れる先 1 行の高さ（間も入れて）と、絵に残す高さ
        if (DataContext is not ShellViewModel shell || InboxPane.Child is not FrameworkElement inside)
            return;
        var others = PaneActions.Margin.Top + PaneActions.Children.OfType<UIElement>().Where(c => c != PaneDestinationList).Sum(c => c.DesiredSize.Height);
        shell.PaneDestinationCount = Math.Clamp((int)((inside.ActualHeight - others - picture) / row), 1, ShellViewModel.PaneDestinationLimit);
    }

    /// <summary>v0.60.0: 詳細（リスト）の見出しと並べ替えの対応。ここにない列（作者・タグなど）は押しても並べ替えない。</summary>
    private static readonly (string Header, Services.SortBy Sort)[] SortableColumns =
        [("種類", Services.SortBy.Kind), ("名前", Services.SortBy.Name), ("日付", Services.SortBy.Date), ("容量", Services.SortBy.Size)];

    /// <summary>列の見出しを押した: その列で並べ替える（同じ列なら向きを逆に）。</summary>
    private void OnGridHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } || DataContext is not ShellViewModel shell)
            return;
        var name = HeaderName(column);
        foreach (var (header, sort) in SortableColumns)
        {
            if (header == name)
                shell.SortByHeaderCommand.Execute(sort);
        }
    }

    private static string HeaderName(GridViewColumn column) => (column.Header as string ?? "").TrimEnd(' ', '▲', '▼');

    /// <summary>
    /// 2026-11-13: リスト表示の幅に合わせて、タイトルとタグの列を広げ縮めする（前は幅が決まっていて、1280 幅でも右端の「扱い」が切れ、
    /// 広い窓では右が空いていた）。ほかの列の幅はそのまま。残りを タイトル 2：タグ 1 で分ける（最小 160 / 80）。
    /// </summary>
    private void OnWorkListSizeChanged(object sender, SizeChangedEventArgs e) => FitListColumns();

    /// <summary>狭いときに隠す列（隠す順）と、隠す前の幅。</summary>
    private readonly Dictionary<GridViewColumn, double> _shownWidths = [];

    private GridViewColumn[] OptionalColumns => [HandlingColumn, StateColumn, AgeColumn, SizeColumn];

    private void FitListColumns()
    {
        if (WorkListView.ActualWidth <= 0)
            return;
        var optional = OptionalColumns;
        foreach (var column in optional.Where(c => c.Width > 0))
            _shownWidths[column] = WidthOf(column);
        var fixedWidth = WorkGrid.Columns.Where(c => c != TitleColumn && !optional.Contains(c)).Sum(WidthOf);
        var available = WorkListView.ActualWidth - fixedWidth - SystemParameters.VerticalScrollBarWidth - 16; // 行の左右の余白とスクロールバー
        // 2026-11-13: 1024 幅では「年齢区分」「扱い」が切れて横にスクロールした。タイトルが最小の幅をとれないときは、扱い・状態・年齢区分・容量の順に隠す
        var shown = optional.ToList();
        while (shown.Count > 0 && available - shown.Sum(Remembered) < 240)
            shown.RemoveAt(0);
        foreach (var column in optional)
            column.Width = shown.Contains(column) ? Remembered(column) : 0;
        var rest = available - shown.Sum(Remembered);
        TitleColumn.Width = Math.Max(160, Math.Floor(rest)); // 2026-11-27: タグの列をなくしたので、残りはすべて名前

        static double WidthOf(GridViewColumn column) => column.ActualWidth > 0 ? column.ActualWidth : column.Width;
        double Remembered(GridViewColumn column) => _shownWidths.TryGetValue(column, out var width) ? width : WidthOf(column);
    }

    /// <summary>並べ替えている列の見出しに ▲（昇順）／▼（降順）を付ける。</summary>
    internal void UpdateSortHeaders(ShellViewModel shell)
    {
        foreach (var column in WorkGrid.Columns)
        {
            var name = HeaderName(column);
            var sorted = SortableColumns.Any(c => c.Header == name && c.Sort == shell.SortBy);
            column.Header = sorted ? $"{name} {(shell.SortDescending ? "▼" : "▲")}" : name;
        }
    }

    /// <summary>リスト表示で Ctrl / Shift による選択が変わったら、件数などを更新する。</summary>
    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        (DataContext as ShellViewModel)?.NotifyListSelectionChanged();

    /// <summary>リスト表示の単クリック（Ctrl / Shift なし）: カードと同じく並べて表示に入る。</summary>
    private void OnListClick(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.None && DataContext is ShellViewModel { SelectedItem: WorkRow row } shell
            && RowUnder(sender, e) is not null)
            shell.ClickCommand.Execute(row);
    }

    /// <summary>行のどこをダブルクリックしても開く。グループの見出しを続けて押しても、空いた所・スクロールバーを続けて押しても開かない。</summary>
    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && DataContext is ShellViewModel shell && RowUnder(sender, e) is { } item && shell.OpenItemCommand.CanExecute(item))
            shell.OpenItemCommand.Execute(item);
    }

    /// <summary>押した行の中身（グループの見出しも「入れ物」なので、行だけを見る）。</summary>
    private static object? RowUnder(object list, MouseButtonEventArgs e) =>
        e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement((ItemsControl)list, source) is ListViewItem row ? row.DataContext : null;

    /// <summary>
    /// カードを押したら検索欄からフォーカスを外し、キー操作を一覧で受けられるようにする。2026-11-24: 左のツリーにフォーカスが残っている・
    /// どこにもないとき（ツリーで選んだフォルダーではなく、押したカードを Ctrl+X・Ctrl+C の相手にする）も。
    /// </summary>
    private void OnGalleryMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase || !Gallery.IsKeyboardFocusWithin)
            Gallery.Focus();
    }

    /// <summary>カード一覧の幅に合わせて列数とカード幅を決める（ScrollViewer の余白とスクロールバー分を除く）。</summary>
    private void OnCardListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            // 左の余白 16 と、右のスクロールバー 16（最後のカードの右端が、上の操作の行の右端とそろう）
            shell.SetCardLayout(e.NewSize.Width - 32);
    }

    private bool _showMorePending;

    /// <summary>
    /// 一覧の少しずつの表示（v0.58.0）: 下の端まであと 1 画面ほどになったら、次のカードを足す。
    /// 足すのはレイアウトが済んでから（スクロールの通知の中で一覧を変えない）。
    /// </summary>
    private void OnGalleryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_showMorePending || e.OriginalSource is not ScrollViewer viewer || !ReferenceEquals(viewer.TemplatedParent, sender))
            return;
        if (viewer.ScrollableHeight - viewer.VerticalOffset > viewer.ViewportHeight)
            return;
        _showMorePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _showMorePending = false;
            if (DataContext is ShellViewModel shell && shell.ShowMoreCommand.CanExecute(null))
                shell.ShowMoreCommand.Execute(null);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // ドラッグは一覧とサイドバーのツリーにまたがるので、ShellView で受ける（ShellView.FolderTree.cs）
    private void OnWorkDragPress(object sender, MouseButtonEventArgs e)
    {
        if (!IsMarqueeArmed) // 囲み始めるところなら、行のドラッグにはしない
            ShellHost?.OnWorkDragPress(sender, e);
    }
    private void OnWorkDragRelease(object sender, MouseButtonEventArgs e) => ShellHost?.OnWorkDragRelease(sender, e);
    private void OnWorkDragMove(object sender, MouseEventArgs e) => ShellHost?.OnWorkDragMove(sender, e);
    private void OnGalleryDragOver(object sender, DragEventArgs e) => ShellHost?.OnGalleryDragOver(sender, e);
    private void OnGalleryDragLeave(object sender, DragEventArgs e) => ShellHost?.OnGalleryDragLeave(sender, e);
    private void OnGalleryDrop(object sender, DragEventArgs e) => ShellHost?.OnGalleryDrop(sender, e);

    /// <summary>動画カードのスクラブ（カードの見た目と同じ処理。ShellTemplates）。</summary>
    private void OnCardScrubMove(object sender, MouseEventArgs e) => ShellHost?.Templates.OnCardScrubMove(sender, e);
    private void OnCardScrubLeave(object sender, MouseEventArgs e) => ShellHost?.Templates.OnCardScrubLeave(sender, e);
}
