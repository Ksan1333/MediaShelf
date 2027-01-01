using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの画面の帯・URL の欄（2026-12-16 ユーザー希望「サイト、ダウンロードのUIを刷新できないか？」）。
/// 前は サイトのタブ・操作の段・URL の段 が 3 段あった。今は画面の上の帯（<see cref="SiteBar"/>）1 段で、
/// 戻る・進む・更新と URL は上の段（ほかの画面の ← → ⟳ と検索欄の場所。<see cref="ISiteBrowser"/>・<see cref="PlaceParts"/>）。
/// </summary>
public sealed partial class CollectView : ISiteBrowser
{
    const string YouTubePageName = "YouTube";

    SiteBar? bar;

    /// <summary>今出している画面の名前。</summary>
    string current = "";

    /// <summary>サイトのアイコン（提供元ごと）。</summary>
    readonly Dictionary<string, ImageSource> siteIcons = [];

    /// <summary>今出しているブラウザの画面（YouTube なら null）。</summary>
    ISiteScreen? Screen => created.GetValueOrDefault(current) as ISiteScreen;

    SitePage? Site => Screen as SitePage;

    /// <summary>この画面を出している窓（2 つ目の窓へ移していれば、その窓）。</summary>
    ShellViewModel Holder => shell.Group?.CollectHolder ?? shell;

    static string NameOf(string source) => SiteList.First(s => s.Source == source).Name;

    /// <summary>画面の名前 → 提供元（ログインのページは空）。</summary>
    static string SourceOf(string name) => name == YouTubePageName ? Sources.YouTube
        : SiteList.FirstOrDefault(s => s.Name == name).Source ?? CreateSites.All.FirstOrDefault(s => s.Name == name)?.Source ?? "";

    // ───────────── 帯 ─────────────

