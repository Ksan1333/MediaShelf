using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 設定の画面（v0.65.0）。目次（v1.0.2。前はタブ）と、メディアの行をドラッグして並べ替える（v0.65.0。2026-11-04 ユーザー希望「上矢印下矢印ではなくドラッグアンドドロップで並び替え出来るようにしたい」）。
// 取っ手（≡）をつかんで動かし、落とす位置に強調色の線を出す。
public partial class ShellView
{
    private Point? _mediaDragStart;
    private MediaRow? _mediaDragRow;

    private void OnMediaGripDown(object sender, MouseButtonEventArgs e)
    {
        _mediaDragRow = (sender as FrameworkElement)?.DataContext as MediaRow;
        _mediaDragStart = _mediaDragRow is null ? null : e.GetPosition(MediaList);
        e.Handled = _mediaDragRow is not null;
    }

    private void OnMediaGripMove(object sender, MouseEventArgs e)
    {
        if (_mediaDragStart is not { } start || _mediaDragRow is not { } row || e.LeftButton != MouseButtonState.Pressed)
            return;
        var delta = e.GetPosition(MediaList) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _mediaDragStart = null;
        try
        {
            DragDrop.DoDragDrop(MediaList, new DataObject(typeof(MediaRow), row), DragDropEffects.Move);
        }
        finally
        {
            _mediaDragRow = null;
            MediaDropLine.Visibility = Visibility.Collapsed;
        }
    }

    private void OnMediaGripUp(object sender, MouseButtonEventArgs e)
    {
        _mediaDragStart = null;
        _mediaDragRow = null;
    }

