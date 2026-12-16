using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Collect.Creators;

/// <summary>作者のページを見ている間の、サイドバーの作者の一覧（2026-12-16）。棚（<see cref="CreatorBook.Shown"/>）と同じ並び。</summary>
internal sealed partial class CreatorList : UserControl
{
    private readonly ShellViewModel shell;
    private readonly CreatorDesk desk;
    private bool isFilling;

    public CreatorList(ShellViewModel shell, CreatorDesk desk)
    {
        (this.shell, this.desk) = (shell, desk);
        InitializeComponent();
        desk.Arranged += _ => Fill();
        shell.PropertyChanged += OnShellChanged;
        People.SizeChanged += OnPeopleResized;
        Fill();
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.AuthorPage) && shell.AuthorPage is not null)
            SelectCurrent();
    }

    private void Fill()
    {
        isFilling = true;
        People.ItemsSource = desk.Book.Shown;
        isFilling = false;
        SelectCurrent();
    }

    /// <summary>今見ている人を選んだ形にして、見えるところまで動かす（絞り込みで一覧にいなければ、選ばない）。</summary>
    private void SelectCurrent()
    {
        var current = shell.IsAuthorView ? desk.Book.FindByName(shell.AuthorViewName) : null;
        isFilling = true;
        People.SelectedItem = current is not null && desk.Book.Shown.Contains(current) ? current : null;
        isFilling = false;
        // ScrollIntoView は、その場で窓の全部を並べ直す。ここはページを切り替えている途中（作品の一覧がまだ前の形）なので、
        // すぐに動かすと、すぐ捨てる画面を 1 回余分に並べて、開くのが 0.1〜0.2 秒遅くなる（2026-12-16 実データの写しで測った）。並べ終わってから動かす
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, BringCurrent);
    }

    private void BringCurrent()
    {
        if (People.SelectedItem is { } shown)
            People.ScrollIntoView(shown);
    }

    /// <summary>
    /// 一覧の高さが初めて決まったとき（その前に動かしても効かない）と、下のタブの欄が増えるなどで低くなったときに、今の人が隠れないようにする
    /// （自分でほかの所へ動かしているときは、動かさない）。
    /// </summary>
    private void OnPeopleResized(object sender, SizeChangedEventArgs e)
    {
        if (e.PreviousSize.Height == 0)
        {
            BringCurrent();
            return;
        }
        if (e.NewSize.Height >= e.PreviousSize.Height || People.SelectedItem is not { } shown
            || People.ItemContainerGenerator.ContainerFromItem(shown) is not ListBoxItem row)
            return;
        var top = row.TranslatePoint(default, People).Y;
        if (top > -row.ActualHeight && top < e.PreviousSize.Height)
            BringCurrent();
    }

    private void OnPicked(object sender, SelectionChangedEventArgs e)
    {
        if (!isFilling && People.SelectedItem is ArtistRow row)
            desk.Open(row);
    }

    private static ListBoxItem? ItemAt(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListBoxItem item)
                return item;
        }
        return null;
    }

    private void OnRightDown(object sender, MouseButtonEventArgs e) => e.Handled = true; // 右クリックでは、ページを移らない

    private void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (ItemAt(e.OriginalSource) is { DataContext: ArtistRow row } item)
            desk.MenuFor(row, item).IsOpen = true;
    }

    /// <summary>真ん中のボタン: 新しいタブで開く。</summary>
    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || ItemAt(e.OriginalSource) is not { DataContext: ArtistRow row })
            return;
        e.Handled = true;
        desk.OpenInNewTab(row);
    }
}
