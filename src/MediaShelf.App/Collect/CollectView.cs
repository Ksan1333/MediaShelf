using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Jobs;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>
/// 集めるの画面（MediaPick の統合の段階3。2026-11-11）。MediaPick の窓の中身（サイト・YouTube・ダウンロード）を MediaShelf の中に置く。ダウンロードはサイトの右の欄（CollectView.Arrivals.cs。2026-12-22）。
/// 保存先などの設定は、MediaShelf の設定の画面の「集める」の節（<see cref="SettingsPanel"/>）で変える。左の一覧の「集める」の「サイト」と、「作る」の「AIのサイト」から開く。
/// サイトの切り替えはサイトのアイコンで（2026-11-11 ユーザー希望。今いるサイトだけ名前も出す）。上の帯と URL の欄は CollectView.Sites.cs。
/// 初めて開いたときは、MediaPick からの引き継ぎ（<see cref="CollectTakeover"/>）を案内し、押したら引き継いで始める。
/// 2026-12-15: 画面（サイトごと・YouTube・ダウンロード・作者別）は、初めて見せるときに 1 つずつ作る
/// （前は最初に全部作っていて、サイト・ダウンロード・作者別のどれを最初に開いても約 0.8 秒止まっていた）。
/// 保存が終わった作品は、再走査を待たずにライブラリへ入れる（<see cref="ShellViewModel.TakeInSavedAsync"/>）。
/// </summary>
public sealed partial class CollectView : UserControl
{
    /// <summary>サイトの一覧（提供元・名前・最初に開くページ）。MediaPick の並びから、あまり使わない pixiv・X・DLsite・BOOTH を後ろにした（2026-12-19 ユーザー決定）。</summary>
    static readonly (string Source, string Name, string Home)[] SiteList =
    [
        (Sources.Rule34Video, "Rule34Video", "https://rule34video.com/?post_date_from=1&sort_by=video_viewed"),
        (Sources.Hitomi, "hitomi.la", "https://hitomi.la/popular/today-japanese.html"),
        (Sources.Nhentai, "nhentai", Nhentai.Home),
        (Sources.EHentai, "e-hentai", EHentai.Home),
        (Sources.Pawchive, "Pawchive", "https://pawchive.pw/posts/popular"),
        (Sources.AsmrOne, "ASMR Online", AsmrOne.Home),
        (Sources.Pixiv, "pixiv", "https://www.pixiv.net/"),
        (Sources.X, "X", "https://x.com/home"),
        (Sources.Misskey, "Misskey", Misskey.Home),
        (Sources.Dlsite, "DLsite", Dlsite.PlayHome),
        (Sources.Booth, "BOOTH", Booth.Library),
    ];

    readonly ShellViewModel shell;
    readonly string dataFolder;
    readonly Grid root = new();
    readonly Grid pageHost = new();

    /// <summary>画面の名前と作り方（並べる順。画面は <see cref="PageOf"/> で初めて見せるときに作る）。</summary>
    readonly List<(string Name, Func<FrameworkElement> Create)> pages = [];

    /// <summary>作った画面。</summary>
    readonly Dictionary<string, FrameworkElement> created = [];

    /// <summary>画面を作ったとき（テスト用。まだ見せていないので、ブラウザも起動していない）。</summary>
    internal event Action<string, FrameworkElement>? PageCreated;

    Store? store;
    DownloadService? downloads;
    PawchiveDirectory? pawchive;
    SiteGenreBook? genreBook;
    SiteIcons? icons;

    CreatorTools? creatorTools;

    /// <summary>
    /// その窓の作者の一覧と操作（作者別・作者のページ。段階4）。集めるの DB・ダウンロードを使うので、ここで作る（初めて使うとき）。引き継ぐ前は null。
    /// 2026-12-16: 窓ごとに 1 つにした。前はアプリに 1 つだけの画面で、分けた窓で作者別を選ぶと、メインの窓へ移していた。
    /// </summary>
    internal CreatorDesk? CreatorsOf(ShellViewModel window) => creatorTools is null ? null
        : window.Creators ??= new CreatorDesk(window, creatorTools, url => OpenFromCreators(window, url), (source, url, name) => StartBulk(window, source, url, name))
        {
            Owner = () => Window.GetWindow(this), // 作者別を出した窓は、ShellView が自分の窓にする
        };

    ComikePage? comike;
    Func<ComikePage>? createComike;

