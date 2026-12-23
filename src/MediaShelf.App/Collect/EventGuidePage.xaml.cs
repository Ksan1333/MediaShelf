using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>左の目次と、右の見出しの 1 行。</summary>
/// <param name="CanPick">選べるか（分け方の見出しは選べない）。</param>
/// <param name="IsFaint">探しているときの、言葉のないページ。</param>
internal sealed record GuideNavRow(string Label, string Note, string? Hint, object? Target, bool CanPick = true, bool IsFaint = false);

/// <summary>「イベント › お役立ち情報」の画面。目次も本文も保存したファイルから出す（つながらなくても読める）。サイトを読むのは「読み直す」を押したときだけ。</summary>
public sealed partial class EventGuidePage : UserControl
{
    /// <summary>右の見出しを出す幅。</summary>
    private const double WideWidth = 1120;

    private readonly ShellViewModel shell;
    private readonly Action<string> openUrl;
    private readonly Func<IGuideBrowser?> createBrowser;
    private readonly DispatcherTimer searchTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly HashSet<GuideBlock> opened = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, Task<ImageSource?>> pictures = [];
    private Dictionary<string, GuidePage> pages = [];
    private GuideIndex index = GuideIndex.Empty;
    private CancellationTokenSource? reading;
    private (int Done, int Total) progress;
    private int noPictures;
    private string? current;
    private bool filling;
    private int version;
    private Point? grabbed;
    private bool dragged;

