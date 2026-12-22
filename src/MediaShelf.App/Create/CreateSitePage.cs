using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Create;

/// <summary>
/// 「集める › サイト」の、Kiln から移したサイト 1 つの画面（2026-12-16。Kiln の統合の段階 4）。左にページ、右に中身の欄（<see cref="SitePanel"/>）。
/// Civitai・Hugging Face のページには「DL」「保存」のボタンを重ねる（create-overlay.js）。モデルのダウンロードと参考画像の保存は、生成エンジンに頼む（ComfyUI は起動しない）。
/// ログインは、集めるのほかのサイトと同じ場所に残る。
/// </summary>
internal sealed class CreateSitePage : UserControl, ISiteScreen
{
    private static readonly Lazy<string> Overlay = new(() =>
    {
        using var stream = typeof(CreateSitePage).Assembly.GetManifestResourceStream("MediaShelf.create-overlay.js")!;
        return new StreamReader(stream).ReadToEnd();
    });

    /// <summary>ページに積まれたものを取る。まだ重ねていないページでは null。</summary>
    private const string TakeScript = "(()=>{const k=window.__mediaShelfSite;return k?k.take():null})()";

    private readonly ShellViewModel _shell;
    private readonly CreateHub _hub;
    private readonly Action<string> _status;
    private readonly WebView2 _view = new() { DefaultBackgroundColor = System.Drawing.Color.FromArgb(Themes.Palette.Color("Panel").R, Themes.Palette.Color("Panel").G, Themes.Palette.Color("Panel").B) };
    private readonly ReturnPoint _return;
    private readonly DispatcherTimer _poll;
    private readonly ColumnDefinition _side = new();
    private readonly HashSet<long> _pending = [], _failed = [];
    private CreateSites.Mine _mine = new([], [], [], []);
    private string? _pendingUrl;
    private string _pushed = "";
    private bool _started, _polling, _mineStale = true;