    SiteBar CreateBar(DownloadService downloads, SiteIcons icons)
    {
        foreach (var source in SiteList.Select(s => s.Source).Append(Sources.YouTube).Concat(CreateSites.All.Select(s => s.Source)))
        {
            if (icons.Load(source) is { } image)
                siteIcons[source] = image;
        }
        if (!siteIcons.ContainsKey(Sources.YouTube))
            _ = DownloadYouTubeIconAsync(icons); // YouTube の画面はブラウザではないので、ここで読む

        SiteMark.Icon = source => siteIcons.GetValueOrDefault(source);
        var made = new SiteBar { Margin = new Thickness(16, 0, 16, 10), Icon = SiteMark.Icon };
        made.SiteChosen += ChooseSite;
        made.SiteMenuRequested += ShowSiteMenu;
        made.ReturnChosen += origin.ReturnNow;
        made.SiteReturnChosen += () => Screen?.ReturnNow();
        origin.Changed += UpdateBar;
        made.ArrivedChosen += ShowArrived;
        made.ConfirmChosen += () => _ = Site?.FinishAsync();
        made.ItemChosen += () => Screen?.PressItem();
        made.BulkChosen += () => Site?.PressBulk();
        made.SiteModeChosen += () => Site?.ShowSite();
        made.FolderChosen += () => Screen?.PickFolder(); // 入れるメディアがないときだけ出る
        made.HideChanged += SetHides;
        made.PanelChosen += () => (Screen as CreateSitePage)?.TogglePanel();
        made.MoreRequested += ShowMoreMenu;

        // 届いた数・保存中の数。まとめて保存したときに何度も数え直さないように、少し待ってから 1 度だけ
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => { timer.Stop(); if (IsVisible) UpdateBar(); }; // 見ていない間の分は、次に出したとき（Select）にまとめて
        downloads.Changed += (_, _) => Dispatcher.BeginInvoke(timer.Start);
        if (shell.Create is { } create)
            create.DownloadsChanged += timer.Start;

        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(ShellViewModel.BlurEnabled) or nameof(ShellViewModel.BlurFrom) or nameof(ShellViewModel.BlurStrength) or nameof(ShellViewModel.RevealOnHover)))
                return;
            foreach (var page in created.Values.OfType<SitePage>())
                page.Blur = SiteBlur;
        };
        SetUpAddress();
        return made;
    }

    async Task DownloadYouTubeIconAsync(SiteIcons icons)
    {
        if (await icons.DownloadAsync(Sources.YouTube, "https://www.youtube.com/favicon.ico") is { } image)
            SetIcon(Sources.YouTube, image);
    }

    void SetIcon(string source, ImageSource image)
    {
        siteIcons[source] = image;
        bar?.RefreshIcon(source);
    }

    /// <summary>帯・URL の欄・← → ⟳ を、今の画面に合わせる。</summary>
    void UpdateSites()
    {
        UpdateBar();
        UpdateAddress();
        BrowserChanged?.Invoke();
    }

    /// <summary>並べた作品の絵のぼかし（ダウンロードの欄と同じ決まり）。</summary>
    (double Radius, bool RevealOnHover) SiteBlur => (shell.BlurEnabled && shell.BlurFrom <= AgeRating.R18 ? shell.BlurRadius : 0, shell.RevealOnHover);

    static bool IsCreateSite(string name) => CreateSites.All.Any(s => s.Name == name);

    void UpdateBar()
    {
        if (bar is null || downloads is null || current is "")
            return;
        var (screen, site) = (Screen, Site);
        var today = DownloadDay.Today;
        var arrived = downloads.Jobs.Where(j => j is { State: DownloadState.Completed, Path: not null, CompletedAt: { } at } && DownloadDay.Of(at) == today).ToList();
        // 作る › AIのサイトでは AI のサイトだけ、集める › サイトでは AI のサイトを出さない（2026-12-22）
        var ai = IsCreateSite(current);
        Holder.ListsModelDownloads = ai && (screen as CreateSitePage)?.ShowsDownloads == true;
        bar.Show(new SiteBarView
        {
            Sites = [.. pages.Select(p => p.Name).Where(name => name != LoginPageName && IsCreateSite(name) == ai).Select(name => new SiteTab(name, SourceOf(name)))],
            Panel = (screen as CreateSitePage)?.IsPanelOpen,
            Current = current,
            Return = origin.Armed ? origin.Label : null,
            SiteReturn = screen?.ReturnLabel,
            IsBrowser = screen is not null,
            IsList = screen?.IsList == true,
            IsLoading = screen?.IsLoading == true,
            Page = screen?.Page,
            CanFinish = screen?.CanFinish == true,
            CanHide = site?.CanHide == true,
            Hide = site?.Hides == true,
            NeedsFolder = screen?.NeedsFolder == true,
            ItemLabel = screen?.ItemLabel ?? "",
            ItemDone = screen?.ItemDone ?? "",
            SavesAgain = screen?.SavesAgain ?? false,
            // AI のサイトでは届いたものを出さず、同じ場所にモデルと参考画像の「ダウンロード」を出す（2026-12-22）
            IsModels = ai,
            Arrived = ai ? 0 : arrived.Count,
            Waiting = ai ? shell.Create?.ActiveDownloads ?? 0 : downloads.Jobs.Count(j => j.IsActive),
            Thumbs = ai ? [] : [.. arrived.OrderByDescending(j => j.CompletedAt).Take(12).Select(j => j.Thumbnail).OfType<ImageSource>().Take(3)],
            IsArrivals = ai ? (screen as CreateSitePage)?.ShowsDownloads == true : IsArrivalPanelOpen,
        });
    }

    /// <summary>見本の画面: 表示しているサイトに、架空のページの状態を出す（ページの中身はブラウザが別の窓に描くので写らない）。</summary>
    /// <param name="kind">site-item（作品）・site-stopped（整理でよく消す作者の作品）・site-creator（作者）・site-list（確認・保存の一覧）・site-loading（読み込み中）。ほかは一覧のページ。</param>
    internal void ShowDemoPageBar(string? kind = null)
    {
        if (Screen is CreateSitePage made)
        {
            DemoKiln.Pose(made, kind);
            UpdateSites();
            return;
        }
        if (Site is not { } site)
            return;
        if (kind == "site-list")
        {
            // 架空の、まだ見ていない作品
            store!.Import(Enumerable.Range(1, 9).Select(i => new CandidateInput { Source = Sources.ItemsOf(site.Source), ExternalId = (600000 + i).ToString(), Title = $"架空の作品 {i}", AddedAt = DateTimeOffset.Now, Pages = 20 + i * 3 }));
            site.ShowList();
        }
        else if (kind != "site-loading")
        {
            if (kind is not ("site-item" or "site-stopped" or "site-video-info") && downloads is not null)
                site.ShowDemoItems(DemoArrivals.SiteItems(store!, downloads, Sources.ItemsOf(site.Source), seen: kind == "site-creator" ? 0 : 7));
            site.ShowDemo(kind switch
            {
                "site-item" => new PageBarState(SitePageKind.Item, Bulk: "架空の作者", Item: SiteItemState.Busy, Percent: 62),
                "site-video-info" => new PageBarState(SitePageKind.None),
                "site-stopped" => new PageBarState(SitePageKind.Item, Bulk: "架空の作者", Item: SiteItemState.Stopped),
                "site-creator" => new PageBarState(SitePageKind.Creator, Shown: 24, Fresh: 24, Next: 2, Bulk: site.Source == Sources.Booth ? PageBarState.Library : "架空の作者"),
                _ => new PageBarState(SitePageKind.List, Shown: 25, Fresh: 18, Seen: 7, Next: 2),
            });
        }
        UpdateSites();
    }

    /// <summary>品番のページを今のサイトの画面に開き、そのページの情報を作品に入れる段を出す。帯の「〇〇に戻る」で、頼んだ画面へ戻る。</summary>
    internal void OpenVideoInfo(ShellViewModel window, VideoInfoRequest request)
    {
        var from = window.SelectedNav;
        window.ShowNavPage(ShellViewModel.SitesLabel);
        if (!IsReady)
            return; // 集めるを始める前は、案内が出る
        if (Site is null)
            Select(SiteList[0].Name);
        if (Site is not { } site)
            return;
        site.Open(request.Url);
        site.ReadInfoFor(request);
        ReturnTo(window, from?.Label ?? "ライブラリ", () => window.SelectedNav = from!);
    }

    /// <summary>見本の画面：品番のページから、情報を入れる段。</summary>
    internal void ShowDemoVideoInfo() => Site?.ShowInfo(new VideoInfoBar("KAKU-012 架空の海の記録", [("題名", "架空の海の記録"), ("出演者", "見本 花子、架空 さくら"), ("メーカー", "架空メーカー"), ("シリーズ", "架空の記録"), ("ジャンル", "ドキュメンタリー、海、旅"), ("発売日", "2026-10-10")]));

    /// <summary>今のサイトで並べている作品（見本の画面・テスト）。</summary>
    internal SiteItemsView? SiteItems => Site is { ShowsItems: true } site ? site.ItemsView : null;

    // ───────────── 押したとき ─────────────

    /// <summary>アイコンを押した: 別のサイトならその画面、今のサイトをもう一度なら最初のページ。</summary>
    void ChooseSite(string name)
    {
        if (name == current)
        {
            Site?.GoHome();
            (Screen as CreateSitePage)?.GoHome();
            return;
        }
        Select(name);
        Site?.Enter();
    }

    /// <summary>帯の右端のボタン: 右の欄のダウンロードを出す・閉じる。</summary>
    void ShowArrived()
    {
        if (Screen is CreateSitePage made)
            made.ToggleDownloads();
        else
            ShowArrivalPanel(!IsArrivalPanelOpen);
    }

    void SetHides(bool hide)
    {
        if (Site is not { } site)
            return;
        site.SetHides(hide);
        foreach (var page in created.Values.OfType<SitePage>())
            page.PushMode();
        UpdateBar();
    }

    // ───────────── メニュー ─────────────

    ContextMenu MenuAt(FrameworkElement target) => new() { PlacementTarget = target, Placement = PlacementMode.Bottom, Style = (Style)bar!.FindResource("DarkContextMenu") };

    static void Add(ContextMenu menu, string text, Action act, bool? isChecked = null, bool isEnabled = true)
    {
        var item = new MenuItem { Header = text.Replace("_", "__"), IsChecked = isChecked == true, IsEnabled = isEnabled };
        item.Click += (_, _) => act();
        menu.Items.Add(item);
    }

    /// <summary>サイトのアイコンの右クリック。</summary>
    void ShowSiteMenu(string name, FrameworkElement target)
    {
        if (!SiteList.Any(s => s.Name == name))
            return;
        var menu = MenuAt(target);
        Add(menu, "最初のページを開く", () =>
        {
            Select(name);
            Site?.GoHome();
        });
        menu.IsOpen = true;
    }

    /// <summary>帯の「…」。</summary>
    void ShowMoreMenu(FrameworkElement target)
    {
        if (Screen is not { } screen)
            return;
        var menu = MenuAt(target);
        if (screen is CreateSitePage made)
        {
            Add(menu, "右の欄を出す", made.TogglePanel, made.IsPanelOpen);
            Add(menu, "既定のブラウザーで開く", () => CreatePages.OpenUrl(made.Address), isEnabled: made.Address.Length > 0);
            Add(menu, "最初のページを開く", made.GoHome);
            menu.Items.Add(new Separator());
            Add(menu, "モデルの置き先（ComfyUI の models）を開く", made.OpenFolder, isEnabled: made.FolderText.Length > 0);
            Add(menu, "設定の「作る」を開く", made.PickFolder);
            menu.IsOpen = true;
            return;
        }
        if (screen is not SitePage { Source: var source })
        {
            Add(menu, "YouTube に戻る", screen.ReturnNow);
            menu.IsOpen = true;
            return;
        }
        Add(menu, "このページの人を作者に登録…", screen.RegisterCreator, isEnabled: !screen.IsList);
        if (Site is { } site)
        {
            menu.Items.Add(new Separator());
            if (site is { IsList: false, Page: { Shown: > 0 } page })
                Add(menu, $"並んでいる {page.Shown}件を確認済みにする", () => _ = site.FinishAsync(), isEnabled: site.CanFinish);
            if (site is { CanHide: true, IsList: false })
                Add(menu, "作品を並べず、サイトのページをそのまま見る", () => site.IsPlain = !site.IsPlain, site.IsPlain);
            Add(menu, site.CanHide ? "もう見た作品を隠す" : "もう見た作品を薄くする", () => SetHides(!site.Hides), site.Hides);
            menu.Items.Add(new Separator());
            if (site.Stopped is { } stopped)
                Add(menu, $"止めたページを開く（{new Uri(stopped).Host}）", () => site.Open(stopped));
            Add(menu, "最初のページを開く", site.GoHome);
            if (site.Search is not null)
                Add(menu, "いつもこの検索で開く", site.KeepSearch, site.KeepsSearch, site is { IsList: false, ShowsSearch: true });
            Add(menu, site.IsList ? "サイトに戻る" : "確認したもの・保存したものの一覧", site.IsList ? site.ShowSite : site.ShowList);
        }
        menu.Items.Add(new Separator());
        if (store is not null)
        {
            foreach (var place in SavePlaceMenu.SourcesOf(source))
                menu.Items.Add(SavePlaceMenu.Create(shell, store, place, SetStatus, RefreshFolders, () => Window.GetWindow(this)));
        }
        Add(menu, "入れ先のフォルダーを開く", screen.OpenFolder, isEnabled: !screen.NeedsFolder);
        Add(menu, "Chrome の拡張機能を使う…", () => Holder.ShowSettings(ShellViewModel.ExtensionSettings));
        menu.IsOpen = true;
    }

    /// <summary>長い場所は、ドライブと最後の 2 つだけにする。</summary>
    internal static string Shorten(string path)
    {
        var parts = path.TrimEnd('\\').Split('\\');
        return path.Length <= 40 || parts.Length <= 4 ? path : $@"{parts[0]}\…\{parts[^2]}\{parts[^1]}";
    }

    // ───────────── 上の段の ← → ⟳（ISiteBrowser） ─────────────

    public bool IsReady => bar is not null;

    public bool CanGoBack => Screen?.CanGoBack == true;

    public bool CanGoForward => Screen?.CanGoForward == true;

    public bool CanReload => Screen is not null;

    public event Action? BrowserChanged;

    public void GoBack() => Screen?.GoBack();

    public void GoForward() => Screen?.GoForward();

    public void Reload() => Screen?.Reload();

    // ───────────── URL の欄 ─────────────

    readonly TextBox address = new();

    /// <summary>
    /// URL の欄を、この画面を出している上の段（アドレスバー）へ入れる。ほかの窓へ移したら、移った先の場所を渡す（null なら外すだけ）。
    /// </summary>
    public void PlaceAddress(ContentControl? host)
    {
        if (address.Parent is ContentControl old)
            old.Content = null;
        if (host is not null)
            host.Content = address;
    }

    /// <summary>URL の欄へ移る（Ctrl+L）。</summary>
    public void FocusAddress() => address.Focus();

    void SetUpAddress()
    {
        address.SetResourceReference(StyleProperty, "BarSearch"); // ほかの画面の検索欄と同じ形（ShellView.xaml）
        AutomationProperties.SetName(address, "URL か、探す言葉");
        // 1 度目に押したときは、全部を選ぶ（ブラウザーと同じ）
        address.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (address.IsKeyboardFocusWithin)
                return;
            e.Handled = true;
            address.Focus();
        };
        address.GotKeyboardFocus += (_, _) => address.SelectAll();
        address.LostKeyboardFocus += (_, _) => UpdateAddress(); // 開かずに離れたら、今のページの URL に戻す
        address.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape))
                return;
            e.Handled = true;
            if (e.Key == Key.Escape || OpenTyped(address.Text))
                LeaveAddress();
        };
    }

    void LeaveAddress()
    {
        if (Screen is { } screen)
            screen.FocusPage();
        else
            Keyboard.ClearFocus();
        UpdateAddress();
    }

    void UpdateAddress()
    {
        if (address.IsKeyboardFocusWithin)
            return; // 書いている間は変えない
        var url = Screen?.Address ?? "";
        address.Text = url;
        address.Tag = "URL か、探す言葉を入れて Enter";
        address.ToolTip = (url.Length > 0 ? url + "\n" : "") + "URL を入れると開き、言葉を入れるとサイトの中を探します（Ctrl+L）";
        SearchIcon.SetGlyph(address, url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "" : url.Length > 0 ? "" : "");
    }

    /// <summary>
    /// URL の欄に入れたものを開く。X の投稿の URL（いくつでも）は、前からの動きのとおり保存を予約する。対応サイトの URL はそのサイト、
    /// YouTube の URL と ID は YouTube に追加、ほかの URL は今のサイトの画面で開く。言葉なら、今のサイトの中を探す。開けなければ false（書いたものを残す）。
    /// </summary>
    internal bool OpenTyped(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return false;
        if (text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).All(t => Sources.TryParseUrl(t, out var s, out _) && s == Sources.X))
        {
            Select(NameOf(Sources.X));
            return Site?.QueueStatusUrls(text) == true;
        }
        var url = AsUrl(text);
        if (current == YouTubePageName && url is null || url is not null && IsYouTube(url))
        {
            Select(YouTubePageName);
            if (PageOf(YouTubePageName) is not PlaylistPanel panel)
                return true;
            if (url is null && !VideoInput.IsIds(text))
                panel.Search.Find(text);
            else
                panel.AddLines(url ?? text);
            return true;
        }
        if (url is not null)
        {
            if (SiteList.FirstOrDefault(s => SitePage.IsUrlOf(s.Source, url)).Name is { } name)
            {
                Select(name);
                Site?.Open(url);
            }
            else if (Misskey.LooksLikePage(url))
                _ = OpenMaybeMisskeyAsync(url);
            else
                return OpenHere(url);
            return true;
        }
        if (Site?.Find(text) == true)
            return true;
        if (Screen is CreateSitePage made)
        {
            made.Search.Find(text);
            return true;
        }
        SetStatus(Site is null ? "URL を入れてください（https:// から始まるもの）。" : $"{current} の中は、ここから言葉では探せません。サイトの検索を使うか、URL を入れてください。");
        return false;
    }

    /// <summary>対応サイトではない URL を、AI のサイトの画面か、今のサイトの画面で開く。開けなければ false。</summary>
    bool OpenHere(string url)
    {
        if (OpenCreateSite(url))
            return true;
        if (Site is not { } here)
        {
            SetStatus("この画面では開けない URL です。上に並んでいるサイトを出してから入れてください。");
            return false;
        }
        here.Open(url);
        return true;
    }

    /// <summary>知らないサーバーの、Misskey らしいページ。Misskey なら Misskey の画面で、違えば今のサイトの画面で開く。</summary>
    async Task OpenMaybeMisskeyAsync(string url)
    {
        if (await KnowMisskeyAsync(url))
        {
            Select(NameOf(Sources.Misskey));
            Site?.Open(url);
        }
        else
            OpenHere(url);
    }

    /// <summary>Misskey らしいページのサーバーが、本当に Misskey かを確かめる。そうなら覚える（次からは確かめない）。</summary>
    async Task<bool> KnowMisskeyAsync(string url)
    {
        var host = new Uri(url).Host.ToLowerInvariant();
        SetStatus($"{host} を開いています…");
        if (!await DownloadService.IsMisskeyAsync(host))
            return false;
        store?.KnowMisskey(host);
        SetStatus($"{host} を Misskey のサーバーとして覚えました。作者のページで「全部保存」が使えます。");
        return true;
    }

    /// <summary>サイトのページで押した、ほかの対応サイトのリンクを、そのサイトの画面で開く（from は押したサイト）。</summary>
    void OpenLinked(string url, string from)
    {
        if (SiteList.FirstOrDefault(s => SitePage.IsUrlOf(s.Source, url)).Name is not { } name || name == from)
            return;
        Select(name);
        Site?.OpenLinked(url, from, () => Select(from));
    }

    /// <summary>URL なら、そのまま開ける形にして返す（https:// を省いた「example.com/…」も）。言葉なら null。</summary>
    internal static string? AsUrl(string text)
    {
        if (text.Contains("://"))
            return WebUrl.IsValidUrl(text, out var full) ? full : null;
        return HostLike().IsMatch(text) && WebUrl.IsValidUrl("https://" + text, out var url) ? url : null;
    }

    /// <summary>ホスト名らしい書き出し。「/」が続かないときは、よくある終わり方のものだけ（「vol.2」「a.b」のような言葉を URL にしない）。</summary>
    [GeneratedRegex(@"^(?:[a-z0-9-]+\.)+(?:[a-z]{2,}/\S*|(?:com|net|org|jp|la|one|pw|tv|io|me|cc|xyz|xxx|to|moe|art|site|app)(?:[?#]\S*)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex HostLike();

    static bool IsYouTube(string url) => new Uri(url).Host.ToLowerInvariant() is "youtu.be" or "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com";
}
