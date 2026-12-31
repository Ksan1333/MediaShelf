using MediaShelf.Collecting;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Win32;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace MediaShelf.App.Collect;

/// <summary>
/// 公式サイトを表示し、一覧・作品ページに保存ボタンと確認状態を重ねる画面。
/// 自分のボタンは持たず、URL・戻れるか・ページの中身を <see cref="ISiteScreen"/> で知らせる（ボタンは画面の上の帯と上の段。2026-12-16）。
/// </summary>
internal sealed partial class SitePage : UserControl, ISiteScreen
{
    static readonly string OverlayScript = LoadOverlay();

    readonly Store store;
    readonly DownloadService downloads;

    /// <summary>この画面のサイト（ページの形・絞り込み・最初のページ）。</summary>
    readonly string site;

    /// <summary>並ぶ作品の提供元（保存・記録・作者）。e-hentai の画面では hitomi.la、ほかは <see cref="site"/> と同じ。</summary>
    readonly string source;
    readonly string home;
    readonly Action<string> status;
    readonly WebView2 view = new();
    readonly BrowserFrame frame;

    /// <summary>ほかのサイトへ移ってよいか（自分で押したリンクだけ）。</summary>
    readonly LinkGate gate;

    /// <summary>
    /// 取込リストの画面。初めて出したときに作る（2026-12-15: 日付の欄と表の部品が重く、サイトを最初に開くと、見えていないこの画面だけで約 0.4 秒止まっていた）。
    /// </summary>
    ReviewPanel? review;

    /// <summary>サイトのアイコン（PNG）が分かったとき。</summary>
    public event Action<byte[]>? FaviconLoaded;

    public event Action? Changed;

    /// <summary>「作者に登録」を押したとき（開いているページの URL・タイトル・コスプレをする人だと書いてあるか）。</summary>
    public event Action<string, string?, bool>? RegisterCreatorRequested;

    /// <summary>ほかのサイトのリンクから開いたときの、元のサイト。</summary>
    readonly ReturnPoint returnPoint;

    public SitePage(Store store, DownloadService downloads, string site, string home, Action<string> status)
    {
        InitializeComponent();
        finishHold.Tick += (_, _) => { finishHold.Stop(); CanFinish = true; Changed?.Invoke(); };
        returnPoint = new ReturnPoint();
        returnPoint.Changed += () => Changed?.Invoke();
        // ほかの画面に切り替えたら、戻り先は忘れる
        IsVisibleChanged += (_, e) => { if (e.NewValue is false) returnPoint.Clear(); };
        this.store = store;
        this.downloads = downloads;
        (this.site, source) = (site, Sources.ItemsOf(site));
        this.home = home;
        this.status = status;
        frame = new BrowserFrame(view);
        gate = new LinkGate(IsSameSite, Navigate);
        ContentHost.Children.Add(frame);
        InitItems();
        WebViewSleep.Attach(frame, view); // 2026-11-17: 見ていないあいだはページを眠らせる
        downloads.Changed += (src, id) => { if (id.Length > 0 && IdsShowing(src, id) is { Count: > 0 } ids) PushStates(ids); };
        downloads.ProgressChanged += (src, id) => { if (id.Length > 0 && IsVisible && IdsShowing(src, id) is { Count: > 0 } ids) PushStates(ids); };
    }

    /// <summary>この画面のサイト。</summary>
    public string Source => site;