    public CreateSitePage(ShellViewModel shell, CreateHub hub, CreateSite site, Action<string> status)
    {
        (_shell, _hub, Site, _status) = (shell, hub, site, status);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Create/CreateParts.xaml", UriKind.Relative) });
        Foreground = (Brush)FindResource("TextBrush");
        FontFamily = (FontFamily)FindResource("UiFont");
        var frame = new BrowserFrame(_view);
        WebViewSleep.Attach(frame, _view);
        _return = new ReturnPoint(() => _view.CoreWebView2);
        _return.Changed += () => Changed?.Invoke();

        Panel = new SitePanel(this, shell, hub, site, status) { Open = Navigate, SaveImages = SaveImagesAsync, TogglePanel = TogglePanel };
        Panel.TabChanged += () => Changed?.Invoke();
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 320 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(_side);
        grid.Children.Add(frame);
        var splitter = new GridSplitter { Width = 10, Background = Brushes.Transparent, ResizeBehavior = GridResizeBehavior.PreviousAndNext, HorizontalAlignment = HorizontalAlignment.Stretch, ToolTip = "右の欄の幅" };
        AutomationProperties.SetName(splitter, "右の欄の幅");
        splitter.DragCompleted += (_, _) => _hub.SaveUi("sitePanelWidth", _side.ActualWidth);
        Grid.SetColumn(splitter, 1);
        grid.Children.Add(splitter);
        Grid.SetColumn(Panel, 2);
        grid.Children.Add(Panel);
        _splitter = splitter;
        Content = grid;
        _mode = _hub.Ui<string>("sitePanelMode") ?? (_hub.Ui<bool?>("sitePanel") == false ? "closed" : "auto");
        FitPanel();

        _poll = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(400) };
        _poll.Tick += async (_, _) => await PollAsync();
        hub.ModelsChanged += OnModelsChanged;
        hub.DownloadsChanged += () => { if (IsVisible) Changed?.Invoke(); };
        IsVisibleChanged += OnVisible;
    }

    private readonly GridSplitter _splitter;

    public CreateSite Site { get; }

    public SitePanel Panel { get; }

    public event Action? Changed;

    /// <summary>ブラウザが読んだサイトのアイコン（PNG）。</summary>
    public event Action<byte[]>? FaviconLoaded;

    // ---- 右の欄 ----

    public bool IsPanelOpen { get; private set; }

    /// <summary>
    /// 右の欄の出し方。auto: 見せる中身のあるページ（モデル・画像・投稿・リポジトリ）でだけ出す。open: 一覧のページで自分で出した（出したまま）。closed: 中身のあるページで自分で閉じた（閉じたまま）。
    /// 前はいつも出していて、一覧のページでも幅を取っていた（2026-12-16 ユーザー希望「ダウンロード画面（サイト）を見直してほしい」）。
    /// </summary>
    private string _mode;

    /// <summary>中身のあるページから一覧のページへ移ったら閉じ、戻ったら出す。</summary>
    private void FitPanel()
    {
        var open = ShowsDownloads || _mode == "open" || _mode == "auto" && Item is not null;
        if (open && !IsPanelOpen && Item is not null)
            Panel.ShowPageTab();
        ShowPanel(open);
    }

    /// <summary>右の欄を自分で出す・閉じる（帯のボタン・「…」・欄の中のボタン）。どのページで押したかで、次からの出し方も決める。</summary>
    public void TogglePanel()
    {
        _mode = (IsPanelOpen, Item is not null) switch
        {
            (true, true) => "closed",
            (true, false) => _mode == "closed" ? "closed" : "auto",
            (false, true) => "auto",
            (false, false) => "open",
        };
        _hub.SaveUi("sitePanelMode", _mode);
        ShowPanel(!IsPanelOpen);
        Changed?.Invoke();
    }

    /// <summary>右の欄に「ダウンロード」を出している（ページを移っても、閉じるまで出しておく）。</summary>
    public bool ShowsDownloads => IsPanelOpen && Panel.IsDownloadsTab;

    /// <summary>帯の「ダウンロード」: 右の欄にモデルと参考画像の進み具合を出す。もう一度押すと、前の欄に戻す。</summary>
    public void ToggleDownloads()
    {
        if (ShowsDownloads)
        {
            Panel.ShowPageTab();
            FitPanel();
        }
        else
        {
            Panel.ShowDownloadsTab();
            ShowPanel(true);
        }
        Changed?.Invoke();
    }

    /// <summary>右の欄を出す・閉じる。ブラウザの上には重ねられないので、ページの幅を替える。</summary>
    private void ShowPanel(bool open)
    {
        IsPanelOpen = open;
        Panel.IsFolded = !open;
        _splitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        (_side.MinWidth, _side.MaxWidth) = open ? (300, 640) : (0, 0);
        _side.Width = new GridLength(open ? Math.Clamp(_hub.Ui<double?>("sitePanelWidth") ?? 380, 300, 640) : 0);
        if (open)
            Panel.Show(Item);
    }

    // ---- ブラウザ ----

    public async Task InitializeAsync(CoreWebView2Environment env)
    {
        await _view.EnsureCoreWebView2Async(env);
        var core = _view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Overlay.Value);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaPause.Script);
        core.NewWindowRequested += (_, e) =>
        {
            switch (CreateSites.Decide(e.Uri, e.WindowFeatures.HasSize || e.WindowFeatures.HasPosition))
            {
                case CreateSites.NewWindow.Here:
                    e.Handled = true;
                    core.Navigate(e.Uri);
                    break;
                case CreateSites.NewWindow.Deny:
                    e.Handled = true;
                    break;
            }
        };
        ExternalLaunch.OnlyWhenClicked(core);
        core.ContextMenuRequested += OnMenu;
        // サイトのダウンロードのボタンで始まったもののうち、モデルは止めて ComfyUI に置くほうに回す。ほか（画像など）はブラウザのまま
        core.DownloadStarting += (_, e) =>
        {
            if (CreateSites.DownloadOf(e.DownloadOperation.Uri) is not { } action)
                return;
            e.Cancel = true;
            Dispatcher.BeginInvoke(() => Handle(action));
        };
        core.SourceChanged += (_, _) => OnPage();
        core.HistoryChanged += (_, _) => Changed?.Invoke();
        core.NavigationStarting += (_, e) => { if (!e.Cancel) { IsLoading = true; Changed?.Invoke(); } };
        core.NavigationCompleted += (_, e) =>
        {
            IsLoading = false;
            _pushed = "";
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                _status("ページを読み込めませんでした：" + e.WebErrorStatus);
            _return.OnNavigationCompleted();
            Changed?.Invoke();
        };
        core.FaviconChanged += async (_, _) =>
        {
            if (string.IsNullOrEmpty(core.FaviconUri) || CreateSites.Of(core.Source) != Site)
                return;
            try
            {
                using var stream = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory);
                FaviconLoaded?.Invoke(memory.ToArray());
            }
            catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or ArgumentException or InvalidOperationException) { } // 絵がなければ頭文字のまま
        };
        _started = true;
        core.Navigate(_pendingUrl ?? (CreateSites.Of(_hub.Ui<string>("site." + Site.Id)) == Site ? _hub.Ui<string>("site." + Site.Id)! : Site.Home));
        _pendingUrl = null;
        if (IsVisible)
            _poll.Start();
    }

    /// <summary>ページを開く（ほかのサイトのページなら、そのサイトの画面に渡す。<see cref="ElsewhereRequested"/>）。</summary>
    public void Navigate(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            return;
        if (CreateSites.Of(url) is { } site && site != Site)
            ElsewhereRequested?.Invoke(url);
        else if (_started)
            _view.CoreWebView2.Navigate(uri.AbsoluteUri);
        else
            _pendingUrl = uri.AbsoluteUri;
    }

    public event Action<string>? ElsewhereRequested;

    public void OpenFrom(string url, string label, Action back)
    {
        _return.Arm(label, back);
        Navigate(url);
    }

    public void GoHome() => Navigate(Site.Home);

    private void OnVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (_started)
                _poll.Start();
            _ = LoadMineAsync();
            Panel.Show(Item);
        }
        else
        {
            _poll.Stop();
            _return.Clear();
            if (Address.Length > 0 && CreateSites.Of(Address) == Site)
                _hub.SaveUi("site." + Site.Id, Address); // 次に起動したときも、見ていたページから
        }
    }

    private void OnPage()
    {
        _pushed = "";
        Panel.Show(Item);
        FitPanel();
        Changed?.Invoke();
    }

    /// <summary>今のページが指すもの（見本の画面では、決めたもの）。</summary>
    private SiteItem? Item => _demo ?? CreateSites.ItemOf(Address);

    private SiteItem? _demo;

    /// <summary>見本の画面: ブラウザの代わりに、ページが指すものを決める（ページの中身は写らない）。</summary>
    internal void Pose(SiteItem? item, object? answer)
    {
        _demo = item;
        FitPanel();
        Panel.Pose(item, answer);
        Changed?.Invoke();
    }

    // ---- 手持ちと、保存済み ----

    private void OnModelsChanged()
    {
        _mineStale = true;
        if (IsVisible)
            _ = LoadMineAsync();
    }

    private async Task LoadMineAsync()
    {
        if (!_mineStale || !_hub.IsReady)
            return;
        _mineStale = false;
        await _hub.LoadSavedImagesAsync();
        try { _mine = await Task.Run(() => CreateSites.Mine.Of(_hub.Models.List())); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or Creating.KilnSettingsBrokenException) { _mineStale = true; }
        Panel.Mine = _mine;
        Changed?.Invoke();
    }

    /// <summary>ページで押されたものを取り、ボタンの状態を渡す（見えている間、0.4 秒ごと）。</summary>
    private async Task PollAsync()
    {
        if (_polling || _view.CoreWebView2 is not { } core)
            return;
        _polling = true;
        try
        {
            var json = await core.ExecuteScriptAsync(TakeScript);
            if (json is null or "null" || JsonSerializer.Deserialize<SiteTake>(json, JsonSerializerOptions.Web) is not { } take)
                return;
            foreach (var action in take.Actions ?? [])
                Handle(action);
            var next = JsonSerializer.Serialize(CreateSites.Buttons(take.Keys ?? [], _mine, _hub.Downloads, _pending, _failed, _hub.SavedImages), JsonSerializerOptions.Web);
            // 押されたボタンは、ページの側で「待機中」にしているので、変わっていなくても渡し直す
            if (next == _pushed && take.Actions is not { Length: > 0 })
                return;
            _pushed = next;
            await core.ExecuteScriptAsync($"window.__mediaShelfSite&&window.__mediaShelfSite.state({next})");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException) { } // 読み込みの途中。次にまた取る
        finally { _polling = false; }
    }

    /// <summary>重ねたボタン・右クリックのメニューで押されたこと。</summary>
    internal void Handle(SiteAction action)
    {
        switch (action)
        {
            // ページの中で積まれたものなので、そのサイトのものだけを受け取る
            case { T: "model" or "version" or "image" } when !Site.IsCivitai:
            case { T: "hf" } when Site.Id != "hf":
                break;
            case { T: "model", Id: > 0 }:
                if (_mine.On.Contains(action.Id) || _mine.Off.Contains(action.Id))
                    ShowInPanel(new SiteItem.Model(action.Id, action.V)); // 手持ち・OFF のモデルは、右の欄で見せる
                else
                    _ = StartModelAsync(new SiteItem.Model(action.Id, action.V), null);
                break;
            case { T: "version", Id: > 0 }:
                _ = StartModelAsync(null, action.Id);
                break;
            case { T: "image", Id: > 0 }:
                _ = SaveImagesAsync(new { imageIds = new[] { action.Id }, wholePost = action.Whole });
                break;
            case { T: "hf", Repo.Length: > 0, Path.Length: > 0 }:
                ShowInPanel(new SiteItem.HfRepo(action.Repo, action.Path));
                _status("右の欄の「ComfyUIに置く」を押すと、合うフォルダーに置きます");
                break;
        }
    }

    /// <summary>右クリックのメニュー: ブラウザーのいつものメニューの上に、MediaShelf でできることを足す（ページのスクリプトからは押せない）。</summary>
    private void OnMenu(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        var target = e.ContextMenuTarget;
        var at = 0;
        void Add(string label, Action run)
        {
            var item = _view.CoreWebView2.Environment.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(run);
            e.MenuItems.Insert(at++, item);
        }

        foreach (var (label, action) in MenuFor(target.HasLinkUri ? target.LinkUri : null, Address))
            Add(label, () => Handle(action));
        if (target.HasSelection && target.SelectionText.Trim() is { Length: > 0 } text)
        {
            Add("生成のプロンプトに使う", () => _shell.OpenGenerate(new GeneratePreset { Label = "サイトで選んだ文字", Body = text[..Math.Min(text.Length, 4000)] }));
            Add("Civitai でモデルを探す", () => Navigate(CreateSites.ModelSearch(text[..Math.Min(text.Length, 200)])));
        }
        var link = target.HasLinkUri ? target.LinkUri : Address;
        Add(target.HasLinkUri ? "リンクを既定のブラウザーで開く" : "このページを既定のブラウザーで開く", () => CreatePages.OpenUrl(link));
        e.MenuItems.Insert(at, _view.CoreWebView2.Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
    }

    /// <summary>右クリックした所（リンクの先。なければ今のページ）の、Civitai のモデル・画像にできること。</summary>
    internal static IEnumerable<(string Label, SiteAction Action)> MenuFor(string? link, string page)
    {
        if (!CreateSites.IsCivitai(page))
            return [];
        return (CreateSites.ItemOf(link) ?? CreateSites.ItemOf(page)) switch
        {
            SiteItem.Model m => [("DL（ComfyUIに置く）", new SiteAction { T = "model", Id = m.Id, V = m.VersionId })],
            SiteItem.Image i => [("この1枚を参考画像に保存", new SiteAction { T = "image", Id = i.Id }), ("投稿ごと参考画像に保存", new SiteAction { T = "image", Id = i.Id, Whole = true })],
            _ => [],
        };
    }

    private void ShowInPanel(SiteItem item)
    {
        ShowPanel(true);
        Panel.Show(item, pinned: true);
        Changed?.Invoke();
    }

    /// <summary>モデルを ComfyUI に置く（版の番号だけのときは、そのモデルを調べてから）。手持ち・OFF なら置かずに右の欄で見せる。</summary>
    private async Task StartModelAsync(SiteItem.Model? model, long? version)
    {
        if (model is not null)
        {
            _pending.Add(model.Id);
            _failed.Remove(model.Id);
        }
        try
        {
            var result = version is { } v ? await _hub.CallAsync<ImportResult>("civitai_import_version", new { versionId = v }) : await Panel.ImportAsync(model!);
            if (CivitaiModel.Of(result.Model) is not { } found)
                throw new Creating.EngineException("モデルではありませんでした");
            var item = new SiteItem.Model(found.Id, result.VersionId);
            Panel.Remember(item, result);
            if (IsPanelOpen)
                Panel.Show(item, pinned: true);
            var key = result.VersionId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (result.Installed?.ContainsKey(key) == true)
                _status($"「{found.Name}」は手持ちにあります");
            else if (result.Archived?.ContainsKey(key) == true)
            {
                ShowInPanel(item);
                _status($"「{found.Name}」は OFF（退避中）です。右の欄の「ONにする」で戻せます");
            }
            else
            {
                await _hub.CallAsync("civitai_download", new { req = new { model = found.Raw, versionId = result.VersionId, archive = false, skipCivitaiSync = false } });
                _status($"「{found.Name}」のダウンロードを始めました");
            }
        }
        catch (Creating.EngineException e)
        {
            if (model is not null)
                _failed.Add(model.Id);
            _status(e.Message);
        }
        finally
        {
            if (model is not null)
                _pending.Remove(model.Id);
            _pushed = "";
            Changed?.Invoke();
        }
    }

    /// <summary>Civitai の画像・投稿を、参考画像に保存する。</summary>
    private async Task SaveImagesAsync(object request) =>
        _status(await _hub.TryAsync(() => _hub.CallAsync("refs_save", new { req = request })) ?? "参考画像に保存しています（作る › 生成結果で見られます）");

    // ---- 帯と上の段（ISiteScreen） ----

    public string Address => _view.CoreWebView2?.Source is { } url && !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ? url : "";

    public bool CanGoBack => _view.CoreWebView2?.CanGoBack == true || _return.Armed;

    public bool CanGoForward => _view.CoreWebView2?.CanGoForward == true;

    public bool IsLoading { get; private set; }

    public string? ReturnLabel => _return.Armed ? _return.Label : null;

    public bool IsList => false;

    public bool CanFinish => false;

    /// <summary>今のページの、進んでいるダウンロード・保存。</summary>
    private CreateDownload? Live => Item switch
    {
        SiteItem.Model m => _hub.Downloads.FirstOrDefault(d => d.IsActive && d.ModelId == m.Id),
        SiteItem.Image i => _hub.Downloads.FirstOrDefault(d => d.IsActive && d.ImageIds.Contains(i.Id)),
        _ => null,
    };

    public PageBarState? Page => Item switch
    {
        SiteItem.Model m => new(SitePageKind.Item, Item: Live is { } live ? State(live) : _pending.Contains(m.Id) ? SiteItemState.Queued
            : _mine.On.Contains(m.Id) || _mine.Off.Contains(m.Id) ? SiteItemState.Saved : _failed.Contains(m.Id) ? SiteItemState.Failed : SiteItemState.None, Percent: Percent),
        SiteItem.Image i => new(SitePageKind.Item, Item: _hub.SavedImages.Contains(i.Id) ? SiteItemState.Saved : Live is { } live ? State(live) : SiteItemState.None, Percent: Percent),
        _ => new(SitePageKind.None),
    };

    private static SiteItemState State(CreateDownload d) => d.State == "waiting" ? SiteItemState.Queued : SiteItemState.Busy;

    private int Percent => Live is { State: not "waiting", Total: > 0 } live ? (int)live.Percent : -1;

    public string ItemLabel => Item is SiteItem.Image ? "この画像を参考画像に保存" : "DL（ComfyUIに置く）";

    public string ItemDone => Item is SiteItem.Model m ? _mine.On.Contains(m.Id) ? "手持ち" : "OFF（退避中）" : "保存済み";

    public bool NeedsFolder => false;

    public string FolderText => _hub.IsReady ? _hub.Store.ModelsRoot ?? "" : "";

    public async void GoBack()
    {
        if (await _return.TryReturnAsync())
            return;
        if (_view.CoreWebView2?.CanGoBack == true)
            _view.CoreWebView2.GoBack();
    }

    public void GoForward()
    {
        if (CanGoForward)
            _view.CoreWebView2.GoForward();
    }

    public void Reload() => _view.CoreWebView2?.Reload();

    public void ReturnNow() => _return.ReturnNow();

    public void FocusPage() => _view.Focus();

    private long _pressedAt = long.MinValue / 2;

    public void PressItem()
    {
        // 同じボタンが「始める」「やめる」に替わるので、続けて押したものは数えない
        if (Environment.TickCount64 - _pressedAt < 700 || Item is SiteItem.Model asked && _pending.Contains(asked.Id))
            return;
        _pressedAt = Environment.TickCount64;
        if (Live is { } live)
            _ = _hub.CancelDownloadAsync(live);
        else if (Item is SiteItem.Model model)
            _ = StartModelAsync(model, null);
        else if (Item is SiteItem.Image image)
            _ = SaveImagesAsync(new { imageIds = new[] { image.Id }, wholePost = false });
    }

    /// <summary>このサイトの人は、作者に登録しない（帯の「…」に出さない）。</summary>
    public void RegisterCreator() { }

    /// <summary>置き先は ComfyUI の models なので、設定の「作る」で変える。</summary>
    public void PickFolder() => _shell.OpenCreateSettings();

    public async void OpenFolder()
    {
        if (!await CreatePages.OpenFolderAsync(_shell, FolderText))
            _status("ComfyUI の models フォルダーが見つかりません。設定の「作る」で ComfyUI の場所を確かめてください");
    }
}
