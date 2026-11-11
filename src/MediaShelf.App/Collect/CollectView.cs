using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>
/// 集めるの画面（MediaPick の統合の段階3。2026-11-11）。MediaPick の窓の中身（サイト・YouTube・URL から保存・保存先の設定と、
/// 右のダウンロード欄）を MediaShelf の中に置く。左の一覧の「集める」の「サイト」「ダウンロード」から開く。
/// 初めて開いたときは、MediaPick からの引き継ぎ（<see cref="CollectTakeover"/>）を案内し、押したら引き継いで始める。
/// 保存が終わった作品は、再走査を待たずにライブラリへ入れる（<see cref="ShellViewModel.TakeInSavedAsync"/>）。
/// </summary>
public sealed class CollectView : UserControl
{
    /// <summary>サイトの一覧（提供元・名前・最初に開くページ）。MediaPick と同じ並び。</summary>
    static readonly (string Source, string Name, string Home)[] SiteList =
    [
        (Sources.Rule34Video, "Rule34Video", "https://rule34video.com/?post_date_from=1&sort_by=video_viewed"),
        (Sources.Hitomi, "hitomi.la", "https://hitomi.la/popular/today-japanese.html"),
        (Sources.Pawchive, "Pawchive", "https://pawchive.pw/posts/popular"),
        (Sources.X, "X", "https://x.com/home"),
        (Sources.Pixiv, "pixiv", "https://www.pixiv.net/"),
        (Sources.Dlsite, "DLsite", Dlsite.PlayHome),
        (Sources.AsmrOne, "ASMR Online", AsmrOne.Home),
    ];

