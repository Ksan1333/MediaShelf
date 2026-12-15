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
/// 集めるの画面（MediaPick の統合の段階3。2026-11-11）。MediaPick の窓の中身（サイト・YouTube・URL から保存・ダウンロード）を MediaShelf の中に置く。
/// 保存先などの設定は、MediaShelf の設定の画面の「集める」の節（<see cref="SettingsPanel"/>）で変える。左の一覧の「集める」の「サイト」「ダウンロード」から開く。
/// サイトのタブはサイトのアイコンだけで出す（名前はマウスを乗せると出る。2026-11-11 ユーザー希望）。サイトの画面の右のダウンロードの欄は出さない（同日。左の一覧の「ダウンロード」で見る）。
/// 初めて開いたときは、MediaPick からの引き継ぎ（<see cref="CollectTakeover"/>）を案内し、押したら引き継いで始める。
/// 2026-12-15: 画面（サイトごと・YouTube・URL から保存・ダウンロード・作者別）は、初めて見せるときに 1 つずつ作る
/// （前は最初に全部作っていて、サイト・ダウンロード・作者別のどれを最初に開いても約 0.8 秒止まっていた）。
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

    /// <summary>サイトのタブの段（始めるまでは null）と、その置き場所（<see cref="PlaceTabs"/>。null なら画面のいちばん上）。</summary>
    ScrollViewer? tabBar;
    ContentControl? tabsHost;

    /// <summary>画面の名前と作り方（タブの順。画面は <see cref="PageOf"/> で初めて見せるときに作る）。</summary>
    readonly List<(string Name, Func<FrameworkElement> Create)> pages = [];

    /// <summary>作った画面。</summary>
    readonly Dictionary<string, FrameworkElement> created = [];

    /// <summary>画面を作ったとき（テスト用。まだ見せていないので、ブラウザも起動していない）。</summary>
    internal event Action<string, FrameworkElement>? PageCreated;

    Store? store;
    DownloadService? downloads;
    SiteIcons? icons;

    ArtistsPage? artists;
    Func<ArtistsPage>? createArtists;

    /// <summary>アーティストの画面（作者別。段階4）。集めるの DB・ダウンロードを使うので、ここで作る（初めて使うとき）。引き継ぐ前は null。</summary>
    public ArtistsPage? Artists => artists ??= createArtists?.Invoke();

    ComikePage? comike;
    Func<ComikePage>? createComike;

    /// <summary>コミケモード（2026-12-15）。作者の登録とサイトのログインを使うので、ここで作る（初めて使うとき）。引き継ぐ前は null。</summary>
    public ComikePage? Comike => comike ??= createComike?.Invoke();

    /// <summary>コミケモードの作品のサムネイルの取り方（見本の画面では、外へ取りに行かないものに替える）。</summary>
    internal static Func<MediaShelf.Collecting.ComikeFiles, ComikeThumbnails>? ComikeThumbnailsForSnapshot { get; set; }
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
    void EnsureTheme()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var theme = () => new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) };
        if (!app.Dispatcher.CheckAccess())
            Resources.MergedDictionaries.Add(theme()); // テストで別のスレッドの App があるときは、この画面の中だけに入れる
        else if (app.TryFindResource("MediaPickShuBrush") is null)
            app.Resources.MergedDictionaries.Add(theme());
    }

    public CollectView(ShellViewModel shell, string dataFolder)
    {
        EnsureTheme();
        this.shell = shell;
        this.dataFolder = dataFolder;
        Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x22)); // 本体の面（Theme.xaml の PanelBrush）と同じ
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
        // 「サイト」は最後に見ていたタブ（2026-12-15: 前は「ダウンロード」を開いて戻ると、いつも最初のタブになっていた）
        Select(page == DownloadsPageName ? DownloadsPageName : lastTab ?? pages[0].Name);
    }

    /// <summary>最後に見ていたサイトのタブ。</summary>
    string? lastTab;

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
            shell.RefreshArtistsAvailable(); // 作者別をアーティストの画面にする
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

        CleanupPartialFiles(store, downloads);
        icons = new SiteIcons(Path.Combine(folder, "icons"));

        // アーティストの画面（段階4）: 作者のアイコン・アカウントの自動の足し・作品を作者のフォルダーへ移す
        var avatars = new CreatorAutoFill(folder, store, downloads);
        var mover = new CreatorWorksMover(store, downloads, SetStatus);
        this.mover = mover;
        mover.PathsMoved += paths => Dispatcher.BeginInvoke(() => _ = shell.TakeInSavedAsync(paths));
        avatars.AccountsAdded += (creator, added) => Dispatcher.BeginInvoke(() =>
        {
            var names = string.Join("・", added.Select(a => CreatorAccounts.SiteName(a.Source) is "Web" ? new Uri(a.Url).Host : CreatorAccounts.SiteName(a.Source)));
            SetStatus($"作者「{creator.Name}」に {names} のアカウントを足しました（X のプロフィールのリンク・Pawchive から）。");
            if (artists is { IsVisible: true } page)
                page.Reload();
            mover.Request(creator.Id); // 増えたアカウントの作品も、作者のフォルダーへ移す
        });
        createArtists = () => new ArtistsPage(shell, store, SetStatus, OpenFromArtists, StartBulk, avatars, new SiteIconLoader(icons), mover);
        createComike = () =>
        {
            var page = new ComikePage(shell, store, Path.Combine(folder, "comike"), SetStatus, BrowserEnvironmentAsync,
                url => OpenFrom(url, ShellViewModel.ComikeLabel, ShellViewModel.ComikeLabel), OpenArtist, ComikeThumbnailsForSnapshot);
            page.Registered += ids => { foreach (var id in ids) mover.Request(id); }; // 集めるで保存した作品を、作者のフォルダーへ移す
            return page;
        };

        foreach (var (source, name, home) in SiteList)
            pages.Add((name, () =>
            {
                // 2026-11-13: 前は窓の右端までくっついていた。タブの段と同じ 16 の余白を左右にとる
                var page = new SitePage(store, downloads, source, home, SetStatus) { Margin = PageMargin };
                page.RegisterCreatorRequested += RegisterCreator;
                // サイトのアイコンは、ページを開いたときにブラウザが読んだものを覚える
                page.FaviconLoaded += png => { if (icons.Save(source, png) is { } image) faces[source].Set(image); };
                return page;
            }));
        pages.Add(("YouTube", () => new PlaylistPanel(store, downloads, folder, SetStatus)));
        pages.Add((UrlPageName, () =>
        {
            var page = new UrlPage(store, downloads, SetStatus) { Margin = PageMargin };
            page.RegisterCreatorRequested += RegisterCreator;
            return page;
        }));
        pages.Add((DownloadsPageName, () => new DownloadsPage(store, downloads, SetStatus) { OpenSaved = path => _ = shell.OpenFileAsync(path) }));

        // 上: サイトのタブ。下: 画面
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        tabBar = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = tabs, Focusable = false };
        // 狭い窓で入りきらないときは、ホイールで横に送る
        tabBar.PreviewMouseWheel += (_, e) =>
        {
            if (tabBar.ScrollableWidth <= 0) return;
            tabBar.ScrollToHorizontalOffset(tabBar.HorizontalOffset - e.Delta);
            e.Handled = true;
        };
        PutTabs();
        Grid.SetRow(pageHost, 1);
        root.Children.Add(pageHost);

        var siteSources = SiteList.Select(s => (s.Name, s.Source)).Append(("YouTube", Sources.YouTube)).ToDictionary(s => s.Item1, s => s.Item2);
        foreach (var (name, _) in pages)
        {
            if (name == DownloadsPageName)
                continue; // ダウンロードは左の一覧の「ダウンロード」から開く
            var tab = new ToggleButton { Content = name, Tag = name, Style = TabStyle() };
            if (siteSources.TryGetValue(name, out var source))
            {
                // サイトはアイコンだけ。アイコンはページを開いたときにブラウザが読んだもの（なければ頭文字）
                var face = faces[source] = SiteFace(name, source);
                tab.Content = face.Root;
                tab.Padding = new Thickness(8, 4, 8, 4);
                tab.ToolTip = name;
                System.Windows.Automation.AutomationProperties.SetName(tab, name);
                if (source == Sources.YouTube && face.Image.Source is null)
                    _ = DownloadIconAsync(face, source, "https://www.youtube.com/favicon.ico"); // YouTube の画面はブラウザではないので、ここで読む
            }
            tab.Click += (_, _) => Select(name);
            tabs.Children.Add(tab);
        }
        if (pending is not null)
            Show(pending); // 引き継ぎの案内から始めたとき。ふだんは、作ったあとに呼ばれる Show で最初の画面を作る（作者別から来たときは、まだどれも作らない）
        if (IsLoaded)
            _ = InitializeBrowsersAsync();
        else
            Loaded += (_, _) => _ = InitializeBrowsersAsync();
        if (Application.Current is { } current && current.Dispatcher.CheckAccess())
            current.Exit += (_, _) => downloads.StopProcesses();
    }

    /// <summary>
    /// サイトのタブを、画面の名前のパンくずの段へ入れる（2026-12-15: 上に 4 段・約 200px あったので、1 段減らした）。
    /// 集めるの画面をほかの窓へ移したら、移った先の段を渡す。null なら元の場所（画面のいちばん上）へ戻す。
    /// </summary>
    public void PlaceTabs(ContentControl? host)
    {
        tabsHost = host;
        PutTabs();
    }

    void PutTabs()
    {
        if (tabBar is null)
            return; // 引き継ぐ前（始めたときに入れる）
        if (tabBar.Parent is Panel panel)
            panel.Children.Remove(tabBar);
        else if (tabBar.Parent is ContentControl old)
            old.Content = null;
        if (tabsHost is null)
        {
            tabBar.Margin = new Thickness(16, 10, 16, 8);
            pageHost.Margin = new Thickness(0);
            root.Children.Add(tabBar);
        }
        else
        {
            tabBar.Margin = new Thickness(0);
            pageHost.Margin = new Thickness(0, 8, 0, 0); // パンくずの段との間（ほかの画面と同じ）
            tabsHost.Content = tabBar;
        }
    }

    /// <summary>
    /// 前に閉じたときに残った途中のファイル（*.part）を保存先から片付ける（裏で 1 回だけ）。
    /// YouTube の保存待ちがあるときは、yt-dlp が続きから使うので YouTube の保存先のものは残す。
    /// </summary>
    void CleanupPartialFiles(Store store, DownloadService downloads)
    {
        var started = DateTime.Now;
        var sources = Sources.Downloadable.Concat([Dlsite.SettingSource(Dlsite.Manga), Dlsite.SettingSource(Dlsite.Video)]);
        var folders = sources.Select(s => store.GetSetting(SettingKeys.SaveFolderFor(s))).Append(store.GetSetting(SettingKeys.SaveFolder)).OfType<string>().ToList();
        var youtube = store.GetSetting(SettingKeys.SaveFolderFor(Sources.YouTube)) ?? store.GetSetting(SettingKeys.SaveFolder);
        var keepYouTube = youtube is not null && downloads.Jobs.Any(j => j.Source == Sources.YouTube && j.IsActive);
        _ = Task.Run(() =>
        {
            try
            {
                var count = PartialFiles.Cleanup(folders, started,
                    file => keepYouTube && file.StartsWith(Path.GetFullPath(youtube!).TrimEnd('\\') + "\\",StringComparison.OrdinalIgnoreCase));
                if (count > 0)
                    Dispatcher.BeginInvoke(() => SetStatus($"前に閉じたときに残った、保存の途中のファイルを {count} 件片付けました。"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        });
    }

    /// <summary>タブの名前（サイト・YouTube・URL から保存）と、ダウンロードの一覧のタブ。</summary>
    public static IReadOnlyList<string> TabNames { get; } = [.. SiteList.Select(s => s.Name), "YouTube", UrlPageName, .. DownloadTabNames.Keys];

    /// <summary>設定の画面で保存先を変えたとき、サイトの画面の保存先の表示を読み直す。</summary>
    public void RefreshFolders()
    {
        foreach (var page in created.Values)
        {
            (page as SitePage)?.RefreshFolder();
            (page as UrlPage)?.RefreshFolder();
        }
    }

    /// <summary>
    /// 設定の画面の「集める」の節に入れる設定の欄を作る。引き継ぐ前（collect.db を MediaShelf が持っていない）は null。
    /// </summary>
    public static SettingsPanel? CreateSettings(ShellViewModel shell, string dataFolder, Action saved)
    {
        if (!CollectTakeover.IsOwned(dataFolder))
            return null;
        var app = Application.Current;
        if (app is not null && app.Dispatcher.CheckAccess() && app.TryFindResource("MediaPickShuBrush") is null)
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) });
        var folder = CollectFolder(dataFolder);
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(dataFolder, CollectImport.FileName));
        var panel = new SettingsPanel(store, folder, text => shell.StatusText = text).Embedded();
        if (app is null || !app.Dispatcher.CheckAccess())
            panel.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) });
        panel.Saved += saved;
        panel.DlsiteMover = moves => shell.MoveDlsiteWorksAsync(store, moves); // 移した DLsite の作品は、ライブラリでも同じ作品のまま新しい場所へ
        return panel;
    }

    static IReadOnlyDictionary<string, DownloadsPage.ListTab> DownloadTabNames => new Dictionary<string, DownloadsPage.ListTab>
    {
        ["ダウンロード中"] = DownloadsPage.ListTab.Active,
        ["完了"] = DownloadsPage.ListTab.Done,
        ["失敗"] = DownloadsPage.ListTab.Unavailable,
        ["エラー"] = DownloadsPage.ListTab.Error,
    };

    /// <summary>タブを選ぶ（見本の画面・テスト用）。ダウンロードの一覧のタブの名前なら、ダウンロードの一覧のそのタブ。</summary>
    public void SelectTab(string name)
    {
        if (DownloadTabNames.TryGetValue(name, out var tab))
        {
            Select(DownloadsPageName);
            (PageOf(DownloadsPageName) as DownloadsPage)?.ShowTab(tab);
        }
        else
            Select(name);
    }

    /// <summary>見本の画面: ダウンロードの一覧に、架空のエラー（途中で止まった・キャンセル）の作品を足す。保存は始めない。</summary>
    internal void AddDemoErrors()
    {
        if (downloads is null) return;
        foreach (var (source, id, title, state, error) in new[]
        {
            (Sources.Pixiv, "9101", "架空の作品 雨の駅", DownloadState.Failed, "接続が切れました（タイムアウト）"),
            (Sources.Hitomi, "9202", "架空の作品 灯台の夜", DownloadState.Failed, "サーバーが応答しませんでした（503）"),
            (Sources.YouTube, "xyz", "架空の動画 山道を歩く", DownloadState.Canceled, (string?)null),
        })
            downloads.Jobs.Add(new DownloadJob(source, id, "https://example.invalid/" + id, title) { State = state, Error = error });
    }

    /// <summary>見本の画面: 表示しているサイトの画面に、架空の一覧ページの操作の段を出す（ページの中身はブラウザが別の窓に描くので写らない）。</summary>
    internal void ShowDemoPageBar()
    {
        if (created.Values.OfType<SitePage>().FirstOrDefault(p => p.Visibility == Visibility.Visible) is { } site)
            site.ShowBar(new PageBarState(true, "未確認 18 / 24", false, "この作品を保存", "「架空の作者」を全部保存", "3件を保存して、表示24件を確認済みに", 3, 24, true));
    }

    /// <summary>サイトのタブの中身（アイコン。読めるまでは色の丸に頭文字）。</summary>
    sealed record Face(Grid Root, System.Windows.Controls.Image Image, Border Fallback)
    {
        public void Set(ImageSource image)
        {
            Image.Source = image;
            Fallback.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>サイトのタブのアイコン（提供元ごと）。</summary>
    readonly Dictionary<string, Face> faces = [];

    Face SiteFace(string name, string source)
    {
        var image = new System.Windows.Controls.Image { Width = 20, Height = 20, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var fallback = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Color.FromRgb(0x48, 0x48, 0x4A)),
            Child = new TextBlock { Text = name[..1].ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var face = new Face(new Grid { Children = { fallback, image } }, image, fallback);
        if (icons?.Load(source) is { } saved)
            face.Set(saved);
        return face;
    }

    async Task DownloadIconAsync(Face face, string source, string url)
    {
        if (icons is not null && await icons.DownloadAsync(source, url) is { } image)
            face.Set(image);
    }

    const string UrlPageName = "URL から保存";
    const string DownloadsPageName = "ダウンロード";

    /// <summary>
    /// 画面（なければ作って、隠したまま置く。見えたときに、サイトと URL から保存はブラウザを起動する）。始めていない・名前が違うときは null。
    /// </summary>
    FrameworkElement? PageOf(string name)
    {
        if (created.TryGetValue(name, out var made))
            return made;
        if (pages.FirstOrDefault(p => p.Name == name).Create is not { } create)
            return null;
        var page = create();
        created[name] = page;
        page.Visibility = HiddenState(page);
        pageHost.Children.Add(page);
        page.IsVisibleChanged += (_, e) => { if (e.NewValue is true) StartBrowser(page); };
        PageCreated?.Invoke(name, page);
        return page;
    }

    void Select(string name)
    {
        if (PageOf(name) is not { } selected)
            return;
        if (name != DownloadsPageName)
            lastTab = name;
        foreach (var page in created.Values.ToList())
            page.Visibility = page == selected ? Visibility.Visible : HiddenState(page);
        foreach (var tab in tabs.Children.OfType<ToggleButton>())
            tab.IsChecked = (string)tab.Tag == name;
        tabs.Visibility = name == DownloadsPageName ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>サイトと URL から保存の画面の余白（タブの段の左右と合わせる）。</summary>
    static readonly Thickness PageMargin = new(16, 0, 16, 8);

    /// <summary>
    /// 選んでいないサイトの画面は Hidden（前から。2026-11-17 からブラウザは画面が見えたときに起動するので、隠れた画面を裏で読み込むことはない）。
    /// </summary>
    static Visibility HiddenState(FrameworkElement page) => page is SitePage or UrlPage ? Visibility.Hidden : Visibility.Collapsed;

    /// <summary>ブラウザを起動したサイト・URL から保存の画面。</summary>
    readonly HashSet<FrameworkElement> started = [];

    /// <summary>
    /// サイトか「URL から保存」の画面が見えていれば、その画面のブラウザを起動する（まだなら。画面が見えたときと、ブラウザの準備ができたときに呼ぶ）。
    /// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 前は集めるの画面を作ると（作者別を開いたときも）、
    /// 7 つのサイトと「URL から保存」のブラウザを一度に起動し、見ていないサイトのページも裏で読み込んで動かし続けていた。
    /// 今は見えた画面のものだけを起動する。保存は DownloadService が自分の見えないブラウザで行うので、サイトの画面を起動していなくても止まらない。
    /// </summary>
    void StartBrowser(FrameworkElement page)
    {
        if (page is not (SitePage or UrlPage) || environment is not { } env || !page.IsVisible || !started.Add(page))
            return;
        if (page is SitePage site)
            _ = InitializeSiteAsync(site, env);
        else if (page is UrlPage url)
            _ = InitializeUrlAsync(url, env);
    }

    Task? browsersStarting;

    /// <summary>ブラウザの環境を作る（1 回だけ。同時に呼ばれたら同じものを待つ。失敗したら、次に呼ばれたときにまた試す）。</summary>
    async Task InitializeBrowsersAsync()
    {
        if (environment is not null || downloads is null)
            return;
        await (browsersStarting ??= StartBrowsersAsync());
        if (environment is null)
            browsersStarting = null;
    }

    /// <summary>集めるのブラウザの環境（ログインを一緒に使うコミケモードの画面に渡す）。起動できなければ null。</summary>
    async Task<CoreWebView2Environment?> BrowserEnvironmentAsync()
    {
        await InitializeBrowsersAsync();
        return environment;
    }

    async Task StartBrowsersAsync()
    {
        if (downloads is null)
            return;
        try
        {
            // 隠れたページ・見えないブラウザでも速さを落とさない（保存のための見えないブラウザが止まらないように）。
            // そのぶん見ていないサイトのページは眠らせる（WebViewSleep）
            var options = new CoreWebView2EnvironmentOptions(
                "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows");
            var browser = BrowserFolder(dataFolder);
            Directory.CreateDirectory(browser);
            environment = await CoreWebView2Environment.CreateAsync(null, browser, options);
            // 保存のための見えないブラウザの親の窓。アプリではメインの窓（2026-11-25: この画面は分けた窓へも移るので、
            // 置いた窓を親にすると、その窓を閉じたときに保存のブラウザも壊れる）。メインの窓がなければ（見本の画面・テスト）この画面を置いた窓
            var main = Application.Current is { } app && app.Dispatcher.CheckAccess() && app.MainWindow is MainWindow mainWindow
                ? new WindowInteropHelper(mainWindow).Handle : IntPtr.Zero;
            var owner = main != IntPtr.Zero ? main
                : PresentationSource.FromVisual(this) is HwndSource source ? source.Handle : new WindowInteropHelper(Window.GetWindow(this)).Handle;
            downloads.Attach(environment, owner);
            foreach (var page in created.Values.ToList())
                StartBrowser(page); // 見えている画面だけ。ほかの画面は、見えたときに起動する
        }
        catch (Exception ex)
        {
            SetStatus("ブラウザ（WebView2）を起動できません：" + ex.Message);
        }
    }

    async Task InitializeSiteAsync(SitePage site, CoreWebView2Environment env)
    {
        try { await site.InitializeAsync(env); }
        catch (Exception ex) { SetStatus($"{Sources.DisplayName(site.Source)} の画面を開けません：" + ex.Message); }
    }

    async Task InitializeUrlAsync(UrlPage url, CoreWebView2Environment env)
    {
        try { await url.InitializeAsync(env); }
        catch (Exception ex) { SetStatus("「URL から保存」の画面を開けません：" + ex.Message); }
    }

    /// <summary>下の帯の文。裏のスレッドから呼ばれても画面のスレッドで変える（2026-12-01。裏から変えるとアプリが落ちる）。</summary>
    void SetStatus(string text)
    {
        if (Dispatcher.CheckAccess()) shell.StatusText = text;
        else Dispatcher.BeginInvoke(() => shell.StatusText = text);
    }

    // ───────────── アーティストの画面とのやりとり ─────────────

    CreatorWorksMover? mover;

    /// <summary>
    /// 新着の整理（ライブラリの側）の「作者を登録…」（2026-11-24 ユーザー希望「作品の整理でビュワーからも右クリックからも作者を登録できるようにもしてほしい。
    /// その時に、自動で X は探して埋めてほしい」）。同じ名前の作者がいればその名前を返す（窓は出さない）。
    /// いなければ、X で名前をユーザー検索して（見えないブラウザ。集めるのサイトと同じログイン）いちばん上のアカウントを入れた「作者を追加」の窓を出す。
    /// 登録した名前を返す（キャンセル・集めるを引き継いでいないときは null）。
    /// </summary>
    public async Task<string?> RegisterAuthorAsync(Window? owner, string name, bool adult)
    {
        if (store is null || downloads is null)
            return null;
        var key = name.Trim();
        if (key.Length > 0 && store.GetCreators().FirstOrDefault(c => string.Equals(c.Name.Trim(), key, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            SetStatus($"「{existing.Name}」はもう作者に登録してあります。");
            return existing.Name;
        }
        AccountRef? x = null;
        if (key.Length > 0)
        {
            await InitializeBrowsersAsync(); // 集めるの画面をまだ開いていなければ、ここでブラウザを起動する
            if (downloads.BrowserReady)
            {
                SetStatus($"X で「{key}」を探しています…");
                x = await downloads.FindXAccountAsync(key, CancellationToken.None);
                SetStatus(x is null ? $"X で「{key}」のアカウントは見つかりませんでした（X にログインしていないと探せません）。" : $"X で {x.Url} が見つかりました。");
            }
        }
        if (CreatorDialog.Add(owner, store, x, key, adult) is not { } id)
            return null;
        var saved = store.GetCreators().FirstOrDefault(c => c.Id == id)?.Name ?? key;
        if (artists is { IsVisible: true } page)
            page.Reload();
        mover?.Request(id); // 集めるで保存した作品を、作者のフォルダーへ移す
        return saved;
    }

    /// <summary>サイトの画面・URL から保存の「作者に登録」。登録済みなら作者別でその作者を出す。</summary>
    void RegisterCreator(string url, string? title) =>
        Artists?.RegisterFromPage(url, title, () => shell.ShowNavPage(ShellViewModel.AuthorsLabel));

    /// <summary>作者の画面から URL を開く。対応サイトはそのサイトの画面、ほかは「URL から保存」。開いた最初のページで「戻る」を押すと作者別に戻る。</summary>
    void OpenFromArtists(string url) => OpenFrom(url, "作者", ShellViewModel.AuthorsLabel);

    /// <summary>作者別でその名前の作者を出す（コミケモードの「作者別で開く」）。</summary>
    void OpenArtist(string name)
    {
        if (Artists is not { } page)
            return;
        page.Reload(); // 今登録した作者も選べるように
        page.SelectArtist(name);
        shell.ShowNavPage(ShellViewModel.AuthorsLabel);
    }

    /// <summary>ほかの画面（作者別・コミケモード）から URL を開く。label は「〇〇に戻る」の名前、nav は戻る画面。</summary>
    void OpenFrom(string url, string label, string nav)
    {
        void back() => shell.ShowNavPage(nav);
        shell.ShowNavPage("サイト");
        if (SiteList.FirstOrDefault(s => SitePage.IsUrlOf(s.Source, url)).Name is { } name && PageOf(name) is SitePage site)
        {
            Select(name);
            site.OpenFrom(url, label, back);
        }
        else if (PageOf(UrlPageName) is UrlPage page)
        {
            page.OpenUrl(url, label, back);
            Select(UrlPageName);
        }
    }

    /// <summary>設定の「YouTube にログイン」など：「URL から保存」でページを開く（呼ぶ側が先に集めるの画面を出しておく）。</summary>
    public void OpenInUrlPage(string url)
    {
        if (PageOf(UrlPageName) is not UrlPage page)
            return;
        page.OpenUrl(url);
        Select(UrlPageName);
    }

    /// <summary>作者の画面の「全部保存」。そのサイトの画面で作者ページを開き、いつもの「全部保存」を始める。</summary>
    void StartBulk(string source, string url, string name)
    {
        if (SiteList.FirstOrDefault(s => s.Source == source).Name is not { } tab || PageOf(tab) is not SitePage site)
            return;
        shell.ShowNavPage("サイト");
        Select(tab);
        site.Open(url);
        site.StartBulk(url, name);
    }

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
        style.Setters.Add(new Setter(PaddingProperty, new Thickness(12, 4, 12, 4)));
        style.Setters.Add(new Setter(MinHeightProperty, 28.0));
        var border = new FrameworkElementFactory(typeof(Border), "Bd");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(15));
        border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        border.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x34, 0x34, 0x38)));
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