    /// <summary>コミケモード（2026-12-15）。作者の登録とサイトのログインを使うので、ここで作る（初めて使うとき）。引き継ぐ前は null。</summary>
    public ComikePage? Comike => comike ??= createComike?.Invoke();

    Func<ShootPage>? createShoots;
    ShootPage? shoots;

    /// <summary>撮影会（2026-12-23）。登録した作者の名前と、作者の登録の窓を使うので、ここで作る（初めて使うとき）。</summary>
    public ShootPage? Shoots => shoots ??= createShoots?.Invoke();

    /// <summary>コミケモードの作品のサムネイルの取り方（見本の画面では、外へ取りに行かないものに替える）。</summary>
    internal static Func<MediaShelf.Collecting.ComikeFiles, ComikeThumbnails>? ComikeThumbnailsForSnapshot { get; set; }
    CoreWebView2Environment? environment;
    string? pending;

    /// <summary>集めるの作業フォルダー（道具・アイコン・保存履歴・サムネイル）。</summary>
    public static string CollectFolder(string dataFolder) => Path.Combine(dataFolder, "collect");

    /// <summary>サイトのログイン状態（WebView2 のプロフィール）。自作アプリの決まりで .ksanhub\MediaShelf\webview の下。</summary>
    public static string BrowserFolder(string dataFolder) => Path.Combine(dataFolder, "webview", "collect");