    public async Task InitializeAsync(CoreWebView2Environment env)
    {
        await view.EnsureCoreWebView2Async(env);
        var core = view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        var config = JsonSerializer.Serialize(new
        {
            // Misskey のサーバーはあとから増えるので、スクリプトではどのサイトでも探す（知らないサーバーからの頼みごとは、OnWebMessage が受け付けない）
            source = site, host = site == Sources.Misskey ? "." : HostPattern(site), pattern = ItemPattern(site),
            dlHint = source == Sources.Rule34Video ? "最高画質で保存" : "保存",
            canHide = CanHide, hide = Hides, list = CanHide, again = SavesAgain,
            mode = ScriptMode(site),
            // ユーザーのページ（作者・モデル）。そのリンクの横に「全部保存」を出す
            userPattern = BulkCollect.UserPattern(site),
        });
        await gate.AttachAsync(core); // ページのスクリプトより先に、押したリンクを見る
        var cards = source == Sources.Booth ? $"window.__mediaDeskConfig.cards = {Booth.CardsFunction};\n" : "";
        await core.AddScriptToExecuteOnDocumentCreatedAsync($"window.__mediaDeskConfig = {config};\n{cards}{OverlayScript}");
        // 他の画面に切り替えたら動画を止める（プレーヤーの枠の中も）
        await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaPause.Script);
        WebPageMenu.Attach(view);
        core.WebMessageReceived += OnWebMessage;
        // アプリ内ブラウザの処理が落ちたときは記録する（落ちた原因を調べるため）
        core.ProcessFailed += (_, a) => CrashLog.Write($"WebView2 の処理が終了（{site}）：{a.ProcessFailedKind} 理由 {a.Reason} 終了コード {a.ExitCode} {a.ProcessDescription} {core.Source}");
        // 広告対策：
        // ・自分で押したリンクは、別サイトでもこの画面で開く（LinkGate）
        // ・押していない新しい窓（ポップアップ・ポップアンダー）は、同じサイトのページだけをこの画面で開き、それ以外は捨てる
        // ・押していないのに、ページ全体が別サイト（広告）へ移動しようとしたら止める
        // ・hitomi.la では別サイトの埋め込み枠（広告の iframe）を読み込まない
        core.NewWindowRequested += (_, a) =>
        {
            a.Handled = true;
            if (!gate.Opens(a.Uri, core.Source)) BlockedAd(a.Uri);
            else if (!HandOver(a.Uri)) Navigate(a.Uri);
        };
        ExternalLaunch.OnlyWhenClicked(core); // 広告が外のブラウザーを開くのを止める
        core.NavigationStarting += (_, a) =>
        {
            // サイト内のリンクからのリダイレクト（公式ダウンロードの配信サーバーなど）は通す
            var history = a.NavigationKind != CoreWebView2NavigationKind.NewDocument;
            if (gate.Passes(a.Uri, core.Source, a.IsRedirected, history, a.IsUserInitiated))
            {
                a.Cancel = !history && HandOver(a.Uri);
                return;
            }
            a.Cancel = true;
            BlockedAd(a.Uri);
        };
        if (site == Sources.Hitomi)
            core.FrameNavigationStarting += (_, a) =>
            {
                if (!IsAway && !IsSameSite(a.Uri) && !LinkGate.IsLocal(a.Uri)) a.Cancel = true;
            };
        core.DownloadStarting += (_, a) =>
        {
            if (IsAway && IsProgram(a.ResultFilePath))
            {
                a.Cancel = true;
                status($"別サイトのプログラムは保存しません：{Path.GetFileName(a.ResultFilePath)}");
                return;
            }
            Sources.TryParseUrl(core.Source, out var s, out var id);
            // Pawchive の投稿ページ・ASMR Online の作品ページのリンクは1ファイルだけなので、作品全体の保存済みにはしない
            var own = s == source && source is not (Sources.Pawchive or Sources.AsmrOne) ? id : null;
            if (own != null && store.GetItem(source, own)?.Saved == true)
            {
                // サイトの公式リンクを直接押した場合も、保存済みなら止める
                a.Cancel = true;
                var item = new SiteFound(own, core.Source, core.DocumentTitle);
                if (SavesAgain) Dispatcher.BeginInvoke(() => _ = SaveAsync([item])); // 手元のものと比べて聞く
                else Dispatcher.BeginInvoke(() => WarnAlreadySaved([item]));
                return;
            }
            if (own != null)
            {
                store.MarkReviewed(source, own, UrlOf(own, core.Source), core.DocumentTitle);
                _ = RecordAuthorsAsync([new SiteFound(own, core.Source, core.DocumentTitle)]);
            }
            downloads.Adopt(a, source, own, core.Source, core.DocumentTitle);
        };
        core.FaviconChanged += async (_, _) =>
        {
            if (!IsSiteUrl(core.Source)) return;
            try
            {
                using var png = await core.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                if (png is null) return;
                using var ms = new MemoryStream();
                await png.CopyToAsync(ms);
                if (ms.Length > 0) FaviconLoaded?.Invoke(ms.ToArray());
            }
            catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or InvalidOperationException) { }
        };
        core.SourceChanged += (_, _) =>
        {
            if (IsSameSite(core.Source)) lastOwn = core.Source;
            UpdateItems();
            Changed?.Invoke();
        };
        core.HistoryChanged += (_, _) => Changed?.Invoke();
        // 別のページが届いたら、前のページの中身は忘れる（新しいページの overlay.js が送り直す。何も送らないページのために、8 秒たったら押せるようにする）
        core.ContentLoading += (_, _) =>
        {
            Page = null;
            HoldFinish(TimeSpan.FromSeconds(8));
            if (IsAway) ShowPage(new PageBarState(SitePageKind.None)); // ほかのサイトでは overlay.js が動かない
        };
        // ページの読み込み中の印（2026-11-12）。上で止めた移動では出さない
        core.NavigationStarting += (_, a) => { if (!a.Cancel) { OnLeaving(a.Uri); SetLoading(true); } };
        core.NavigationCompleted += async (_, e) =>
        {
            if (handing) (handing, handed) = (false, core.Source);
            SetLoading(false);
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) status("ページを読み込めませんでした：" + e.WebErrorStatus);
            // ログインの画面・エラーのページなど、overlay.js が動かないページでも、次のサイトへは進めるように
            var id = e.NavigationId;
            lastNavigation = id;
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (Page is null && lastNavigation == id && !IsLoading) ShowPage(new PageBarState(SitePageKind.None));
        };
        // 起動を待つあいだに開くよう頼まれたページ（作者の画面から開いたなど）があれば、トップページの代わりにそれを開く
        started = true;
        var first = pendingUrl ?? Home;
        pendingUrl = null;
        Navigate(first);
    }

    /// <summary>ブラウザを起動し終えたか（2026-11-17 からタブを開くまで起動しない）。</summary>
    bool started;

    /// <summary>起動し終える前に開くよう頼まれたページ。</summary>
    string? pendingUrl;

    public void Navigate(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
        {
            if (started && Core is { } core)
            {
                gate.Allow(u.AbsoluteUri); // アプリから開くページ（URL の欄に入れたものなど）は、ほかのサイトでも通す
                core.Navigate(u.AbsoluteUri);
            }
            // 起動する前は覚えておき、起動したら開く（前は view.Source に入れていて、集めるのブラウザの設定（ログインなど）を使わない
            // 別のブラウザを作ってしまうことがあった。今はタブを開いてから起動するので、作者の画面から開くと必ずこちらになる）
            else pendingUrl = u.ToString();
        }
    }

    // ───────────── 帯と上の段に出す状態（ISiteScreen） ─────────────

    /// <summary>起動したブラウザー。起動する前と、窓を閉じて片付けたあと（遅れて動くタイマーなどが見に来る）は null。</summary>
    CoreWebView2? Core
    {
        get
        {
            try { return view.CoreWebView2; }
            catch (ObjectDisposedException) { return null; }
        }
    }

    public string Address => Core?.Source ?? "";

    public bool CanGoBack => HandsBack || Core?.CanGoBack == true;

    public bool CanGoForward => Core?.CanGoForward == true;

    public bool IsLoading { get; private set; }

    /// <summary>自分で押したリンクから、ほかのサイトのページを開いているか。</summary>
    bool IsAway => gate.IsAway(Core?.Source);

    /// <summary>止めた移動の行き先（帯の「…」から開ける）。</summary>
    public string? Stopped => gate.Stopped;

    /// <summary>このサイトで最後に開いていたページ。</summary>
    string? lastOwn;

    /// <summary>帯の「〇〇に戻る」。ほかのサイトのリンクから開いたときはそのサイト、ほかのサイトにいるときはこのサイト。</summary>
    public string? ReturnLabel => returnPoint.Armed ? returnPoint.Label : IsAway ? Sources.DisplayName(site) : null;

    /// <summary>ページの中身。作品を自分で並べているときは、並べた作品の数にする（「続きを読む」で足した分も入る）。</summary>
    public PageBarState? Page { get => Counted(page); private set => page = value; }

    PageBarState? page;

    public bool IsList => view.Visibility != Visibility.Visible;

    public bool CanFinish { get; private set; }

    public string ItemLabel => source == Sources.Rule34Video ? "最高画質で保存" : "この作品を保存";

    /// <summary>このサイトの保存先（自分の保存先・ASMR Online なら DLsite の音声の保存先・共通の保存先の順）。</summary>
    string? Folder => source switch
    {
        Sources.AsmrOne => CreatorFolders.AsmrOneRoot(store),
        Sources.Dlsite => CreatorFolders.DlsiteRoot(store, Dlsite.Voice),
        Sources.Booth => CreatorFolders.BoothFolder(store, Booth.Book),
        _ => FileNames.ResolveFolder(store, source),
    };

    bool AsksFolder => store.GetSetting(SettingKeys.AskSavePath) == "true";

    public bool NeedsFolder => Folder is null && !AsksFolder;

    public string FolderText => AsksFolder ? "保存のたびに選ぶ" : Folder ?? "";

    /// <summary>もう見た作品を隠せるサイトか（ほかのサイトでは、一覧の作りが決まっていないので薄くするだけ）。</summary>
    public bool CanHide => source is Sources.Rule34Video or Sources.Hitomi or Sources.Nhentai or Sources.Pawchive;

    /// <summary>もう見た作品を隠すか（隠せないサイトでは薄くするか）。設定は別々に覚える。</summary>
    public bool Hides => store.GetSetting(CanHide ? SettingKeys.HideSeen : SettingKeys.DimSeen) != "false";

    public void SetHides(bool hide) => store.SetSetting(CanHide ? SettingKeys.HideSeen : SettingKeys.DimSeen, hide ? null : "false");

    /// <summary>隠す・出すの切り替えを、開いているページに伝える。</summary>
    public void PushMode()
    {
        items?.Hide = Hides;
        Post(new { type = "mode", hide = Hides });
    }

    /// <summary>設定画面などで保存先が変わったとき。</summary>
    public void RefreshFolder() => Changed?.Invoke();

    ulong lastNavigation;

    void SetLoading(bool loading)
    {
        IsLoading = loading;
        UpdateItems();
        Changed?.Invoke();
    }

    /// <summary>見本の画面: 架空のページの状態を、すぐ押せる形で出す。</summary>
    internal void ShowDemo(PageBarState page)
    {
        (this.page, IsLoading, CanFinish, demoAddress) = (page, false, true, page.Kind == SitePageKind.Item ? null : home);
        OnPageShown(page);
    }

    /// <summary>ページの中身が届いた（overlay.js の type: bar）。</summary>
    void ShowPage(PageBarState page)
    {
        // 新しいページか（Rule34Video は読み直さずに一覧だけを入れ替えるので、次のページの番号でも見分ける）
        var turned = this.page is null || this.page.Next != page.Next;
        this.page = page;
        offers = [.. page.Offers.Where(o => IsSiteUrl(o.Url))];
        IsLoading = false; // 絵が遅れて届いていても、もう見られる
        OnPageShown(page);
        if (turned) HoldFinish(Settle);
        else Changed?.Invoke();
    }

    /// <summary>ページが変わってから、「確認済みにする」を押せるようにするまで。続けて押して、まだ見ていないページを確認済みにしないように。</summary>
    static readonly TimeSpan Settle = TimeSpan.FromSeconds(1.2);

    readonly DispatcherTimer finishHold = new();

    void HoldFinish(TimeSpan time)
    {
        CanFinish = false;
        finishHold.Stop();
        finishHold.Interval = time;
        finishHold.Start();
        Changed?.Invoke();
    }

    // ───────────── 確認済みにする ─────────────

    TaskCompletionSource? finishing;

    /// <summary>並んでいる作品を、最後に確認済みにした時刻。</summary>
    internal DateTimeOffset? FinishedAt { get; set; }

    /// <summary>これだけ前に確認済みにしたページは、また来たら最初のページから見る。</summary>
    static readonly TimeSpan Stale = TimeSpan.FromHours(3);

    /// <summary>いま並んでいる作品を全部、確認済みにする。ページが 1.5 秒答えなければ、待たずに戻る（あとから答えたら、そのとき確認済みになる）。</summary>
    public async Task FinishAsync()
    {
        HoldFinish(TimeSpan.FromSeconds(6));
        if (Core is not null && Page is { Shown: > 0 })
        {
            finishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            BarAction("finish");
            await Task.WhenAny(finishing.Task, Task.Delay(1500));
            finishing = null;
        }
        FinishedAt = DateTimeOffset.Now;
        HoldFinish(Settle);
    }

    /// <summary>「続きを読む」で、次のページを開く（次のページが届くまで、ボタンは押せない）。</summary>
    void GoNextPage()
    {
        HoldFinish(TimeSpan.FromSeconds(6));
        BarAction("go-next");
    }

    /// <summary>帯のアイコンを押して出したとき・サイトの画面を開いたとき。前の晩に全部確認済みにしたまま残っているページなら、最初のページから見る。</summary>
    public void Enter()
    {
        if (!started)
            return; // これから最初のページを開く
        if (FinishedAt is { } at && DateTimeOffset.Now - at > Stale && Page is { Fresh: 0 })
            GoHome();
        else
            HoldFinish(Settle);
    }

    // ───────────── ページ上のボタンからの要求 ─────────────

    void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        // サイト側のスクリプトからの偽装に備え、送信元の提供元と作品IDを必ず検証する
        if (!IsSiteUrl(e.Source)) return;
        string json;
        try { json = e.TryGetWebMessageAsString(); }
        catch (ArgumentException) { return; }
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "scan":
                    PushStates(Items(root.GetProperty("items")).Select(i => i.Id));
                    break;
                case "download":
                    var picked = Items(root.GetProperty("items")).ToList();
                    _ = RecordAuthorsAsync(picked); // 作者のページなら、頼む前に分かる（よく消す作者なら、すぐ止める）
                    _ = SaveAsync(picked);
                    break;
                case "booth" when Booth.IsLibrary(e.Source):
                    ReadCards(root.GetProperty("cards"));
                    break;
                case "bulk":
                    _ = BulkAsync(BulkUrl(root.GetProperty("url").GetString()), root.TryGetProperty("name", out var nm) ? nm.GetString() : null);
                    break;
                case "cancel":
                    foreach (var item in Items(root.GetProperty("items"))) Withdraw(item);
                    break;
                case "list":
                    ShowItems([.. Items(root.GetProperty("items"))]);
                    break;
                case "bar":
                    ShowPage(PageBarState.Parse(root));
                    break;
                case "confirm":
                    Confirm([.. Items(root.GetProperty("shown")).Concat(ListedItems()).DistinctBy(i => i.Id)]);
                    finishing?.TrySetResult();
                    break;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            status("ページからの要求を処理できませんでした：" + ex.Message);
        }
    }

    IEnumerable<SiteFound> Items(JsonElement array)
    {
        foreach (var x in array.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty("id", out var idEl)) continue;
            var id = idEl.GetString() ?? "";
            if (!Sources.IsValidId(source, id)) continue;
            var url = x.TryGetProperty("url", out var u) ? u.GetString() : null;
            // URL は同じ提供元・同じ作品IDのものだけ受け付け、それ以外は正規のURLに置き換える
            if (!(Sources.TryParseUrl(url, out var s, out var parsed) && s == source && parsed == id))
                url = Sources.CanonicalUrl(source, id);
            var title = x.TryGetProperty("title", out var t) ? t.GetString() : null;
            // サムネイルは http(s) の URL だけを受け付ける（取得は ThumbnailCache が画像に限って行う）
            // 再生時間は「3:21」「1:02:03」の形だけを受け付ける
            var time = x.TryGetProperty("time", out var tm) && tm.ValueKind == JsonValueKind.String && tm.GetString() is { } tt
                && System.Text.RegularExpressions.Regex.IsMatch(tt, @"^\d{1,3}(:\d{2}){1,2}$") ? tt : null;
            yield return new(id, url!, string.IsNullOrWhiteSpace(title) ? null : title.Trim(), Web("thumb"), Web("preview"), time,
                x.TryGetProperty("author", out var au) && au.ValueKind == JsonValueKind.String && au.GetString()?.Trim() is { Length: > 0 and <= 200 } author ? author : null,
                Posted: x.TryGetProperty("posted", out var at) && at.ValueKind == JsonValueKind.String ? SiteFound.ReadPosted(at.GetString()) : null);

            string? Web(string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 and <= 2000 } text
                && Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" ? text : null;
        }
    }

    /// <param name="single">1 件だけ頼んだ（止めてある作品をもう一度頼んだら、それでも保存する）。</param>
    /// <param name="again">保存済みでも、もう一度保存する（聞いて、そう決めた）。</param>
    void StartDownload(SiteFound item, bool single = true, bool again = false)
    {
        // 保存ボタンを押した作品は、その時点で確認済みにする
        var url = UrlOf(item.Id, item.Url);
        store.MarkReviewed(source, item.Id, url, item.Title);
        var result = downloads.Enqueue(source, item.Id, url, item.Title, force: again, thumbnailUrl: item.Thumb, evenIfStopped: single ? null : false);
        PushStates([item.Id]);
        review?.Reload();
        switch (result)
        {
            case EnqueueResult.Added:
                status($"保存を予約しました：{item.Title ?? item.Id}");
                break;
            case EnqueueResult.AlreadyQueued:
                status("すでに保存待ちに入っています。");
                break;
            case EnqueueResult.AlreadySaved:
                status("保存済みのため、保存しませんでした：" + (item.Title ?? item.Id));
                WarnAlreadySaved([item]);
                break;
            case EnqueueResult.Unavailable:
                // 2026-12-16: 前は何も言わなかった
                status($"前に「取れない」と分かった作品です（「ダウンロード」から、もう一度試せます）：{item.Title ?? item.Id}");
                break;
            case EnqueueResult.Stopped:
                status($"{downloads.Find(source, item.Id)?.Error}。保存を止めました（もう一度押すと、それでも保存します）");
                break;
        }
    }

    /// <summary>保存を取りやめる（ページの「保存」をもう一度押した。2026-12-16 押し間違いを戻せるように）。</summary>
    void Withdraw(SiteFound item)
    {
        if (JobOf(item.Id) is { IsActive: true } job && downloads.Withdraw(job))
            status($"保存を取りやめました：{item.Title ?? item.Id}");
        PushStates([item.Id]);
    }

    /// <summary>見終わった作品を確認済みにする。</summary>
    void Confirm(List<SiteFound> shown)
    {
        if (shown.Count == 0) return;
        MarkDone(shown.Select(i => i.Id));
        store.MarkReviewed(source, shown.Select(i => (i.Id, (string?)UrlOf(i.Id, i.Url), i.Title)));
        status($"{Sources.DisplayName(site)} の {shown.Count}件を確認済みにしました。");
        PushStates(shown.Select(i => i.Id));
        review?.Reload();
    }

    /// <summary>集めた作品の確認の窓は、いくつ同時に集めていても 1 つずつ出す（窓が重ならないように）。</summary>
    static readonly SemaphoreSlim confirmGate = new(1, 1);

    /// <summary>
    /// ユーザー（作者・モデル）の作品を全部保存する。先にユーザーのページを見えないブラウザで巡って作品を集め、
    /// 件数（保存済み・保存待ちを除いた数）を確かめてもらってから、通常の保存待ちに入れる。
    /// 別のユーザーの作品も同時に集められる。集めている途中のものは、ダウンロードの一覧の上に出す（そこから中止もできる）。
    /// </summary>
    internal async Task BulkAsync(string? url, string? name)
    {
        if (source == Sources.Booth) { await SaveLibraryAsync(); return; }
        if (!IsUrlOf(source, url) || !BulkCollect.IsUserUrl(source, url)) { downloads.Log($"一括 受け付けないURL {url}"); return; }
        var owner = Window.GetWindow(this);
        name = BulkCollect.UserName(source, url!, name);
        var folderName = name;
        if (name.Length > 60) name = name.Cut(60) + "…";
        // 作者のページそのものが、整理でよく消す作者なら、確かめる窓で知らせる（それでも保存すると決めたら、止めない）
        var stop = store.StopsOftenDeleted && CreatorAccounts.Parse(url) is { } pageOwner && pageOwner.Source == source
            && store.VerdictOf(source, pageOwner.AccountId) is { Stops: true } often ? often : null;
        var language = LanguageNote(url!);
        var inLanguage = language.Length > 0 ? $"（{language}）" : "";
        // 同じユーザーをもう集めているときだけ、中止するか聞く
        var key = CreatorAccounts.Parse(url)?.AccountId ?? url!;
        if (downloads.Collecting.FirstOrDefault(t => t.Source == source && (CreatorAccounts.Parse(t.Url)?.AccountId ?? t.Url) == key) is { } running)
        {
            if (MessageBox.Show(owner, $"「{running.Name}」の作品を集めている途中です。中止しますか？", "MediaShelf - 全部保存",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes) running.Cancel();
            return;
        }
        if (FileNames.ResolveFolder(store, source) is null && store.GetSetting(SettingKeys.AskSavePath) != "true")
        {
            status("保存先が未設定です。先に、上の「保存先を選ぶ」で選んでください。");
            return;
        }
        if (source == Sources.X && !AgreesToCollectX(owner)) return;
        var task = new CollectTask(source, url!, name);
        downloads.Collecting.Add(task);
        try
        {
            DownloadService.Collected found;
            try
            {
                status($"「{name}」の作品{inLanguage}を集めています…（進み具合は「ダウンロード」に出ます）");
                // rule34video の投稿者（/members/123/）は、トップに「お気に入り」なども並ぶので、投稿した動画だけの一覧から集める
                var preferred = source == Sources.Rule34Video && System.Text.RegularExpressions.Regex.IsMatch(new Uri(url!).AbsolutePath, @"^/members/\d+/?$")
                    ? new Uri(url!).GetLeftPart(UriPartial.Path).TrimEnd('/') + "/videos/" : null;
                found = CollectWorks is { } collect ? await collect(url!) : await downloads.CollectItemsAsync(url!, HostPattern(source), ItemPattern(source),
                    (page, count) => Dispatcher.BeginInvoke(() => task.Report(page, count)), task.Cancellation.Token, preferred, BulkLanguage);
            }
            catch (OperationCanceledException)
            {
                status($"「{name}」の作品集めを中止しました。");
                return;
            }
            catch (Exception ex)
            {
                // 何が起きたか分かるよう、記録して画面にも出す（以前は下の帯に出るだけで気付きにくかった）
                var why = ex is TimeoutException ? "ページの応答がありません" : ex.Message;
                downloads.Log($"一括 失敗 {url}：{ex.GetType().Name} {ex.Message}");
                status($"「{name}」の作品を集められませんでした：{why}");
                downloads.Collecting.Remove(task);
                await confirmGate.WaitAsync();
                try { MessageBox.Show(owner, $"「{name}」の作品を集められませんでした。\n\n{why}", "MediaShelf - 全部保存", MessageBoxButton.OK, MessageBoxImage.Warning); }
                finally { confirmGate.Release(); }
                return;
            }

            // 作品IDとURLをこちらでも確かめ、正しくないものは捨てる（ページの中身は信用しない）
            var list = new List<SiteFound>();
            foreach (var i in found.Items)
            {
                if (!Sources.IsValidId(source, i.Id)) continue;
                var itemUrl = Sources.TryParseUrl(i.Url, out var s, out var parsed) && s == source && parsed == i.Id ? i.Url : Sources.CanonicalUrl(source, i.Id);
                var thumb = Uri.TryCreate(i.Thumb, UriKind.Absolute, out var tu) && tu.Scheme is "https" or "http" ? i.Thumb : null;
                list.Add(new(i.Id, itemUrl, i.Title, thumb, Time: i.Time, Pages: i.Pages));
            }
            // 集めた作品は、このユーザーの作品として記録する（作者に登録すると「作者」の画面でつながる）
            if (CreatorAccounts.Parse(url) is { } author && author.Source == source)
                store.RecordItemAccounts(source, list.Select(i => (i.Id, author.AccountId, i.Title, (string?)i.Url, i.Thumb)));

            // もう持っているもの（保存済みと、同じ題名のもの）は、手元のものと比べて選んでもらう
            var owned = await OwnedAsync(list);
            var compared = owned.Count > 0 ? await CompareAsync(list, owned, picks: true) : [];

            // 確認の窓は 1 つずつ。ほかの確認を待つあいだも、一覧には「確認待ち」で残しておく
            task.Report(0, list.Count);
            task.Confirming = true;
            try { await confirmGate.WaitAsync(task.Cancellation.Token); }
            catch (OperationCanceledException)
            {
                status($"「{name}」の全部保存を取りやめました。");
                return;
            }
            try
            {
                if (list.Count == 0)
                {
                    status($"「{name}」のページに作品{inLanguage}が見つかりませんでした。");
                    MessageBox.Show(owner, $"「{name}」のページに作品{inLanguage}が見つかりませんでした。\n{(found.Note is { } why ? why + "。" : "ページの構成が変わったか、ログイン・確認画面が必要な可能性があります。")}",
                        "MediaShelf - 全部保存", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                var states = store.GetStates(source, list.Select(i => i.Id).ToList());
                var saved = list.Count(i => states.TryGetValue(i.Id, out var st) && st.Saved);
                var waiting = list.Count(i => downloads.Find(source, i.Id) is { IsActive: true });
                var todo = list.Where(i => !(states.TryGetValue(i.Id, out var st) && st.Saved) && !owned.ContainsKey(i.Id) && downloads.Find(source, i.Id) is not { IsActive: true }).ToList();
                var detail = (saved > 0 ? $"保存済み {saved}件" : "") + (saved > 0 && waiting > 0 ? "・" : "") + (waiting > 0 ? $"保存待ち {waiting}件" : "");
                var limit = (found.Note is { } note ? $"\n（{note}）" : "") + (list.Count >= BulkCollect.MaxItems ? $"\n（上限の{BulkCollect.MaxItems}件で集めるのを止めました）" : "");
                HashSet<string> again = [];
                if (compared.Count > 0)
                {
                    var header = (stop is null ? "" : stop.Reason + "。\n\n") + $"「{name}」の作品{inLanguage}が {list.Count:N0} 件見つかりました{(waiting > 0 ? $"（保存待ち {waiting:N0} 件）" : "")}。{limit}"
                        + $"\nこのうち {compared.Count:N0} 件は、もう持っているか、同じ題名のものが手元にあります。もう一度保存するものだけ選んでください。";
                    if (AskOwned(owner, new OwnedPanel(header, compared, todo.Count, picks: true, MeasureOnSite)) is not { } chosen || chosen.Count + todo.Count == 0)
                    {
                        status($"「{name}」の全部保存を取りやめました。");
                        return;
                    }
                    again = [.. chosen.Where(r => r.Mine.SameNumber).Select(r => r.Item.Id)];
                    var picked = chosen.Select(r => r.Item.Id).Concat(todo.Select(i => i.Id)).ToHashSet();
                    todo = [.. list.Where(i => picked.Contains(i.Id))];
                }
                else if (todo.Count == 0)
                {
                    status($"「{name}」の作品{inLanguage} {list.Count}件は、すべて保存済みか保存待ちです。");
                    MessageBox.Show(owner, $"「{name}」の作品{inLanguage}が {list.Count}件見つかりましたが、すべて保存済みか保存待ちです。{limit}",
                        "MediaShelf - 全部保存", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                var message = compared.Count > 0 ? null : (stop is null ? "" : stop.Reason + "。\n\n") + $"「{name}」の作品{inLanguage}が {list.Count}件見つかりました。" + (detail.Length > 0 ? $"\n（{detail}）" : "") + limit
                    + $"\n\n{todo.Count}件を保存しますか？\n保存はダウンロードの順番待ちに入り、サイトごとの一時停止もそのまま使えます。";
                if (message is not null && MessageBox.Show(owner, message, "MediaShelf - 全部保存", MessageBoxButton.OKCancel, stop is null ? MessageBoxImage.Question : MessageBoxImage.Warning) != System.Windows.MessageBoxResult.OK)
                {
                    status($"「{name}」の全部保存を取りやめました。");
                    return;
                }
                store.MarkReviewed(source, todo.Select(i => (i.Id, (string?)i.Url, i.Title)));
                // 共作でも、相手ではなくこの作者のフォルダーにまとめる
                if (CreatorAccounts.Parse(url) is { } asked && asked.Source == source)
                    store.RecordBulkAuthor(source, asked.AccountId, folderName, todo.Select(i => i.Id));
                var results = todo.Select(i => downloads.Enqueue(source, i.Id, i.Url, i.Title, force: again.Contains(i.Id), thumbnailUrl: i.Thumb, evenIfStopped: stop is not null)).CountBy(r => r).ToDictionary();
                var skipped = results.GetValueOrDefault(EnqueueResult.Stopped);
                status($"「{name}」の作品 {results.GetValueOrDefault(EnqueueResult.Added)}件の保存を予約しました" + (skipped > 0 ? $"（整理でよく消す作者の {skipped}件は止めました）" : "")
                    + "。進み具合は右の「ダウンロード」の欄で確認できます。");
                PushStates(list.Select(i => i.Id));
                review?.Reload();
            }
            finally { confirmGate.Release(); }
        }
        finally
        {
            downloads.Collecting.Remove(task);
            task.Cancellation.Dispose();
        }
    }

    /// <summary>X の投稿をまとめて集める前に、1 度だけ、アカウントを制限されることがあると伝える。続けるなら true。</summary>
    bool AgreesToCollectX(Window? owner)
    {
        if (store.GetSetting(SettingKeys.CollectXAgreed) == "true") return true;
        if (MessageBox.Show(owner, "X は、プログラムでたくさんの投稿を読むことを規約で認めていません。続けて多く読むと、しばらく見られなくなったり、アカウントを制限されたりすることがあります。\n\n"
                + "そうなりにくいように、3 秒以上あけて少しずつ読み、制限されたらそこで止めます（500 件で数分）。続けますか？\n（この確認は 1 度だけです）",
                "MediaShelf - 全部保存", MessageBoxButton.OKCancel, MessageBoxImage.Information) != System.Windows.MessageBoxResult.OK) return false;
        store.SetSetting(SettingKeys.CollectXAgreed, "true");
        return true;
    }

    /// <summary>作者の画面の「全部保存」から呼ぶ。</summary>
    public void StartBulk(string url, string name) => _ = BulkAsync(url, name);

    /// <summary>作者のページから作品を集める（テストで差し替える。見えないブラウザは、架空のページにつながらない）。</summary>
    internal Func<string, Task<DownloadService.Collected>>? CollectWorks { get; set; }

    /// <summary>
    /// 保存した作品の投稿者（作者）を記録する。作者のページで保存したならそのユーザー、作品のページで保存したなら
    /// ページに載っている作者（モデル・投稿者・作家・サークル）のリンクから。一覧のページで保存したものは分からないので記録しない。
    /// </summary>
    async Task RecordAuthorsAsync(IReadOnlyList<SiteFound> items)
    {
        if (items.Count == 0 || Core is not { } core || BulkCollect.UserPattern(site) is not { } pattern) return;
        if (source is Sources.X or Sources.Misskey) return; // 作者のページにも、ほかの人の投稿が並ぶ。投稿した人は、保存するときに記録する
        try
        {
            var page = core.Source;
            items = [.. items.Select(i => i with { Url = UrlOf(i.Id, i.Url) })];
            if (BulkCollect.IsUserUrl(site, page) && CreatorAccounts.Parse(page) is { } owner && owner.Source == source)
            {
                store.RecordItemAccounts(source, items.Select(i => (i.Id, owner.AccountId, i.Title, (string?)i.Url, i.Thumb)));
                store.RecordBulkAuthor(source, owner.AccountId, BulkCollect.UserName(source, page, null), items.Select(i => i.Id));
                return;
            }
            if (!(Sources.TryParseUrl(page, out var s, out var pageId) && s == source) || items.FirstOrDefault(i => i.Id == pageId) is not { } item) return;
            var json = await core.ExecuteScriptAsync(AuthorLinksScript(pattern));
            var accounts = (JsonSerializer.Deserialize<string[]>(json) ?? [])
                .Select(CreatorAccounts.Parse).OfType<AccountRef>().Where(a => a.Source == source).Select(a => a.AccountId).Distinct().ToList();
            if (accounts.Count > 0) store.RecordItemAccounts(source, accounts.Select(a => (item.Id, a, item.Title, (string?)item.Url, item.Thumb)));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            downloads.Log($"作者の記録 失敗：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>作品のページに載っている、同じサイトの作者ページへのリンクを集めるスクリプト（<see cref="CreatorFolders.AuthorLinkExclusions"/> の欄は除く）。</summary>
    static string AuthorLinksScript(string userPattern) => """
        (() => {
          const re = new RegExp(__PATTERN__), host = location.hostname.replace(/^www\./, ''), out = [];
          for (const a of document.querySelectorAll('a[href]')) {
            if (a.closest(__EXCLUDE__)) continue;
            try {
              const u = new URL(a.href);
              if (u.hostname.replace(/^www\./, '') === host && re.test(u.pathname)) out.push(u.origin + u.pathname);
            } catch { }
          }
          return [...new Set(out)].slice(0, 50);
        })()
        """.Replace("__PATTERN__", JsonSerializer.Serialize(userPattern))
        .Replace("__EXCLUDE__", JsonSerializer.Serialize(CreatorFolders.AuthorLinkExclusions));

    /// <summary>X のプロフィールの文（ほかのサイトは、ページの説明）。</summary>
    const string ProfileScript = """
        (document.querySelector('[data-testid="UserDescription"]')?.innerText ?? document.querySelector('meta[name="description"]')?.content ?? '').slice(0, 2000)
        """;

    public async void RegisterCreator()
    {
        if (Core is not { } core || !IsSiteUrl(core.Source)) { status("ページを読み込んでから押してください。"); return; }
        ShowSite();
        var (url, title) = (core.Source, core.DocumentTitle);
        string? profile = null;
        try { profile = JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync(ProfileScript)); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException) { } // 読めなければ、タイトルだけで見る
        RegisterCreatorRequested?.Invoke(url, title, Cosplay.IsIn(title) || Cosplay.IsIn(profile));
    }

    /// <summary>このサイトのページを開く（取込リストを出していたらサイトの表示に戻す）。</summary>
    public void Open(string url) { returnPoint.Clear(); ShowSite(); Navigate(url); }

    /// <summary>ほかの対応サイトのリンクを押した（保存のボタンが出るように、そのサイトの画面で開いてもらう）。</summary>
    public event Action<string>? ElsewhereRequested;

    /// <summary>ほかの対応サイトのページなら、そのサイトの画面に渡す。渡したら true。ログインの続きは、元のサイトへ戻ってくるので渡さない。</summary>
    bool HandOver(string url)
    {
        if (ElsewhereRequested is null || IsSameSite(url) || !Sources.Screens.Any(s => s != site && IsUrlOf(s, url)) || SignIn().IsMatch(new Uri(url).AbsolutePath))
            return false;
        var away = IsAway;
        Dispatcher.BeginInvoke(() =>
        {
            // 短くした URL のページを通ってきたときは、リンクを押したページに戻しておく
            if (away && Core is { CanGoBack: true } core) core.GoBack();
            ElsewhereRequested?.Invoke(url);
        });
        return true;
    }

    [System.Text.RegularExpressions.GeneratedRegex("oauth|login|signin|authorize|account", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SignIn();

    /// <summary>ほかのサイトの画面から渡されたページ（開いている間は true と、開き終えた URL）。</summary>
    bool handing;
    string? handed;

    /// <summary>「戻る」で、渡したサイトの画面へ戻るか（渡されたページから先へ進んでいる間は、このサイトの中を戻る）。</summary>
    bool HandsBack => returnPoint.Armed && (handing || handed is not null && handed == Core?.Source);

    /// <summary>ほかのサイトの画面のリンクから開く。「〇〇に戻る」と「戻る」で、元のサイトへ戻る。</summary>
    public void OpenLinked(string url, string label, Action onReturn)
    {
        ShowSite();
        handed = null;
        returnPoint.Arm(label, onReturn);
        Navigate(url);
        handing = true;
    }

    /// <summary>保存済みの作品は二重に保存せず、警告して止める。</summary>
    void WarnAlreadySaved(List<SiteFound> items)
    {
        var names = string.Join("\n", items.Take(10).Select(i => "・" + (i.Title ?? i.Id)))
            + (items.Count > 10 ? $"\n…ほか{items.Count - 10}件" : "");
        MessageBox.Show(Window.GetWindow(this), $"すでに保存済みのため、保存を中止しました。\n\n{names}",
            "MediaShelf - 保存済み", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>ASMR Online の画面で、日本語版の DLsite の保存に回した翻訳版（DLsite の作品番号 → この画面の作品）。PushStates で覚える。</summary>
    readonly Dictionary<string, HashSet<string>> sentToDlsite = new(StringComparer.Ordinal);

    /// <summary>保存の状態が変わった作品（src・id）を、この画面で出している作品の ID にする。</summary>
    List<string> IdsShowing(string src, string id)
    {
        if (src == source) return [id];
        if (source == Sources.AsmrOne && src == Sources.Dlsite)
            return [id, .. sentToDlsite.TryGetValue(id, out var from) ? from : []]; // ASMR Online の作品も DLsite の作品番号
        return [];
    }

    /// <summary>この画面の作品の保存（待機中・保存中・失敗など）。翻訳版を日本語版の DLsite の保存に回したものは、回した先のもの。</summary>
    DownloadJob? JobOf(string id)
    {
        var own = downloads.Find(source, id);
        return own is { IsActive: true } ? own
            : source == Sources.AsmrOne && store.GetEditions(source, [id]).TryGetValue(id, out var to) && downloads.Find(Sources.Dlsite, to) is { } sent ? sent
            : own;
    }

    /// <summary>ページ上のバッジに、確認・保存・進捗の状態を送る。</summary>
    void PushStates(IEnumerable<string> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return;
        RefreshItems(list);
        if (Core is null) return;
        var saved = store.GetStates(source, list);
        // ASMR Online の作品は DLsite の作品番号なので、DLsite で保存した作品も保存済みとして出す。
        // 翻訳版を日本語版の DLsite の保存に回したものは、回した先の保存の状態（待機・進み具合・失敗・保存済み）を出す（2026-11-12）
        var editions = source == Sources.AsmrOne ? store.GetEditions(source, list) : [];
        foreach (var (from, to) in editions)
            (sentToDlsite.TryGetValue(to, out var set) ? set : sentToDlsite[to] = []).Add(from);
        string DlsiteId(string id) => editions.TryGetValue(id, out var to) ? to : id;
        var dlsiteSaved = source == Sources.AsmrOne ? store.GetStates(Sources.Dlsite, list.Select(DlsiteId)) : null;
        var items = new Dictionary<string, object>();
        foreach (var id in list)
        {
            saved.TryGetValue(id, out var st);
            var job = downloads.Find(source, id) is { IsActive: true } own ? own
                : editions.ContainsKey(id) && downloads.Find(Sources.Dlsite, DlsiteId(id)) is { } sent ? sent
                : downloads.Find(source, id);
            items[id] = new
            {
                r = st?.Reviewed ?? false,
                s = ((st?.Saved ?? false) || (dlsiteSaved?.TryGetValue(DlsiteId(id), out var ds) == true && ds.Saved)) && job is not { IsActive: true },
                q = job?.State is DownloadState.Waiting or DownloadState.Preparing,
                p = job?.State == DownloadState.Downloading ? (int?)Math.Max(-1, (int)job.Progress) : null,
                f = job?.State == DownloadState.Failed,
                x = job?.State == DownloadState.Stopped ? job.Error : null,
            };
        }
        Post(new { type = "state", hide = Hides, items });
    }

    void Post(object message) => Core?.PostWebMessageAsJson(JsonSerializer.Serialize(message));

    /// <summary>帯で押したことを、ページの overlay.js に伝える。</summary>
    void BarAction(string action) => Post(new { type = "bar-action", action });

    // ───────────── 帯と上の段から ─────────────

    public void GoBack()
    {
        if (HandsBack) returnPoint.ReturnNow();
        else if (CanGoBack) Core?.GoBack();
    }

    public void GoForward() { if (CanGoForward) Core?.GoForward(); }

    public void ReturnNow()
    {
        if (returnPoint.Armed) returnPoint.ReturnNow();
        else if (IsAway) Navigate(lastOwn ?? Home);
    }

    public void Reload() { if (IsList) review?.Reload(); else Core?.Reload(); }

    /// <summary>サイトの最初のページ。</summary>
    public void GoHome()
    {
        FinishedAt = null;
        returnPoint.Clear();
        ShowSite();
        HoldFinish(TimeSpan.FromSeconds(6)); // 届くまでの間に押して、前のページの作品を確認済みにしないように
        Navigate(Home);
    }

    public void FocusPage()
    {
        if (ShowsItems) items!.FocusItems();
        else view.Focus();
    }

    public void PressItem() => BarAction("item");

    /// <summary>作者のページ・作品のページの「全部保存」。</summary>
    public void PressBulk() => BarAction("bulk");

    /// <summary>取込リストを出す。</summary>
    public void ShowList()
    {
        view.Visibility = Visibility.Collapsed;
        if (review is null)
            ContentHost.Children.Add(review = new ReviewPanel(store, source, status, url => { ShowSite(); Navigate(url); })); // 作るときに読む
        else
            review.Reload();
        review.Visibility = Visibility.Visible;
        UpdateItems();
        Changed?.Invoke();
    }

    /// <summary>サイトのページを出す（取込リストから戻る）。</summary>
    public void ShowSite()
    {
        if (review is not null) review.Visibility = Visibility.Collapsed;
        view.Visibility = Visibility.Visible;
        UpdateItems();
        Changed?.Invoke();
    }

    /// <summary>そのサイトの中を言葉で探すページ（検索のページの形が分からないサイトは null）。</summary>
    internal static string? SearchUrl(string source, string words) => source switch
    {
        Sources.Rule34Video or Sources.Hitomi => CreatorSiteSearch.SearchUrl(source, words),
        Sources.Nhentai => $"{Nhentai.Origin}/search/?q={Uri.EscapeDataString(words)}",
        Sources.EHentai => EHentai.SearchUrl(words),
        Sources.X => "https://x.com/search?q=" + Uri.EscapeDataString(words),
        Sources.Pixiv => $"https://www.pixiv.net/tags/{Uri.EscapeDataString(words)}/artworks",
        Sources.Dlsite => $"{Dlsite.Origin}/maniax/fsr/=/keyword/{Dlsite.SearchWords(words)}/",
        Sources.Pawchive => "https://pawchive.pw/posts?q=" + Uri.EscapeDataString(words),
        _ => null,
    };

    /// <summary>
    /// X の投稿の URL だけが入力されていれば、すべて保存を予約して true（空白・改行区切りで複数でもよい）。1件ならその投稿を表示する。
    /// </summary>
    public bool QueueStatusUrls(string text)
    {
        if (source != Sources.X) return false;
        var parts = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var ids = new List<string>();
        var pictures = new HashSet<string>(); // 絵へのリンク（…/photo/1）なら、画像の投稿と分かる
        foreach (var p in parts)
        {
            if (!Sources.TryParseUrl(p, out var s, out var id) || s != source) return false;
            if (!ids.Contains(id)) ids.Add(id);
            if (XPosts.IsPhotoUrl(p)) pictures.Add(id);
        }
        if (ids.Count == 0) return false;
        foreach (var id in ids) StartDownload(new SiteFound(id, Sources.CanonicalUrl(source, id) + (pictures.Contains(id) ? "/photo/1" : ""), null), single: false);
        if (ids.Count == 1) { ShowSite(); Navigate(Sources.CanonicalUrl(source, ids[0])); }
        else status($"{ids.Count}件の保存を予約しました。進み具合は右の「ダウンロード」の欄で確認できます。");
        return true;
    }

    public void PickFolder()
    {
        if (SavePlaceMenu.PickFolder(Window.GetWindow(this), store, source, status)) RefreshFolder();
    }

    /// <summary>フォルダーを開く（CollectView が、今この画面を出している窓のフォルダー画面につなぐ）。</summary>
    public Action<string>? ShowFolder { get; init; }

    public void OpenFolder() => _ = OpenFolderAsync();

    private async Task OpenFolderAsync()
    {
        // サイト名のフォルダ（まだ1件も保存していなければ、その上の保存先）を開く
        var folder = await Task.Run(() => source == Sources.AsmrOne ? CreatorFolders.AsmrOneRoot(store)
            : FileNames.ResolveSaveFolder(store, source) is { } site && Directory.Exists(site) ? site : FileNames.ResolveFolder(store, source));
        if (folder is null) status("保存先が未設定です。");
        else ShowFolder?.Invoke(folder); // あるかどうかは、開く側が裏で確かめる
    }

    int blockedAds;
    void BlockedAd(string url) =>
        status($"押していない別サイト（{(Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : "不明")}）への移動を止めました（{++blockedAds:N0} 件目）。開くときは、上の「…」から。");

    /// <summary>動かせるファイルか（別サイトから勝手に落ちてくることがあるので、保存しない）。</summary>
    static bool IsProgram(string path) => Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".msi" or ".msix" or ".scr" or ".bat" or ".cmd" or ".com" or ".ps1" or ".vbs" or ".js" or ".jse"
        or ".wsf" or ".hta" or ".lnk" or ".jar" or ".apk" or ".dmg" or ".pkg" or ".iso" or ".reg";

    /// <summary>同じサイト（サブドメインを含む）か。広告ブロックの判定用。</summary>
    bool IsSameSite(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return false;
        if (source == Sources.Misskey) return Misskey.IsHost(u.Host);
        string[] domains = site switch
        {
            Sources.Rule34Video => ["rule34video.com"],
            Sources.Hitomi => ["hitomi.la"],
            Sources.Nhentai => ["nhentai.net"],
            // Archive Download の配信サーバー（〇〇.hath.network）も含む
            Sources.EHentai => ["e-hentai.org", "hath.network"],
            Sources.Pawchive => ["pawchive.pw"],
            Sources.X => ["x.com", "twitter.com"],
            // ログインの画面（accounts.pixiv.net）も含む
            Sources.Pixiv => ["pixiv.net"],
            // ログインの画面（login.dlsite.com）・ダウンロード（download.dlsite.com）も含む
            Sources.Dlsite => ["dlsite.com"],
            // ログインの画面（accounts.booth.pm から pixiv のアカウントへ）も含む
            Sources.Booth => ["booth.pm", "pixiv.net"],
            // 本家とミラー
            Sources.AsmrOne => ["asmr.one", "asmr-100.com", "asmr-200.com", "asmr-300.com"],
            _ => [],
        };
        return domains.Any(domain => u.Host.Equals(domain, StringComparison.OrdinalIgnoreCase)
            || u.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsSiteUrl(string? url) => IsUrlOf(site, url);

    /// <summary>保存・記録に使う、作品のページの URL（e-hentai の作品は、hitomi.la の同じ番号のページ）。</summary>
    string UrlOf(string id, string url) => site == source ? url : Sources.CanonicalUrl(source, id);

    /// <summary>そのサイトのページの URL か（画面をまだ作っていないサイトも調べられるように、画面と切り離してある）。</summary>
    internal static bool IsUrlOf(string source, string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && System.Text.RegularExpressions.Regex.IsMatch(u.Host, HostPattern(source));

    internal static string HostPattern(string source) => source switch
    {
        Sources.Rule34Video => @"^(www\.)?rule34video\.com$",
        Sources.Hitomi => @"^(www\.)?hitomi\.la$",
        Sources.Nhentai => @"^(www\.)?nhentai\.net$",
        Sources.EHentai => @"^(www\.)?e-hentai\.org$",
        Sources.Pawchive => @"^(www\.)?pawchive\.pw$",
        Sources.X => @"^((www|mobile)\.)?(x|twitter)\.com$",
        Sources.Pixiv => @"^(www\.)?pixiv\.net$",
        Sources.Dlsite => @"^(www\.|play\.)?dlsite\.com$",
        Sources.AsmrOne => @"^(www\.)?(asmr\.one|asmr-[123]00\.com)$",
        Sources.Misskey => Misskey.HostPattern,
        Sources.Booth => @"^(?:[a-z0-9-]+\.)?booth\.pm$",
        _ => "^$",
    };

    internal static string ItemPattern(string source) => source switch
    {
        Sources.Rule34Video => @"^/videos?/(\d+)(?:/|$)",
        Sources.Hitomi => @"(?:^/(?:galleries|reader)/|-)(\d+)\.html$",
        // 作品と、ページを見ている所（/g/123/4/）。作品のページに並ぶ、中のページへのリンクには、overlay.js がボタンを付けない
        Sources.Nhentai => @"^/g/(\d+)(?:/\d+)?/?$",
        Sources.EHentai => @"^/g/(\d+)/[0-9a-f]+/?$",
        // service・作者・投稿の3つを overlay.js が「.」でつないで作品ID（patreon.123.456）にする
        Sources.Pawchive => @"^/([a-z]+)/user/([A-Za-z0-9_-]+)/post/([A-Za-z0-9_-]+)/?$",
        // 投稿ID だけを取る（ユーザー名の部分は (?:) でグループにしない）
        Sources.X => @"^/(?:[A-Za-z0-9_]{1,15}|i|i/web)/status(?:es)?/(\d+)(?:/|$)",
        Sources.Pixiv => @"^/(?:[a-z]{2}/)?artworks/(\d+)/?$",
        // 作品のページ（/maniax/work/=/product_id/RJ01234567.html など）と、DLsite Play の作品（/work/RJ01234567/… や #/work/RJ01234567。
        // overlay.js は DLsite ではパスに # 以降も付けて調べる）
        Sources.Dlsite => @"^(?:/[a-z_\-]+/(?:work|announce)/=/product_id/((?:RJ|RE|VJ|BJ)\d{6,8})(?:\.html)?/?$|/#?/?work/((?:RJ|RE|VJ|BJ)\d{6,8})(?:[/?]|$))",
        // 作品のページ（/work/RJ01234567）。VJ・BJ の作品（/work/番号/DLSITE/VJ…）は対象外
        Sources.AsmrOne => @"^/work/(RJ(?:\d{6}|\d{8}))/?$",
        // ノート（overlay.js が「ノート@サーバー」にする）
        Sources.Misskey => @"^/notes/([0-9A-Za-z]{8,32})(?:/[a-z-]*)?/?$",
        // 商品のページ。保存ボタンを付けるのはライブラリの商品だけなので、overlay.js はリンクからは探さない
        Sources.Booth => @"^/(?:[a-z]{2}(?:-[a-z]{2})?/)?items/(\d+)/?$",
        _ => "^$",
    };

    /// <summary>
    /// overlay.js の、作品の見つけ方。X と Misskey は投稿（article）ごとに探す（動画や絵がリンクの中にない）。
    /// DLsite Play（play.dlsite.com）は作品のリンクがないことがあるので、サムネイルの画像の作品番号でも探す。
    /// BOOTH はライブラリに並ぶ商品だけ（<see cref="Booth.CardsFunction"/>）。
    /// </summary>
    static string ScriptMode(string source) => source switch { Sources.X => "x", Sources.Misskey => "misskey", Sources.Dlsite => "dlsite", Sources.Booth => "booth", _ => "links" };

    /// <summary>スマホの「集める」で、見えないブラウザに入れるスクリプト（作品の見つけ方はこの画面と同じ。隠す・薄くするはしない。<see cref="SiteReader"/>）。</summary>
    internal static string ReaderScript(string source)
    {
        var config = JsonSerializer.Serialize(new
        {
            source, host = HostPattern(source), pattern = ItemPattern(source), canHide = false, hide = false, reader = true,
            mode = ScriptMode(source),
        });
        return $"window.__mediaDeskConfig = {config};\n{OverlayScript}";
    }

    static string LoadOverlay()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("MediaShelf.App.Collect.Web.overlay.js")
            ?? throw new InvalidOperationException("overlay.js が見つかりません。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