    readonly ShellViewModel shell;
    readonly string dataFolder;
    readonly Grid root = new();
    readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal };
    readonly Grid pageHost = new();
    readonly ContentControl dockHost = new();
    readonly List<(string Name, FrameworkElement Page)> pages = [];
    readonly List<SitePage> sites = [];
    Store? store;
    DownloadService? downloads;
    DownloadsPage? downloadsPage;
    UrlPage? urlPage;
    CoreWebView2Environment? environment;
    string? pending;

    /// <summary>集めるの作業フォルダー（道具・アイコン・保存履歴・サムネイル）。</summary>
    public static string CollectFolder(string dataFolder) => Path.Combine(dataFolder, "collect");

    /// <summary>サイトのログイン状態（WebView2 のプロフィール）。自作アプリの決まりで .ksanhub\MediaShelf\webview の下。</summary>
    public static string BrowserFolder(string dataFolder) => Path.Combine(dataFolder, "webview", "collect");

    /// <summary>
    /// 移した画面の色と部品（CollectTheme.xaml）を、アプリ全体の資源に入れておく。ふだんは App.xaml で入っている。
    /// 見本の画面・テストのように MediaShelf の App を通らないときは、ここで入れる（移した画面はアプリ全体の資源から探すため）。
    /// </summary>
    static void EnsureTheme()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.TryFindResource("MediaPickShuBrush") is null)
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) });
    }

    public CollectView(ShellViewModel shell, string dataFolder)
    {
        EnsureTheme();
        this.shell = shell;
        this.dataFolder = dataFolder;
        Background = new SolidColorBrush(Color.FromRgb(0, 0, 0));
        Content = root;
        if (CollectTakeover.IsOwned(dataFolder))
            Start();
        else
            ShowWelcome();
    }

    /// <summary>開く画面を切り替える（「サイト」はサイトのタブ、「ダウンロード」はダウンロードの一覧）。</summary>
    public void Show(string page)
    {
        pending = page;
        if (pages.Count == 0)
            return;
        var name = page == "ダウンロード" ? "ダウンロード" : tabs.Children.OfType<ToggleButton>().FirstOrDefault(t => t.IsChecked == true && (string)t.Tag != "ダウンロード")?.Tag as string ?? pages[0].Name;
        Select(name);
    }

    // ───────────── 引き継ぎ ─────────────

    void ShowWelcome()
    {
        root.Children.Clear();
        var panel = new StackPanel { MaxWidth = 620, Margin = new Thickness(32, 40, 32, 32), HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = "集める", FontSize = 26, FontWeight = FontWeights.Bold, Foreground = Brushes.White });
        panel.Children.Add(new TextBlock
        {
            Text = "サイトで作品を選んで保存する機能です（MediaPick から移しました）。保存した作品は、再走査しなくてもライブラリと新着の整理に入ります。",
            TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2)), Margin = new Thickness(0, 10, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "始めると、MediaPick のデータ（作者・保存済み・待っているダウンロード・再生リスト）、yt-dlp と ffmpeg、サイトのログイン状態を MediaShelf に写します。"
                + "MediaPick のデータは消しません。ただしこれ以降は、MediaPick で保存したものは MediaShelf に取り込みません（集めるのは MediaShelf だけにしてください）。",
            TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2)), Margin = new Thickness(0, 10, 0, 0),
        });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xD6, 0x0A)), Margin = new Thickness(0, 12, 0, 0) };
        var start = new Ui.Button { Content = "MediaPick から引き継いで始める", Appearance = Ui.ControlAppearance.Primary, Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(16, 8, 16, 8) };
        start.Click += async (_, _) =>
        {
            if (Process.GetProcessesByName("MediaPick").Length > 0)
            {
                status.Text = "MediaPick が起動しています。MediaPick を閉じてから、もう一度押してください（ログイン状態を写すため）。";
                return;
            }
            start.IsEnabled = false;
            status.Text = "引き継いでいます…";
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var result = await Task.Run(() => CollectTakeover.Run(CollectImport.MediaPickFolder(home), dataFolder, CollectFolder(dataFolder), BrowserFolder(dataFolder)));
            if (!result.Done)
            {
                status.Text = result.Message;
                start.IsEnabled = true;
                return;
            }
            shell.StatusText = result.Message;
            Start();
        };
        panel.Children.Add(start);
        panel.Children.Add(status);
        root.Children.Add(panel);
    }

    // ───────────── 画面を組み立てる ─────────────

    void Start()
    {
        root.Children.Clear();
        var folder = CollectFolder(dataFolder);
        Directory.CreateDirectory(folder);
        CrashLog.Start(folder);
        try
        {
            store = new Store(Path.Combine(dataFolder, CollectImport.FileName));
            CollectImport.MarkOwned(store);
            store.PruneBatches(TimeSpan.FromDays(7));
        }
        catch (Exception ex)
        {
            root.Children.Add(new TextBlock { Text = "集めるのデータを開けません：" + ex.Message, Foreground = Brushes.White, Margin = new Thickness(32) });
            return;
        }
        downloads = new DownloadService(store, Dispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder);
        downloads.Notice += text => Dispatcher.BeginInvoke(() => SetStatus(text));
        downloads.AutoPaused += (source, message) => Dispatcher.BeginInvoke(() => SetStatus($"{Sources.DisplayName(source)}：{message}"));
        downloads.AutoResumed += source => Dispatcher.BeginInvoke(() => SetStatus($"{Sources.DisplayName(source)} の保存を自動で再開しました。"));
        // 保存が終わったら、再走査を待たずにライブラリへ入れる
        downloads.Changed += (source, id) => Dispatcher.BeginInvoke(() =>
        {
            if (downloads.Find(source, id) is { State: DownloadState.Completed, Path: { } path })
                _ = shell.TakeInSavedAsync([path]);
        });

        var settings = new SettingsPanel(store, folder, SetStatus);
        foreach (var (source, _, home) in SiteList)
        {
            var page = new SitePage(store, downloads, source, home, SetStatus);
            page.FolderChanged += settings.LoadValues;
            page.RegisterCreatorRequested += (_, _) => SetStatus("作者の登録は、アーティストの画面（統合の段階4）でできるようになります。");
            sites.Add(page);
        }
        urlPage = new UrlPage(store, downloads, SetStatus);
        urlPage.RegisterCreatorRequested += (_, _) => SetStatus("作者の登録は、アーティストの画面（統合の段階4）でできるようになります。");
        settings.Saved += () =>
        {
            foreach (var s in sites)
                s.RefreshFolder();
            urlPage.RefreshFolder();
        };
        downloadsPage = new DownloadsPage(store, downloads, SetStatus) { OpenSaved = path => _ = shell.OpenFileAsync(path) };

        for (var i = 0; i < SiteList.Length; i++)
            pages.Add((SiteList[i].Name, sites[i]));
        pages.Add(("YouTube", new PlaylistPanel(store, downloads, folder, SetStatus)));
        pages.Add(("URL から保存", urlPage));
        pages.Add(("保存先の設定", settings));
        pages.Add(("ダウンロード", downloadsPage));

        // 上: サイトのタブ。中: 画面。右: ダウンロードの欄
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var tabBar = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = tabs, Margin = new Thickness(16, 10, 16, 8) };
        Grid.SetColumnSpan(tabBar, 2);
        root.Children.Add(tabBar);
        Grid.SetRow(pageHost, 1);
        root.Children.Add(pageHost);
        Grid.SetRow(dockHost, 1);
        Grid.SetColumn(dockHost, 1);
        root.Children.Add(dockHost);
        dockHost.Content = new DownloadDock(downloads, () => Select("ダウンロード"));

        foreach (var (name, page) in pages)
        {
            page.Visibility = HiddenState(page);
            pageHost.Children.Add(page);
            if (name == "ダウンロード")
                continue; // ダウンロードは左の一覧の「ダウンロード」から開く
            var tab = new ToggleButton { Content = name, Tag = name, Style = TabStyle() };
            tab.Click += (_, _) => Select(name);
            tabs.Children.Add(tab);
        }
        Select(pending == "ダウンロード" ? "ダウンロード" : pages[0].Name);
        if (IsLoaded)
            _ = InitializeBrowsersAsync();
        else
            Loaded += (_, _) => _ = InitializeBrowsersAsync();
        Application.Current.Exit += (_, _) => downloads.StopProcesses();
    }

    /// <summary>タブの名前（サイト・YouTube・URL から保存・保存先の設定）。</summary>
    public static IReadOnlyList<string> TabNames { get; } = [.. SiteList.Select(s => s.Name), "YouTube", "URL から保存", "保存先の設定"];

    /// <summary>タブを選ぶ（見本の画面・テスト用）。</summary>
    public void SelectTab(string name) => Select(name);

    void Select(string name)
    {
        foreach (var (pageName, page) in pages)
            page.Visibility = pageName == name ? Visibility.Visible : HiddenState(page);
        foreach (var tab in tabs.Children.OfType<ToggleButton>())
            tab.IsChecked = (string)tab.Tag == name;
        // ダウンロードの一覧を開いているときは、右のダウンロードの欄は出さない（同じものが 2 つになる）
        dockHost.Visibility = name == "ダウンロード" ? Visibility.Collapsed : Visibility.Visible;
        tabs.Visibility = name == "ダウンロード" ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>選んでいないサイトの画面は Hidden（裏でブラウザを起動・読み込みしておく。Collapsed だとタブを押すまで始まらない）。</summary>
    static Visibility HiddenState(FrameworkElement page) => page is SitePage or UrlPage ? Visibility.Hidden : Visibility.Collapsed;

    async Task InitializeBrowsersAsync()
    {
        if (environment is not null || downloads is null)
            return;
        try
        {
            var options = new CoreWebView2EnvironmentOptions(
                "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows");
            var browser = BrowserFolder(dataFolder);
            Directory.CreateDirectory(browser);
            environment = await CoreWebView2Environment.CreateAsync(null, browser, options);
            downloads.Attach(environment, new WindowInteropHelper(Window.GetWindow(this)).Handle);
            var all = sites.Select(async site =>
            {
                try { await site.InitializeAsync(environment); }
                catch (Exception ex) { SetStatus($"{Sources.DisplayName(site.Source)} の画面を開けません：" + ex.Message); }
            }).ToList();
            if (urlPage is { } url)
                all.Add(InitializeUrlAsync(url, environment));
            await Task.WhenAll(all);
        }
        catch (Exception ex)
        {
            SetStatus("ブラウザ（WebView2）を起動できません：" + ex.Message);
        }
    }

    async Task InitializeUrlAsync(UrlPage url, CoreWebView2Environment env)
    {
        try { await url.InitializeAsync(env); }
        catch (Exception ex) { SetStatus("「URL から保存」の画面を開けません：" + ex.Message); }
    }

    void SetStatus(string text) => shell.StatusText = text;

    static Style? tabStyle;

    /// <summary>サイトのタブ（MediaShelf の画面のタブと同じ、丸い札。選んだものは青）。</summary>
    static Style TabStyle()
    {
        if (tabStyle is not null)
            return tabStyle;
        var style = new Style(typeof(ToggleButton));
        style.Setters.Add(new Setter(ForegroundProperty, Brushes.White));
        style.Setters.Add(new Setter(FontSizeProperty, 13.0));
        style.Setters.Add(new Setter(MarginProperty, new Thickness(0, 0, 6, 0)));
        style.Setters.Add(new Setter(CursorProperty, System.Windows.Input.Cursors.Hand));
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(15));
        border.SetValue(Border.PaddingProperty, new Thickness(14, 6, 14, 6));
        border.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2E)));
        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);
        var template = new ControlTemplate(typeof(ToggleButton)) { VisualTree = border };
        var on = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        on.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)), "Bd"));
        template.Triggers.Add(on);
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(OpacityProperty, 0.85, "Bd"));
        template.Triggers.Add(hover);
        style.Setters.Add(new Setter(TemplateProperty, template));
        return tabStyle = style;
    }
}
