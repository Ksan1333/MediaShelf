using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Create;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Features;

namespace MediaShelf.App.Views;

// 設定の画面（v0.65.0）。目次（v1.0.2。前はタブ）と、メディアの行をドラッグして並べ替える（v0.65.0。2026-11-04 ユーザー希望「上矢印下矢印ではなくドラッグアンドドロップで並び替え出来るようにしたい」）。
// 取っ手（≡）をつかんで動かし、落とす位置に強調色の線を出す。
public partial class SettingsPage : ShellPage
{
    public SettingsPage() => InitializeComponent();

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

    // ---- 節の切り替えと検索（2026-12-16。前は 1 ページにつないで、目次でスクロールしていた）

    /// <summary>設定の「スマホから見る」の「開く」：ツール › スマホから見る のページへ（2026-11-30。前はサーバーの窓を出していた）。</summary>
    private void OnOpenRemoteSettings(object sender, RoutedEventArgs e) => (DataContext as ShellViewModel)?.OpenRemotePage();

    /// <summary>節の要素の名前（SettingsSections の並び）。</summary>
    private static readonly string[] SettingsSectionNames =
        ["SettingsSectionFeatures", "SettingsSectionMedia", "SettingsSectionView", "SettingsSectionKeyboard", "SettingsSectionCollect", "SettingsSectionCreate", "SettingsSectionWindows", "SettingsSectionData"];

    /// <summary>いま画面に出している節と検索の言葉。</summary>
    private (string Section, string Search)? _shownSettings;

    private (bool Collect, bool Create, bool AiTags) _shownFeatures;

    /// <summary>見せるまとまり。中身はあとから伸びるので、ユーザーが自分で動かすまで、その頭に合わせ続ける。</summary>
    private string? _settingsPlace;

    private bool _flashSettingsPlace;

    /// <summary>選んだ節だけを出す。検索しているときは、どの節も、当たった項目だけを出す。</summary>
    /// <returns>出すものを変えたか。</returns>
    internal bool Update(ShellViewModel shell)
    {
        var features = (shell.IsFeatureOn(Feature.Collect), shell.IsFeatureOn(Feature.Create), shell.IsFeatureOn(Feature.AiTags));
        if (_shownSettings == (shell.SettingsSection, shell.SettingsSearch) && _shownFeatures == features)
            return false;
        if (_shownSettings is null && ShellHost?.TakeSettingsPlace() is { } wanted)
            (_settingsPlace, _flashSettingsPlace) = (wanted, true); // この画面を作る前に選ばれていたまとまり
        _shownSettings = (shell.SettingsSection, shell.SettingsSearch);
        _shownFeatures = features;
        var matches = shell.SettingsMatcher();
        var collects = shell.IsFeatureOn(Feature.Collect);
        var creates = shell.IsFeatureOn(Feature.Create);
        CollectSettingsHost.Visibility = collects ? Visibility.Visible : Visibility.Collapsed; // 新刊・題名は、集めるを切っていても出す
        if (collects && (matches is not null || shell.SettingsSection == ShellViewModel.CollectSettings))
            ShowCollectSettings(shell); // 集めるの設定は、見るときに作る
        if (creates && (matches is not null || shell.SettingsSection == ShellViewModel.CreateSection))
            ShowCreateSettings(shell);
        if (matches is not null || shell.SettingsSection == ShellViewModel.FeatureSettings)
        {
            _ = shell.LoadRecordsTextAsync();
            _ = shell.RefreshContentIndexStateAsync();
        }
        var any = false;
        for (var i = 0; i < SettingsSectionNames.Length; i++)
        {
            var (name, element) = (ShellViewModel.SettingsSections[i], Part(SettingsSectionNames[i]));
            var filter = matches is null || matches(name) ? null : matches;
            bool shown;
            if (name == ShellViewModel.KeyboardSection)
            {
                shell.ShortcutSearch = filter is null ? "" : shell.SettingsSearch; // キーの一覧は、操作の名前とキーで絞り込む
                shown = filter is null || shell.ShortcutGroups.Count > 0;
            }
            else
            {
                shown = SettingsSearch.Filter(element, filter) || filter is null;
            }
            shown &= creates || name != ShellViewModel.CreateSection;
            element.Visibility = shown && (matches is not null || name == shell.SettingsSection) ? Visibility.Visible : Visibility.Collapsed;
            any |= element.Visibility == Visibility.Visible;
        }
        Part("SettingsNotFound").Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        SettingsScroll.ScrollToTop();
        return true;
    }