    /// <summary>
    /// 移した画面の色と部品（CollectTheme.xaml）を、アプリ全体の資源に入れておく。ふだんは App.xaml.cs が起動のときに入れている。
    /// 見本の画面・テストのように MediaShelf の App を通らないときは、ここで入れる（移した画面はアプリ全体の資源から探すため）。
    /// </summary>
    void EnsureTheme()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var theme = () => new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) };
        if (!app.Dispatcher.CheckAccess())
            Resources.MergedDictionaries.Add(theme()); // テストで別のスレッドの App があるときは、この画面の中だけに入れる
        else if (app.TryFindResource("MediaPickHeading") is null)
            app.Resources.MergedDictionaries.Add(theme());
    }

    public CollectView(ShellViewModel shell, string dataFolder)
    {
        EnsureTheme();
        this.shell = shell;
        this.dataFolder = dataFolder;
        Background = Brushes.Transparent; // 地は窓の本体の面（ShellView の MainPanel）。背景の画像が透けるように、重ねて塗らない
        Content = root;
        if (CollectTakeover.IsOwned(dataFolder))
            Start();
        else
            ShowWelcome();
    }

    /// <summary>開く画面を切り替える（「サイト」か「AIのサイト」。「ダウンロード」は、サイトと右の欄）。</summary>
    public void Show(string page)
    {
        if (pending is not null && (page == ShellViewModel.CreateSitesLabel) != (pending == ShellViewModel.CreateSitesLabel))
            origin.Clear(); // 「サイト」と「AIのサイト」を行き来した
        pending = page;
        if (bar is null)
            return;
        if (page == ShellViewModel.DownloadsLabel)
            ShowArrivalPanel(true);
        if (page == ShellViewModel.CreateSitesLabel) // 作る › AIのサイト: 最後に見ていた AI のサイト
        {
            if ((lastCreateSite ?? CreateSites.All.Select(s => s.Name).FirstOrDefault(n => pages.Any(p => p.Name == n))) is { } ai)
                Select(ai);
            return;
        }
        // 「サイト」は最後に見ていたサイト（2026-12-15: 前は「ダウンロード」を開いて戻ると、いつも最初のサイトになっていた）。
        // 起動して初めてのときは、並びの最初のサイト
        Select(lastSite ?? pages[0].Name);
        Site?.Enter();
    }

    /// <summary>ほかの画面（作者別・即売会など）からサイトを開いたときの、戻り先。サイトを移っても残し、ほかの画面へ移ったら忘れる（<see cref="Leave"/>）。</summary>
    readonly ReturnPoint origin = new();

    /// <summary>サイトの画面から、ほかの画面へ移った（タブを切り替えただけのときは呼ばない）。</summary>
    internal void Leave() => origin.Clear();

    /// <summary>最後に見ていたサイト（集めるの）と、AI のサイト（作るの）。</summary>
    string? lastSite, lastCreateSite;

    // ───────────── 引き継ぎ ─────────────

    void ShowWelcome()
    {
        root.Children.Clear();
        var panel = new StackPanel { MaxWidth = 620, Margin = new Thickness(32, 40, 32, 32), HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(new TextBlock { Text = "集める", FontSize = 26, FontWeight = FontWeights.Bold, Foreground = Themes.Palette.Brush("Text") });
        panel.Children.Add(new TextBlock
        {
            Text = "サイトで作品を選んで保存する機能です（MediaPick から移しました）。保存した作品は、再走査しなくてもライブラリと新着の整理に入ります。",
            TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = Themes.Palette.Brush("SubtleText"), Margin = new Thickness(0, 10, 0, 0),
        });
        panel.Children.Add(new TextBlock
        {
            Text = "始めると、MediaPick のデータ（作者・保存済み・待っているダウンロード・再生リスト）、yt-dlp と ffmpeg、サイトのログイン状態を MediaShelf に写します。"
                + "MediaPick のデータは消しません。ただしこれ以降は、MediaPick で保存したものは MediaShelf に取り込みません（集めるのは MediaShelf だけにしてください）。",
            TextWrapping = TextWrapping.Wrap, FontSize = 14, Foreground = Themes.Palette.Brush("SubtleText"), Margin = new Thickness(0, 10, 0, 0),
        });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Foreground = Themes.Palette.Brush("Warning"), Margin = new Thickness(0, 12, 0, 0) };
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
            store = new Store(Path.Combine(dataFolder, CollectImport.FileName)) { MediaFolder = shell.SaveFolderOf };
            CollectImport.MarkOwned(store);
            shell.AdoptSaveFolders(store);
            store.PruneBatches(TimeSpan.FromDays(7));
        }
        catch (Exception ex)
        {
            root.Children.Add(new TextBlock { Text = "集めるのデータを開けません：" + ex.Message, Foreground = Themes.Palette.Brush("Text"), Margin = new Thickness(32) });
            return;
        }
        var thumbs = new ThumbnailCache(Path.Combine(folder, "thumbs"));
        downloads = new DownloadService(store, Dispatcher, thumbs, folder)
        {
            // 2026-12-17: 入れるメディアにまだフォルダーがなければ、保存を始める前に作ってメディアに足す
            EnsureFolder = source => Dispatcher.InvokeAsync(() => shell.EnsureSaveFolderAsync(store, source)).Task.Unwrap(),
        };
        downloads.Notice += text => Dispatcher.BeginInvoke(() => SetStatus(text));
        downloads.AutoPaused += (source, message) => Dispatcher.BeginInvoke(() => SetStatus($"{Sources.DisplayName(source)}：{message}"));
        downloads.AutoResumed += source => Dispatcher.BeginInvoke(() => SetStatus($"{Sources.DisplayName(source)} の保存を自動で再開しました。"));
        // 保存が終わったら、再走査を待たずにライブラリへ入れる
        downloads.Changed += (source, id) => Dispatcher.BeginInvoke(() =>
        {
            if (downloads.Find(source, id) is { State: DownloadState.Completed, Path: { } path })
                _ = shell.TakeInSavedAsync([path]);
            shell.OnDownloadsChanged();
        });

        CleanupPartialFiles(store, downloads);
        icons = new SiteIcons(Path.Combine(folder, "icons"));

        // アーティストの画面（段階4）: 作者のアイコン・アカウントの自動の足し・作品を作者のフォルダーへ移す
        pawchive = new PawchiveDirectory(folder, downloads.Log);
        var avatars = new CreatorAutoFill(folder, store, downloads, pawchive);
        var mover = new CreatorWorksMover(store, downloads, SetStatus);
        this.mover = mover;
        mover.PathsMoved += paths => Dispatcher.BeginInvoke(() => _ = shell.TakeInSavedAsync(paths));
        downloads.AuthorNamed += () => _ = mover.UseLocalNamesAsync(ask: false);
        avatars.StartBrowser = InitializeBrowsersAsync;
        avatars.LookedUp += found => Dispatcher.BeginInvoke(() =>
        {
            SetStatus(found.Text);
            if (found.Added.Count > 0 || found.Elsewhere.Count > 0)
                creatorTools?.RaiseChanged();
            if (found.Added.Count > 0)
                mover.Request(found.Creator.Id); // 増えたアカウントの作品も、作者のフォルダーへ移す
        });
        creatorTools = new CreatorTools(store, avatars, new SiteIconLoader(icons), mover);
        createShoots = () => new ShootPage(shell, url => OpenFrom(shell, url, ShellViewModel.ShootLabel, () => shell.ShowNavPage(ShellViewModel.ShootLabel)),
            id => store.GetCreators().Find(c => c.Id == id), name => CreatorsOf(shell)?.Add(name),
            name => new ShootPeople(store.GetCreators()).In(name) is [var id] ? store.GetCreators().Find(c => c.Id == id)?.Accounts.FirstOrDefault(a => a.Source == Sources.X)?.AccountId : null);
        createComike = () =>
        {
            _ = CreatorsOf(shell); // 見出しのサイトの印（アイコン・右クリック・「＋」）に使う
            var page = new ComikePage(shell, store, Path.Combine(folder, "comike"), SetStatus, BrowserEnvironmentAsync,
                url => OpenFrom(shell, url, ShellViewModel.ComikeLabel, () => shell.ShowNavPage(ShellViewModel.ComikeLabel)), shell.OpenAuthorByName, ComikeThumbnailsForSnapshot, loadFace: avatars.Apply);
            page.Registered += ids =>
            {
                foreach (var id in ids)
                    mover.Request(id); // 集めるで保存した作品を、作者のフォルダーへ移す
                avatars.LookUp(store.GetCreators().Where(c => !c.LinksChecked && ids.Contains(c.Id)).Select(c => c.Id));
                creatorTools.RaiseChanged();
                shell.RestartShopNews(); // 登録した作者の店を探す
                shell.RestartEvents();
            };
            return page;
        };

        genreBook = new SiteGenreBook(folder, () => shell.ShopWatcher?.Reader, () => shell.SearchesAdultFloor);
        foreach (var (source, name, home) in SiteList)
            pages.Add((name, () =>
            {
                // 2026-11-13: 前は窓の右端までくっついていた。上の帯と同じ 16 の余白を左右にとる
                var page = new SitePage(store, downloads, source, home, SetStatus) { Margin = PageMargin, ShowFolder = path => Holder.ShowFolder(path), Blur = SiteBlur, PawchiveNames = pawchive.GetAsync, GenreBook = genreBook, FindOwned = (site, items) => shell.FindOwnedAsync(store, site, items) };
                page.RegisterCreatorRequested += RegisterCreator;
                page.ElsewhereRequested += url => OpenLinked(url, name);
                // サイトのアイコンは、ページを開いたときにブラウザが読んだものを覚える
                page.FaviconLoaded += png => { if (icons.Save(source, png) is { } image) SetIcon(source, image); };
                return page;
            }));
        pages.Add((YouTubePageName, () => new PlaylistPanel(store, downloads, folder, SetStatus) { ShowFolder = path => Holder.ShowFolder(path), ShowSavePlace = target => SavePlaceMenu.Open(shell, store, Sources.YouTube, SetStatus, RefreshFolders, target), DescribeSavePlace = () => shell.DescribeSavePlace(store, Sources.YouTube), Margin = new Thickness(8, 0, 6, 0) })); // 左右を上の帯にそろえる
        pages.Add((LoginPageName, () => new LoginPage(() => Select(YouTubePageName), SetStatus) { Margin = PageMargin }));
        // Kiln から移したサイト（2026-12-16。Kiln の統合の段階 4）。モデルのダウンロードと参考画像の保存は「作る」の生成エンジンが行う
        if (shell.Create is { } create)
        {
            foreach (var site in CreateSites.All)
                pages.Add((site.Name, () => MakeCreateSite(create, site)));
        }
        createArrivals = () => new DownloadsPage(shell, store, downloads, thumbs, SetStatus)
        {
            OpenArrivals = (path, paths, label) => _ = Holder.OpenArrivalsAsync(path, paths, label),
            OpenPage = OpenBeside,
            ShowFolder = path => Holder.ShowFolder(path),
            ShowPlaceOf = path => Holder.ShowPlaceOf(path),
            ClosePanel = () => ShowArrivalPanel(false),
        };

        // 上: サイトの帯。下: 画面と、右にダウンロードの欄
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        bar = CreateBar(downloads, icons);
        root.Children.Add(bar);
        var area = CreateArrivalPanel(store);
        Grid.SetRow(area, 1);
        root.Children.Add(area);
        if (pending is not null)
            Show(pending); // 引き継ぎの案内から始めたとき。ふだんは、作ったあとに呼ばれる Show で最初の画面を作る（作者別から来たときは、まだどれも作らない）
        UpdateSites(); // 上の段に URL の欄を出せるようになった
        if (IsLoaded)
            _ = InitializeBrowsersAsync();
        else
            Loaded += (_, _) => _ = InitializeBrowsersAsync();
        if (Application.Current is { } app && app.Dispatcher.CheckAccess())
            app.Exit += (_, _) => downloads.StopProcesses();
    }

    /// <summary>
    /// 前に閉じたときに残った途中のファイル（*.part）を保存先から片付ける（裏で 1 回だけ）。
    /// YouTube の保存待ちがあるときは、yt-dlp が続きから使うので YouTube の保存先のものは残す。
    /// </summary>
    void CleanupPartialFiles(Store store, DownloadService downloads)
    {
        var started = DateTime.Now;
        var sources = Sources.Downloadable.Concat([Dlsite.SettingSource(Dlsite.Manga), Dlsite.SettingSource(Dlsite.Video), Booth.SettingSource(Booth.Audio), Booth.SettingSource(Booth.Video)]);
        var folders = sources.Select(s => FileNames.OwnFolder(store, s)).Append(store.GetSetting(SettingKeys.SaveFolder)).OfType<string>().ToList();
        var youtube = FileNames.ResolveFolder(store, Sources.YouTube);
        var keepYouTube = youtube is not null && downloads.Jobs.Any(j => j.Source == Sources.YouTube && j.IsActive);
        // PDF にまとめる途中だった投稿は、届いている画像を使って続ける
        var staged = downloads.Jobs.Where(j => j.Source == Sources.Pawchive && j.IsActive).Select(j => PostPdf.Staged("", j.Id)).ToList();
        // 保存先を全部たどるので、裏の作業の列に並べる（動画を見ている間・休ませている間は読まない）
        shell.Jobs.Queue.AddOnce("保存の途中で残ったファイルを片付ける", JobPriority.Scheduled, turns =>
        {
            var reads = new JobReads(turns);
            var count = 0;
            foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    reads.Read(folder, () => count += BackgroundIo.Run(() => PartialFiles.Cleanup([folder], started,
                        file => staged.Any(end => file.EndsWith(end, StringComparison.OrdinalIgnoreCase)) || keepYouTube && file.StartsWith(Path.GetFullPath(youtube!).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase),
                        () => { turns.Cancel.ThrowIfCancellationRequested(); JobPause.Checkpoint(); })));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (count > 0)
                Dispatcher.BeginInvoke(() => SetStatus($"前に閉じたときに残った、保存の途中のファイルを {count} 件片付けました。"));
            return Task.CompletedTask;
        });
    }

    /// <summary>画面の名前（サイト・YouTube）と、ダウンロードの画面の見本の様子（<see cref="DemoArrivals"/>）。</summary>
    public static IReadOnlyList<string> TabNames { get; } = [.. SiteList.Select(s => s.Name), YouTubePageName, .. CreateSites.All.Select(s => s.Name), .. DemoArrivals.Scenes];

    /// <summary>設定の画面で保存先を変えたとき、サイトの画面の保存先の表示を読み直す。</summary>
    public void RefreshFolders()
    {
        foreach (var page in created.Values)
        {
            (page as SitePage)?.RefreshFolder();
            (page as PlaylistPanel)?.RefreshFolder();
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
        if (app is not null && app.Dispatcher.CheckAccess() && app.TryFindResource("MediaPickHeading") is null)
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) });
        var folder = CollectFolder(dataFolder);
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(dataFolder, CollectImport.FileName)) { MediaFolder = shell.SaveFolderOf };
        shell.AdoptSaveFolders(store);
        var panel = new SettingsPanel(store, folder, text => shell.StatusText = text, shell);
        if (app is null || !app.Dispatcher.CheckAccess())
            panel.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Collect/Ui/CollectTheme.xaml", UriKind.Relative) });
        panel.Saved += saved;
        panel.DlsiteMover = moves => shell.MoveDlsiteWorksAsync(store, moves); // 移した DLsite の作品は、ライブラリでも同じ作品のまま新しい場所へ
        return panel;
    }

    /// <summary>画面を選ぶ（見本の画面・テスト用）。</summary>
    public void SelectTab(string name) => Select(name);

    /// <summary>見本の画面: ダウンロードの画面に、架空の届いたもの・保存中のものを並べる。保存は始めない。</summary>
    internal async Task ShowDemoArrivalsAsync(string? scene)
    {
        if (downloads is null || store is null)
            return;
        shell.BlurEnabled = DemoArrivals.IsBlurred(scene);
        DemoArrivals.Fill(store, downloads, CollectFolder(dataFolder), scene);
        Select(NameOf(Sources.Hitomi));
        ShowDemoPageBar();
        ShowArrivalPanel(true, save: false);
        if (Downloads is { } page)
        {
            await page.LoadAsync();
            await DemoArrivals.PoseAsync(page, downloads, scene);
        }
    }

    /// <summary>見本の画面: AIのサイトの右の欄に、架空のモデルと参考画像のダウンロードを出す。</summary>
    internal void ShowDemoModelDownloads()
    {
        if (shell.Create is { } create)
            DemoKiln.AddDownloads(create);
        (Screen as CreateSitePage)?.ToggleDownloads();
    }

    /// <summary>YouTube のログインのページ（設定から開く。サイトの帯には並べない）。</summary>
    const string LoginPageName = "YouTube にログイン";

    /// <summary>
    /// 画面（なければ作って、隠したまま置く。見えたときに、サイトはブラウザを起動する）。始めていない・名前が違うときは null。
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
        if (page is ISiteScreen screen)
            screen.Changed += () => { if (current == name && IsVisible) UpdateSites(); }; // 見ていない間の分は、次に出したとき（Select）に
        PageCreated?.Invoke(name, page);
        return page;
    }

    void Select(string name)
    {
        if (PageOf(name) is not { } selected)
            return;
        current = name;
        if (IsCreateSite(name))
            lastCreateSite = name;
        else if (name != LoginPageName)
            lastSite = name;
        foreach (var page in created.Values.ToList())
            page.Visibility = page == selected ? Visibility.Visible : HiddenState(page);
        FitArrivalPanel();
        UpdateSites();
    }

    /// <summary>サイトの画面の余白（上の帯の左右と合わせる）。</summary>
    static readonly Thickness PageMargin = new(16, 0, 16, 12);

    /// <summary>
    /// 選んでいないサイトの画面は Hidden（前から。2026-11-17 からブラウザは画面が見えたときに起動するので、隠れた画面を裏で読み込むことはない）。
    /// </summary>
    static Visibility HiddenState(FrameworkElement page) => page is SitePage or LoginPage or CreateSitePage ? Visibility.Hidden : Visibility.Collapsed;

    /// <summary>ブラウザを起動したサイトの画面。</summary>
    readonly HashSet<FrameworkElement> started = [];

    /// <summary>
    /// サイトの画面が見えていれば、その画面のブラウザを起動する（まだなら。画面が見えたときと、ブラウザの準備ができたときに呼ぶ）。
    /// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 前は集めるの画面を作ると（作者別を開いたときも）、
    /// 7 つのサイトのブラウザを一度に起動し、見ていないサイトのページも裏で読み込んで動かし続けていた。
    /// 今は見えた画面のものだけを起動する。保存は DownloadService が自分の見えないブラウザで行うので、サイトの画面を起動していなくても止まらない。
    /// </summary>
    void StartBrowser(FrameworkElement page)
    {
        if (page is not (SitePage or LoginPage or CreateSitePage) || environment is not { } env || !page.IsVisible || !started.Add(page))
            return;
        if (page is SitePage site)
            _ = InitializeSiteAsync(site, env);
        else if (page is LoginPage login)
            _ = InitializeLoginAsync(login, env);
        else if (page is CreateSitePage made)
            _ = InitializeCreateSiteAsync(made, env);
    }

    Task? browsersStarting;

    /// <summary>ブラウザの環境を作る（1 回だけ。同時に呼ばれたら同じものを待つ。失敗したら、次に呼ばれたときにまた試す）。</summary>
    internal async Task InitializeBrowsersAsync()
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
            environment = await CreateEnvironmentAsync(browser, options);
            downloads.Attach(environment, BrowserOwner());
            _ = creatorTools?.Avatars.LookUpMissedAsync();
            _ = mover?.UseLocalNamesAsync(ask: true); // 前に英字の名前のフォルダーへ保存した分（2027-01-01）
            foreach (var page in created.Values.ToList())
                StartBrowser(page); // 見えている画面だけ。ほかの画面は、見えたときに起動する
        }
        catch (Exception ex)
        {
            SetStatus("ブラウザ（WebView2）を起動できません：" + ex.Message);
        }
    }

    /// <summary>
    /// 保存のための見えないブラウザの親の窓。アプリではメインの窓（2026-11-25: この画面は分けた窓へも移るので、
    /// 置いた窓を親にすると、その窓を閉じたときに保存のブラウザも壊れる）。メインの窓がなければ（見本の画面・テスト）この画面を置いた窓。
    /// </summary>
    IntPtr BrowserOwner()
    {
        var main = Application.Current is { } app && app.Dispatcher.CheckAccess() && app.MainWindow is MainWindow mainWindow
            ? new WindowInteropHelper(mainWindow).Handle : IntPtr.Zero;
        return main != IntPtr.Zero ? main
            : PresentationSource.FromVisual(this) is HwndSource source ? source.Handle : new WindowInteropHelper(Window.GetWindow(this)).Handle;
    }

    async Task InitializeSiteAsync(SitePage site, CoreWebView2Environment env)
    {
        try { await site.InitializeAsync(env); }
        catch (Exception ex) { SetStatus($"{Sources.DisplayName(site.Source)} の画面を開けません：" + ex.Message); }
    }

    async Task InitializeCreateSiteAsync(CreateSitePage site, CoreWebView2Environment env)
    {
        try { await site.InitializeAsync(env); }
        catch (Exception ex) { SetStatus($"{site.Site.Name} の画面を開けません：" + ex.Message); }
    }

    CreateSitePage MakeCreateSite(CreateHub hub, CreateSite site)
    {
        var page = new CreateSitePage(shell, hub, site, SetStatus) { Margin = PageMargin };
        page.FaviconLoaded += png => { if (icons!.Save(site.Source, png) is { } image) SetIcon(site.Source, image); };
        page.ElsewhereRequested += url => OpenCreateSite(url);
        return page;
    }

    /// <summary>Kiln から移したサイトのページを、そのサイトの画面で開く。そのサイトでなければ false。</summary>
    internal bool OpenCreateSite(string url)
    {
        if (CreateSites.Of(url) is not { } site || PageOf(site.Name) is not CreateSitePage page)
            return false;
        if (Holder.CollectPageName != ShellViewModel.CreateSitesLabel)
            Holder.ShowNavPage(ShellViewModel.CreateSitesLabel); // AI のサイトは「作る」に出す
        Select(site.Name);
        page.Navigate(url);
        return true;
    }

    async Task InitializeLoginAsync(LoginPage login, CoreWebView2Environment env)
    {
        try { await login.InitializeAsync(env); }
        catch (Exception ex) { SetStatus("ログインのページを開けません：" + ex.Message); }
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
    /// 「集める」で保存した作品（files）なら、投稿者のアカウントも保存の記録から入れる。そのアカウントの作者がもういれば、その名前を返す。
    /// 登録した名前を返す（キャンセル・集めるを引き継いでいないときは null）。保存済みの作品の移動は <see cref="MoveRegisteredWorks"/> まで待つ。
    /// </summary>
    public async Task<string?> RegisterAuthorAsync(Window? owner, string name, bool adult, IReadOnlyList<string> files)
    {
        if (store is null || downloads is null)
            return null;
        var key = name.Trim();
        var (creators, posters) = await Task.Run(() => (store.GetCreators(), store.AccountsOfFiles(files)));
        var known = creators.FirstOrDefault(c => c.Accounts.Any(a => posters.Any(p => p.Source == a.Source && p.AccountId == a.AccountId)))
            ?? (key.Length > 0 ? creators.FirstOrDefault(c => string.Equals(c.Name.Trim(), key, StringComparison.OrdinalIgnoreCase)) : null);
        if (known is { } existing)
        {
            SetStatus($"「{existing.Name}」はもう作者に登録してあります。");
            return existing.Name;
        }
        AccountRef? x = null;
        if (key.Length > 0 && !posters.Any(p => p.Source == Sources.X))
        {
            await InitializeBrowsersAsync(); // 集めるの画面をまだ開いていなければ、ここでブラウザを起動する
            if (downloads.BrowserReady)
            {
                SetStatus($"X で「{key}」を探しています…");
                x = await downloads.FindXAccountAsync(key, CancellationToken.None);
                SetStatus(x is null ? $"X で「{key}」のアカウントは見つかりませんでした（X にログインしていないと探せません）。" : $"X で {x.Url} が見つかりました。");
            }
        }
        if (CreatorDialog.Add(owner, store, x is null ? posters : [.. posters, x], key, adult) is not { Id: var id })
            return null;
        var saved = store.GetCreators().FirstOrDefault(c => c.Id == id)?.Name ?? key;
        creatorTools?.Avatars.LookUp([id], ask: true);
        creatorTools?.RaiseChanged();
        shell.RestartShopNews();
        registered.Add(id);
        return saved;
    }

    readonly List<long> registered = [];

    /// <summary>新着の整理で登録した作者の、集めるで保存した作品を作者のフォルダーへ移す（新着の整理が選んだ作品を移し終えてから呼ぶ。同じファイルを 2 か所から動かさない）。</summary>
    public void MoveRegisteredWorks()
    {
        foreach (var id in registered)
            mover?.Request(id);
        registered.Clear();
    }

    /// <summary>サイトの画面の「作者に登録」。登録済みなら、その作者のページを出す。</summary>
    void RegisterCreator(string url, string? title, bool cosplayer) => CreatorsOf(Holder)?.RegisterFromPage(url, title, cosplayer);

    /// <summary>
    /// 作者別・作者のページから URL を開く。対応サイトはそのサイトの画面、ほかはいつものブラウザー。帯の「〇〇に戻る」で、元の画面（その作者のページ）に戻る。
    /// </summary>
    internal void OpenFromCreators(ShellViewModel window, string url)
    {
        var (label, back) = AuthorPlace(window);
        OpenFrom(window, url, label, back);
    }

    /// <summary>今の作者別・作者のページの、「〇〇に戻る」の名前と戻り方。</summary>
    static (string Label, Action Back) AuthorPlace(ShellViewModel window)
    {
        var from = window.SelectedNav;
        return (window.IsAuthorView ? window.AuthorViewName : ShellViewModel.AuthorsLabel, () => window.SelectedNav = from);
    }

    /// <summary>サイドバーの画面（お役立ち情報など）から URL を開く。帯の「〇〇に戻る」で、その画面へ戻る。</summary>
    internal void OpenFromPage(ShellViewModel window, string url, string label) => OpenFrom(window, url, label, () => window.ShowNavPage(label));

    /// <summary>お役立ち情報を読むブラウザー。</summary>
    internal IGuideBrowser CreateGuideBrowser() => new EventGuideBrowser(BrowserEnvironmentAsync);

    /// <summary>ほかの画面（作者別・コミケモード）から URL を開く。window は頼んだ窓（サイトの画面もその窓に出す）、label は「〇〇に戻る」の名前、back は戻り方。</summary>
    void OpenFrom(ShellViewModel window, string url, string label, Action back)
    {
        if (!SiteList.Any(s => SitePage.IsUrlOf(s.Source, url)) && CreateSites.Of(url) is null)
        {
            if (Misskey.LooksLikePage(url))
                _ = AskAsync();
            else
                Outside();
            return;
        }
        window.ShowNavPage(CreateSites.Of(url) is null ? ShellViewModel.SitesLabel : ShellViewModel.CreateSitesLabel);
        if (SiteList.FirstOrDefault(s => SitePage.IsUrlOf(s.Source, url)).Name is { } name && PageOf(name) is SitePage site)
        {
            Select(name);
            site.Open(url);
        }
        else
            OpenCreateSite(url);
        ReturnTo(window, label, back);

        async Task AskAsync()
        {
            if (await KnowMisskeyAsync(url))
                OpenFrom(window, url, label, back);
            else
                Outside();
        }

        void Outside()
        {
            CreatePages.OpenUrl(url); // 対応していないサイトは、いつものブラウザーで
            SetStatus("いつものブラウザーで開きました：" + url);
        }
    }

    /// <summary>帯に「〇〇に戻る」を出す（サイトの画面を出したあとに呼ぶ）。サイトをほかの窓に出していたら、戻るときに頼んだ窓を前に出す。</summary>
    void ReturnTo(ShellViewModel window, string label, Action back) => origin.Arm(label, () =>
    {
        back();
        if (!ReferenceEquals(Holder, window))
            window.Group?.RequestActivate(window);
    });

    /// <summary>設定の「YouTube にログイン」（呼ぶ側が先に集めるの画面を出しておく）。</summary>
    public void OpenLogin(string url)
    {
        if (PageOf(LoginPageName) is not LoginPage page)
            return;
        page.Open(url);
        Select(LoginPageName);
    }

    /// <summary>X の投稿を、保存の予約ではなくページとして開く。</summary>
    public void OpenXPage(string url)
    {
        if (PageOf(NameOf(Sources.X)) is not SitePage page)
            return;
        Select(NameOf(Sources.X));
        page.Open(url);
    }

    /// <summary>作者の画面の「全部保存」。そのサイトの画面で作者ページを開き、いつもの「全部保存」を始める。</summary>
    void StartBulk(ShellViewModel window, string source, string url, string name)
    {
        if (SiteList.FirstOrDefault(s => s.Source == source).Name is not { } tab || PageOf(tab) is not SitePage site)
            return;
        var (label, back) = AuthorPlace(window);
        window.ShowNavPage(ShellViewModel.SitesLabel);
        Select(tab);
        site.Open(url);
        ReturnTo(window, label, back);
        site.StartBulk(url, name);
    }
}