    /// <param name="openUrl">ガイドの外のページを開く。</param>
    /// <param name="createBrowser">サイトを読むブラウザー（使えなければ null）。</param>
    internal EventGuidePage(ShellViewModel shell, Action<string> openUrl, Func<IGuideBrowser?> createBrowser)
    {
        (this.shell, this.openUrl, this.createBrowser) = (shell, openUrl, createBrowser);
        InitializeComponent();
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); Fill(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && LargePane.Visibility == Visibility.Visible)
            {
                CloseLarge();
                e.Handled = true;
            }
        };
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShellViewModel.IsEventGuidePage))
                return;
            if (shell.IsEventGuidePage) _ = ReloadAsync();
            else Leave();
        };
        _ = ReloadAsync();
    }

    /// <summary>検索欄を、画面の上の検索バーの場所へ移す。</summary>
    internal void PlaceParts(ContentControl boxHost)
    {
        if (ReferenceEquals(boxHost.Content, SearchBox))
            return;
        SearchBox.SetResourceReference(StyleProperty, "BarSearch");
        SearchBox.Margin = new Thickness(0);
        (SearchBox.Parent as Panel)?.Children.Remove(SearchBox);
        boxHost.Content = SearchBox;
    }

    /// <summary>画面を離れた: 本文と絵を手放す。読んでいる途中なら、やめる（ブラウザーは、見えていないと眠る）。</summary>
    private void Leave()
    {
        reading?.Cancel();
        CloseLarge();
        version++;
        (pages, List.ItemsSource) = ([], null);
        pictures.Clear();
        opened.Clear();
    }

    /// <summary>目次と本文を、保存したファイルから読み直す。</summary>
    internal async Task ReloadAsync()
    {
        var mine = ++version;
        if (shell.EventGuide is not { } files)
            return;
        var (list, read, without) = await Task.Run(() =>
        {
            var saved = files.Load();
            var all = saved.Pages.Select(p => files.LoadPage(p.Slug)).OfType<GuidePage>().ToDictionary(p => p.Slug);
            var urls = all.Values.SelectMany(p => EventGuideFinder.PicturesOf(p.Blocks)).Distinct().ToList();
            // 一部だけないのは、元のサイトから消えた絵。1 枚もなければ、まだ取っていない
            return (saved, all, urls.Exists(u => File.Exists(files.PicturePath(EventGuideFiles.PictureName(u)))) ? 0 : urls.Count);
        });
        if (mine != version || !shell.IsEventGuidePage)
            return;
        (index, pages, noPictures) = (list, read, without);
        shell.ShowEventGuideCount(index);
        if (current is null || !pages.ContainsKey(current))
            current = index.Pages.FirstOrDefault(p => pages.ContainsKey(p.Slug))?.Slug;
        Fill();
        ShowProgress();
    }

    private string[] Words => GuideSearch.WordsOf(SearchBox.Text);

    private void Fill()
    {
        var words = Words;
        var found = new Dictionary<string, (List<GuideBlock> Blocks, int Count)>();
        foreach (var (slug, page) in pages)
            found[slug] = words.Length == 0 ? ([.. page.Blocks], 0) : (GuideSearch.Filter(page.Blocks, words, out var count), count);
        // 探していて、今のページになければ、見つかったページを出す
        if (words.Length > 0 && current is not null && found.GetValueOrDefault(current).Count == 0 && index.Pages.FirstOrDefault(p => found.GetValueOrDefault(p.Slug).Count > 0) is { } hit)
            current = hit.Slug;

        filling = true;
        var rows = new List<GuideNavRow>();
        foreach (var entry in index.Pages.Where(p => pages.ContainsKey(p.Slug)).OrderBy(p => p.IsOld))
        {
            if (entry.IsOld && !rows.Exists(r => !r.CanPick))
                rows.Add(new("前の回・読みもの", "", null, null, CanPick: false));
            var count = found[entry.Slug].Count;
            rows.Add(new(entry.Label, words.Length > 0 ? count > 0 ? $"{count:N0}" : "" : entry.Updated is { } at ? $"{at.LocalDateTime:M/d}" : "", entry.Title, entry.Slug, IsFaint: words.Length > 0 && count == 0));
        }
        Nav.ItemsSource = rows;
        Nav.SelectedItem = rows.Find(r => (string?)r.Target == current);
        filling = false;
        ShowPage(current is not null && found.TryGetValue(current, out var now) ? now.Blocks : [], words);
    }

    private void ShowPage(List<GuideBlock> blocks, string[] words)
    {
        var page = current is null ? null : pages.GetValueOrDefault(current);
        TitleText.Text = page?.Title ?? "";
        MetaText.Text = page is null ? "" : string.Join("　", new[] { EventGuideFinder.SiteName, page.Updated is { } at ? $"{at.LocalDateTime:M/d H:mm} 更新" : "", Age() }.Where(t => t.Length > 0));
        GuideBlockView.SetLook(List, new GuideLook(OpenLink, PictureAsync, ShowLarge, opened, words));
        List.ItemsSource = blocks;
        if (blocks.Count > 0)
            List.ScrollIntoView(blocks[0]);
        NothingText.Text = page is not null && blocks.Count == 0 ? $"「{SearchBox.Text.Trim()}」は、どのページにもありません。" : "";
        NothingText.Visibility = NothingText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Headings.ItemsSource = blocks.Where(b => b is { Kind: GuideKinds.Heading, Level: 2 }).Select(b => new GuideNavRow(b.Text, "", b.Text, b)).ToList();
        ShowHeadings();
    }

    /// <summary>この PC に入れてから日がたっていれば、読み直すよう促す（会期の前は、サイトが 1 日に何回も書き換わる）。</summary>
    private string Age() => index.CheckedAt is { } at && (DateTimeOffset.Now - at).TotalHours is var hours && hours >= 24 ? $"この PC の内容は {(int)(hours / 24)} 日前のものです" : "";

    private void OnGridSizeChanged(object sender, SizeChangedEventArgs e) => ShowHeadings();

    private void ShowHeadings()
    {
        var show = PageGrid.ActualWidth >= WideWidth && Headings.Items.Count > 1;
        HeadingColumn.Width = new GridLength(show ? 250 : 0);
        HeadingPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>読んでいる途中・まだ 1 ページもない・読めなかった。</summary>
    private void ShowProgress()
    {
        var busy = reading is not null;
        BrowserPane.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BrowserText.Text = progress.Total > 0 && progress.Done >= progress.Total ? "絵を保存しています…"
            : progress.Total > 0 ? $"読んでいます（{progress.Done} / {progress.Total} ページ）" : "サイトを開いています。確認の画面が出たら、答えてください。";
        NoPicturesText.Text = $"絵がまだありません（{noPictures:N0} 枚）。「読み直す」を押すと、サイトから取ってこの PC に保存します。";
        NoPicturesText.Visibility = noPictures > 0 ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = index.Error;
        ErrorText.Visibility = index.Error.Length > 0 && pages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var empty = pages.Count == 0;
        EmptyPane.Visibility = empty && !busy ? Visibility.Visible : Visibility.Collapsed;
        NavPane.Visibility = Reader.Visibility = empty || busy ? Visibility.Collapsed : Visibility.Visible;
        HeadingPane.Opacity = busy ? 0 : 1;
        EmptyTitle.Text = index.Error.Length > 0 ? "読めませんでした" : "まだ読んでいません";
        EmptyText.Text = index.Error.Length > 0 ? index.Error
            : $"コミケの入場・日程・企業ブース・持ち物などのガイド（{EventGuideFinder.SiteName}）を、この PC に保存します。サイトをこの画面で開いて、1 ページずつ読みます（1 分ほど）。読んだあとは、つながらなくても見られます。";
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        searchTimer.Stop();
        searchTimer.Start();
    }

    private void OnPageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!filling && (Nav.SelectedItem as GuideNavRow)?.Target is string slug)
            Show(slug, null);
    }

    /// <summary>ページを出す。</summary>
    /// <param name="anchor">ページの中の場所の名前（リンクの # のあと）。</param>
    internal void Show(string slug, string? anchor)
    {
        if (!pages.TryGetValue(slug, out var page))
            return;
        current = slug;
        if (anchor is not null && SearchBox.Text.Length > 0 && !GuideSearch.Filter(page.Blocks, Words, out _).Exists(b => Holds(b, anchor)))
        {
            SearchBox.Text = ""; // 行き先が絞り込みで隠れている
            searchTimer.Stop();
        }
        Fill();
        if (anchor is not null && (List.ItemsSource as List<GuideBlock>)?.Find(b => Holds(b, anchor)) is { } target)
        {
            if (target.Kind == GuideKinds.Fold && opened.Add(target))
                GuideBlockView.SetLook(List, new GuideLook(OpenLink, PictureAsync, ShowLarge, opened, Words)); // 開いた形で描き直す
            ScrollTo(target);
        }
    }

    private static bool Holds(GuideBlock block, string anchor) => block.Ids?.Contains(anchor) == true || block.Blocks?.Any(b => Holds(b, anchor)) == true;

    private void OnHeadingPicked(object sender, SelectionChangedEventArgs e)
    {
        if ((Headings.SelectedItem as GuideNavRow)?.Target is not GuideBlock block)
            return;
        ScrollTo(block);
        Headings.SelectedItem = null; // 同じ見出しを、もう一度押せるように
    }

    /// <summary>そのかたまりを、いちばん上に出す。まだ描いていない行の高さは分からないので、出してから合わせ直す。</summary>
    private void ScrollTo(GuideBlock block, int again = 3)
    {
        List.ScrollIntoView(block);
        List.UpdateLayout();
        if (List.ItemContainerGenerator.ContainerFromItem(block) is FrameworkElement row && FindScroll(List) is { } scroll)
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + row.TranslatePoint(default, scroll).Y);
        if (again > 0)
            Dispatcher.InvokeAsync(() => { if (List.Items.Contains(block)) ScrollTo(block, again - 1); }, DispatcherPriority.Background);
    }

    private static ScrollViewer? FindScroll(DependencyObject at)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
            if (VisualTreeHelper.GetChild(at, i) is var child && (child as ScrollViewer ?? FindScroll(child)) is { } found)
                return found;
        return null;
    }

    /// <summary>ガイドの中のページならこの画面で、ほかはいつもの開き方で開く。</summary>
    internal void OpenLink(string url)
    {
        var parts = url.Split('#', 2);
        if (pages.Values.FirstOrDefault(p => p.Url.TrimEnd('/') == parts[0].TrimEnd('/')) is { } page)
            Show(page.Slug, parts is [_, { Length: > 0 } anchor] ? Uri.UnescapeDataString(anchor) : null);
        else
            openUrl(url);
    }

    private void OnOpenPage(object sender, RoutedEventArgs e)
    {
        if (current is not null && pages.TryGetValue(current, out var page))
            openUrl(page.Url);
    }

    private void OnRead(object sender, RoutedEventArgs e) => _ = ReadNowAsync();

    private void OnStopReading(object sender, RoutedEventArgs e) => reading?.Cancel();

    /// <summary>サイトをこの画面に開いて、全部のページを読み直す。やめたら、前のまま。</summary>
    internal async Task ReadNowAsync()
    {
        if (reading is not null || shell.EventGuide is not { } files)
            return;
        if (createBrowser() is not { } browser)
        {
            shell.StatusText = "ブラウザーの準備がまだです。「集める › サイト」を一度開くと、読めるようになります。";
            return;
        }
        using var stop = reading = new CancellationTokenSource();
        progress = default;
        BrowserHost.Child = browser.View;
        ShowProgress();
        var said = "お役立ち情報を読むのをやめました。";
        try
        {
            var report = new Progress<(int, int)>(p => { progress = p; if (reading == stop) ShowProgress(); });
            var result = await Task.Run(() => new EventGuideFinder(files, browser).ReadAsync(report, stop.Token));
            said = result.Error.Length > 0 ? "お役立ち情報：" + result.Error : "お役立ち情報を読み直しました。";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            said = "お役立ち情報を保存できませんでした：" + ex.Message;
        }
        finally
        {
            reading = null;
            BrowserHost.Child = null;
            browser.Dispose();
        }
        pictures.Clear();
        shell.StatusText = said;
        await ReloadAsync();
        ShowProgress();
    }

    /// <summary>右クリック: その段の文を写す。</summary>
    private void OnRowMenu(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not GuideBlock && (e.OriginalSource as FrameworkContentElement)?.DataContext is not GuideBlock)
            return;
        var block = (GuideBlock)((e.OriginalSource as FrameworkElement)?.DataContext ?? ((FrameworkContentElement)e.OriginalSource).DataContext);
        var menu = new ContextMenu { Style = (Style)FindResource("DarkContextMenu"), PlacementTarget = List };
        var copy = new MenuItem { Header = "文をコピー" };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(block.AllText()); }
            catch (System.Runtime.InteropServices.COMException) { shell.StatusText = "コピーできませんでした。もう一度試してください。"; }
        };
        menu.Items.Add(copy);
        var open = new MenuItem { Header = "元のページを開く" };
        open.Click += OnOpenPage;
        menu.Items.Add(open);
        menu.IsOpen = true;
        e.Handled = true;
    }

    // ───────────── 絵 ─────────────

    private string? PathOf(string url) => shell.EventGuide?.PicturePath(EventGuideFiles.PictureName(url));

    private Task<ImageSource?> PictureAsync(string url)
    {
        if (!pictures.TryGetValue(url, out var picture))
        {
            var path = PathOf(url);
            pictures[url] = picture = path is null ? Task.FromResult<ImageSource?>(null) : Task.Run(() => ComikeCuts.Load(path, 1200));
        }
        return picture;
    }

    internal void ShowLarge(string url)
    {
        if (PathOf(url) is not { } path || ComikeCuts.Load(path, 3200) is not { } image)
            return;
        (LargeImage.Source, LargeView.Matrix) = (image, Matrix.Identity);
        LargePane.Visibility = Visibility.Visible;
        Focusable = true;
        Focus(); // Esc で閉じられるように
    }

    private void CloseLarge()
    {
        LargeImage.Source = null;
        LargePane.Visibility = Visibility.Collapsed;
    }

    private void OnLargeWheel(object sender, MouseWheelEventArgs e)
    {
        var (matrix, at) = (LargeView.Matrix, e.GetPosition(LargeImage));
        var scale = Math.Clamp(matrix.M11 * Math.Pow(1.2, e.Delta / 120.0), 1, 8) / matrix.M11;
        at = matrix.Transform(at);
        matrix.ScaleAt(scale, scale, at.X, at.Y);
        LargeView.Matrix = matrix.M11 <= 1.001 ? Matrix.Identity : matrix;
        e.Handled = true;
    }

    private void OnLargeDown(object sender, MouseButtonEventArgs e)
    {
        (grabbed, dragged) = (e.GetPosition(LargePane), false);
        LargePane.CaptureMouse();
    }

    private void OnLargeMove(object sender, MouseEventArgs e)
    {
        if (grabbed is not { } from || e.LeftButton != MouseButtonState.Pressed)
            return;
        var move = e.GetPosition(LargePane) - from;
        if (!dragged && move.Length < 5)
            return;
        (grabbed, dragged) = (from + move, true);
        var matrix = LargeView.Matrix;
        matrix.Translate(move.X, move.Y);
        LargeView.Matrix = matrix;
    }

    private void OnLargeUp(object sender, MouseButtonEventArgs e)
    {
        LargePane.ReleaseMouseCapture();
        if (grabbed is not null && !dragged)
            CloseLarge();
        grabbed = null;
    }
}