    /// <summary>ツリー・帯・ほかの画面から、節かその中のまとまりを選んだ。</summary>
    internal void Show(string place)
    {
        _settingsPlace = place;
        _flashSettingsPlace = true;
        if (DataContext is ShellViewModel shell)
            Update(shell);
        if (SettingsGroupOf(place) is { } wanted)
            wanted.Visibility = Visibility.Visible; // ほかの画面から名指しで開いたときは、ふだん隠しているまとまりも出す
        SettingsScroll.ScrollToTop();
        SettingsColumn.InvalidateArrange(); // 同じ節をもう一度選んだときも、並べ終わりの知らせを出す
    }

    private void OnSettingsLayoutUpdated(object? sender, EventArgs e)
    {
        if (DataContext is not ShellViewModel { IsSettingsPage: true } shell || Update(shell)) // 出すものを変えたら、並べ直しが終わってもう一度来る
            return;
        if (_settingsPlace is not { } place || SettingsScroll.ViewportHeight <= 0 || SettingsGroupOf(place) is not { ActualHeight: > 0 } group)
            return;
        var offset = Math.Min(Math.Max(0, group.TranslatePoint(default, SettingsColumn).Y - 12), SettingsScroll.ScrollableHeight);
        if (Math.Abs(offset - SettingsScroll.VerticalOffset) >= 1)
            SettingsScroll.ScrollToVerticalOffset(offset);
        if (_flashSettingsPlace)
            Flash(group); // 広い窓では列に分かれるので、どこかを一瞬薄くして示す
        _flashSettingsPlace = false;
    }

    /// <summary>ユーザーが自分で動かし始めた（ホイール・つまみ・キー）: 選んだまとまりに合わせるのをやめる。</summary>
    private void OnSettingsUserScroll(object sender, RoutedEventArgs e) => _settingsPlace = null;

    private FrameworkElement? SettingsGroupOf(string place) => place switch
    {
        "新着の整理" => Part("SettingsGroupInbox"),
        "タグ" => Part("SettingsGroupTag"),
        "削除" => Part("SettingsGroupDelete"),
        ShellViewModel.ExtensionSettings => (CollectSettingsHost.Content as MediaShelf.App.Collect.SettingsPanel)?.ExtensionGroup,
        _ => null,
    };

    private FrameworkElement Part(string name) => (FrameworkElement)FindName(name);

    /// <summary>設定の「集める」の節。引き継いだあと、初めて設定を開いたときに作る（引き継ぐ前は案内だけ）。</summary>
    internal void ShowCollectSettings(ShellViewModel shell)
    {
        if (CollectSettingsHost.Content is not null)
            return;
        if (shell.DataDirectory.Length == 0 || shell.IsDetachedWindow)
        {
            // 2026-11-23: 説明だけの空の節にしない（見本の画面・別のウィンドウでは設定を読み書きしない）
            CollectSettingsEmpty.Text = shell.IsDetachedWindow ? "集めるの設定は、最初のウィンドウの設定で変えられます。" : "この画面では集めるの設定を読み込んでいません。";
            CollectSettingsEmpty.Visibility = Visibility.Visible;
            return;
        }
        var panel = MediaShelf.App.Collect.CollectView.CreateSettings(shell, shell.DataDirectory, () => ShellHost?.RefreshCollectFolders());
        if (panel is not null)
        {
            // 2026-12-06: YouTube のログイン（ボット判定の対策）。集めるの画面で Google のログインのページを開く
            panel.OpenInBrowser = url =>
            {
                shell.ShowNavPage(ShellViewModel.SitesLabel);
                ShellHost?.OpenCollectLogin(url);
            };
            panel.ApplyExtensions = () => ShellHost?.ApplyExtensionsAsync() ?? Task.FromResult(MediaShelf.App.Collect.ExtensionStart.WhenOpened);
            panel.OpenExtensionPage = extension => ShellHost?.OpenExtensionPageAsync(shell, extension) ?? Task.CompletedTask;
        }
        CollectSettingsHost.Content = panel;
        CollectSettingsEmpty.Visibility = panel is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool _createSettingsReady;

    /// <summary>設定の「作る」の節。生成の記録がまだないうちに作ったものは、用意ができたら作り直す。</summary>
    private void ShowCreateSettings(ShellViewModel shell)
    {
        if (shell.Create is not { } hub || CreateSettingsHost.Children.Count > 0 && _createSettingsReady == hub.IsReady)
            return;
        _createSettingsReady = hub.IsReady;
        CreateSettingsHost.Children.Clear();
        if (!CreateSettingsHost.Resources.Contains("Field"))
            CreateSettingsHost.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Create/CreateParts.xaml", UriKind.Relative) });
        foreach (var group in new CreateSettings(CreateSettingsHost, shell, hub).Groups)
            CreateSettingsHost.Children.Add(group);
    }
}