    private void OnMediaDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.Data.GetDataPresent(typeof(MediaRow)))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        var (_, lineY) = MediaGapAt(e.GetPosition(MediaList).Y);
        MediaDropLine.Margin = new Thickness(0, Math.Max(0, lineY - 1), 0, 0);
        MediaDropLine.Visibility = Visibility.Visible;
    }

    private void OnMediaDragLeave(object sender, DragEventArgs e) => MediaDropLine.Visibility = Visibility.Collapsed;

    private void OnMediaDrop(object sender, DragEventArgs e)
    {
        MediaDropLine.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(typeof(MediaRow)) is not MediaRow row || DataContext is not ShellViewModel shell)
            return;
        var from = shell.MediaRows.ToList().FindIndex(r => r.Media.Id == row.Media.Id);
        if (from < 0)
            return;
        var (gap, _) = MediaGapAt(e.GetPosition(MediaList).Y);
        shell.MoveMediaTo(row.Media.Id, ShellViewModel.DropIndex(from, gap));
        e.Handled = true;
    }

    /// <summary>マウスの高さから、落とす隙間（0 = 先頭の前、行数 = 最後の後ろ）と線を引く高さを求める。</summary>
    private (int Gap, double LineY) MediaGapAt(double y)
    {
        var count = MediaList.Items.Count;
        var lastBottom = 0.0;
        for (var i = 0; i < count; i++)
        {
            if (MediaList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement item || !item.IsVisible)
                continue;
            var top = item.TransformToAncestor(MediaList).Transform(new Point(0, 0)).Y;
            if (y < top + item.ActualHeight / 2)
                return (i, top);
            lastBottom = top + item.ActualHeight;
        }
        return (count, lastBottom);
    }

    /// <summary>行をダブルクリックしても設定を開く・畳む。チェック・ボタン・開いた設定の中は除く。</summary>
    private void OnMediaRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || e.OriginalSource is not DependencyObject source || IsInside<System.Windows.Controls.Primitives.ButtonBase>(source)
            || IsInside<MediaEditor>(source))
            return;
        if ((sender as FrameworkElement)?.DataContext is MediaRow row && DataContext is ShellViewModel shell)
        {
            shell.ToggleMediaEditorCommand.Execute(row);
            e.Handled = true;
        }
    }

    private static bool IsInside<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T)
                return true;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    // ---- 設定の目次（v1.0.2。タブをやめて 1 ページ）

    /// <summary>スクロールに合わせて目次の印を動かしている間（そのときは節へスクロールしない）。</summary>
    /// <summary>設定の「スマホから見る を開く」：ツール › スマホから見る のページへ（2026-11-30。前はサーバーの窓を出していた）。</summary>
    private void OnOpenRemoteSettings(object sender, RoutedEventArgs e) => (DataContext as ShellViewModel)?.OpenRemotePage();

    private bool _syncingSettingsToc;

    /// <summary>目次で選んだ節。中身の配置が落ち着くまで、その節の頭に合わせ続ける（ユーザーがスクロールしたらやめる）。</summary>
    private string? _settingsSettleSection;

    private FrameworkElement? SettingsSectionElement(string? section) => section switch
    {
        "メディア" => SettingsPart("SettingsSectionMedia"),
        "新着の整理" => SettingsPart("SettingsSectionInbox"),
        "表示" => SettingsPart("SettingsSectionView"),
        ShellViewModel.KeyboardSection => SettingsPart("SettingsSectionKeyboard"),
        "タグ" => SettingsPart("SettingsSectionTag"),
        "削除" => SettingsPart("SettingsSectionDelete"),
        "集める" => SettingsPart("SettingsSectionCollect"),
        "データ" => SettingsPart("SettingsSectionData"),
        "その他" => SettingsPart("SettingsSectionOther"),
        _ => null,
    };

    /// <summary>
    /// ツリー・帯で選んだ（またはほかから節が変わった）: その節の頭へスクロールする。
    /// スクロールに合わせて印を動かしている間（つまみをドラッグ中にツリーの選択が変わったときも）は送らない。
    /// </summary>
    private void ScrollToSettingsSection(string section)
    {
        if (_syncingSettingsToc)
            return;
        _settingsSettleSection = section;
        SettleSettingsScroll();
    }

    /// <summary>
    /// ツリー・帯で節を選んだ: その節へ送る。広い窓で節を列に分けているときは、選んだ節が画面の上に来るとは限らないので、
    /// バックアップと同じように一瞬薄くして、どこかを示す（2026-12-15）。
    /// </summary>
    private void ShowSettingsSection(string section)
    {
        ScrollToSettingsSection(section);
        if (!_syncingSettingsToc && PageColumns.GetIsWide(SettingsColumn) && SettingsSectionElement(section) is { } element)
            Flash(element);
    }

    /// <summary>選んだ節の頭のスクロール位置（いちばん下より先には行かない）。まだ配置されていなければ null。</summary>
    private double? SettingsSectionOffset(string section)
    {
        if (SettingsSectionElement(section) is not { ActualHeight: > 0 } element || SettingsScroll.ViewportHeight <= 0)
            return null;
        if (section == ShellViewModel.SettingsSections[0])
            return 0;
        var top = element.TransformToAncestor(SettingsColumn).Transform(new Point(0, 0)).Y;
        return Math.Max(0, Math.Min(top, SettingsColumn.ActualHeight + SettingsColumn.Margin.Bottom - SettingsScroll.ViewportHeight));
    }

    private void SettleSettingsScroll()
    {
        if (!IsBuilt(SettingsHost))
            return; // 設定をまだ開いていない（開いて並べ終わったときに合わせる。OnSettingsLayoutUpdated）
        if (_settingsSettleSection is { } section && SettingsSectionOffset(section) is { } offset && Math.Abs(offset - SettingsScroll.VerticalOffset) >= 1)
            SettingsScroll.ScrollToVerticalOffset(offset);
    }

    private void OnSettingsLayoutUpdated(object? sender, EventArgs e) => SettleSettingsScroll();

    /// <summary>ユーザーが自分でスクロールし始めた（ホイール・つまみ・キー）: 選んだ節に合わせるのをやめる。</summary>
    private void OnSettingsUserScroll(object sender, RoutedEventArgs e) => _settingsSettleSection = null;

    /// <summary>スクロールしたら、見えている節を目次で選ぶ（いちばん下まで来たら最後の節）。</summary>
    private void OnSettingsScrolled(object sender, ScrollChangedEventArgs e)
    {
        // 中身の大きさが変わっただけ（VerticalChange が 0）のときは何もしない
        if (e.VerticalChange == 0 || DataContext is not ShellViewModel shell)
            return;
        // 目次で選んだ節へ合わせている間は、選んだ節のまま（ユーザーがホイール・つまみ・キーで動かしたら OnSettingsUserScroll でやめる）
        if (_settingsSettleSection is not null)
            return;
        var current = ShellViewModel.SettingsSections[0];
        var atEnd = SettingsScroll.ScrollableHeight > 0 && SettingsScroll.VerticalOffset >= SettingsScroll.ScrollableHeight - 1;
        // 見えている上端にかかっている節。列に分けているときは、そのうちいちばん下で始まるもの（同じ高さなら左の列）
        var line = SettingsScroll.VerticalOffset + 40;
        var nearest = double.NegativeInfinity;
        foreach (var section in ShellViewModel.SettingsSections)
        {
            if (SettingsSectionElement(section)?.Parent is not Border { ActualHeight: > 0 } box) // 節の枠（次の節までの余白も、その節とする）
                continue;
            var top = box.TransformToAncestor(SettingsColumn).Transform(new Point(0, 0)).Y;
            if (top + box.ActualHeight + box.Margin.Bottom <= line)
                continue; // もう上に隠れた
            if (atEnd && section == ShellViewModel.SettingsSections[^1])
                current = section;
            else if (top <= line && top > nearest)
                (nearest, current) = (top, section);
        }
        if (shell.SettingsSection == current)
            return;
        _syncingSettingsToc = true;
        try { shell.SettingsSection = current; }
        finally { _syncingSettingsToc = false; }
    }
}
