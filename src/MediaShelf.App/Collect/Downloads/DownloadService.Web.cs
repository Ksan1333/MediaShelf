using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>隠したブラウザーでサイトのページを開いて読む（作者のページ・検索の結果・リンク探し）。</summary>
public sealed partial class DownloadService
{
    static readonly HttpClient web = CreateWebClient();

    static HttpClient CreateWebClient()
    {
        // 大きい動画もあるので全体の時間制限は付けず、キャンセルで止める
        var c = new HttpClient(new Services.LiveHttp.AnswerLimit(new SocketsHttpHandler())) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return c;
    }

    static async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PageTimeout);
        using var response = await web.GetAsync(url, timeout.Token);
        ThrowIfFailed(response);
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>一括保存で集めた作品 1 件。</summary>
    public sealed record CollectedItem(string Id, string Url, string? Title, string? Thumb, string? Time = null, int Pages = 0);

    /// <summary>作者のページから集めたもの。Note は、確かめる窓に添えること（途中で止めた理由・画像の枚数など）。</summary>
    public sealed record Collected(IReadOnlyList<CollectedItem> Items, string? Note = null);

    sealed record CollectPage(List<CollectedItem> Items, string? Next, bool Click);

    /// <summary>
    /// ユーザーのページを見えないブラウザで開き、作品のリンクをページ送りしながら集める（保存はしない）。
    /// 次のページがない・新しい作品が出なくなった・上限（<see cref="BulkCollect.MaxPages"/> ページ、<see cref="BulkCollect.MaxItems"/> 件）で止める。
    /// サイトに負担をかけないよう、ページの間は少し待つ。
    /// </summary>
    public async Task<Collected> CollectItemsAsync(string startUrl, string hostPattern, string itemPattern,
        Action<int, int> progress, CancellationToken ct, string? preferredUrl = null, string? language = null)
    {
        // pixiv の作者のページは、ページを巡らずに作品一覧の API からまとめて読む
        if (Pixiv.UserIdFromUrl(startUrl) is { } pixivUser) return await CollectPixivAsync(pixivUser, progress, ct);
        if (CreatorAccounts.Parse(startUrl) is { Source: Sources.X } onX) return await CollectXAsync(onX.AccountId, progress, ct);
        if (CreatorAccounts.Parse(startUrl) is { Source: Sources.Nhentai } onNhentai) return await CollectNhentaiAsync(onNhentai.AccountId, language, progress, ct);
        if (Misskey.UserFromUrl(new Uri(startUrl)) is { } onMisskey) return await CollectMisskeyAsync(onMisskey, progress, ct);
        Log($"一括 開始 {Short(startUrl)}");
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        var siteUrl = startUrl;
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true; // 非表示だと一覧を描くスクリプトが止まるサイトがあるため、画面の外に置いて表示しておく
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !WebUrl.IsSameSite(a.Uri, siteUrl)) a.Cancel = true; };

            var script = BulkCollect.CollectScript(hostPattern, itemPattern);
            async Task<CollectPage> ReadPageAsync()
            {
                var json = await core.ExecuteScriptAsync(script);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return new([], null, false);
                var list = new List<CollectedItem>();
                foreach (var x in root.GetProperty("items").EnumerateArray())
                {
                    string? S(string name) => x.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (S("id") is { Length: > 0 } id && S("url") is { Length: > 0 } url)
                        list.Add(new(id, url, S("title") is { Length: > 0 } t ? t : null, S("thumb") is { Length: > 0 } th ? th : null, S("time") is { Length: > 0 } time ? time : null));
                }
                var next = root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                return new(list, next, root.TryGetProperty("click", out var c) && c.ValueKind == JsonValueKind.True);
            }
            // 一覧はスクリプトで後から描かれることが多いので、作品の数が落ち着くまで待つ。
            // previous を渡したときは、一覧がそれと入れ替わる（ページ内のページ送り）まで待つ
            async Task<CollectPage> SettleAsync(string? previous)
            {
                var started = Environment.TickCount64;
                CollectPage page = new([], null, false);
                string? last = null;
                var stable = 0;
                while (Environment.TickCount64 - started < 15000)
                {
                    await Task.Delay(1000, ct);
                    page = await ReadPageAsync();
                    var key = string.Join(",", page.Items.Select(i => i.Id));
                    if (previous != null && key == previous) continue;
                    stable = key == last && page.Items.Count > 0 ? stable + 1 : 0;
                    last = key;
                    if (stable >= 2) break;
                }
                return page;
            }

            var found = new Dictionary<string, CollectedItem>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var url = startUrl;
            // 作品だけの一覧（rule34video の投稿者の「Videos」など）があればそちらから。開けなければ元のページ
            if (preferredUrl != null)
            {
                try { await NavigateAsync(core, preferredUrl, ct); url = preferredUrl; }
                catch (InvalidOperationException ex) { Log($"一括 {Short(preferredUrl)} を開けませんでした：{ex.Message}"); }
            }
            if (url == startUrl) await NavigateAsync(core, url, ct);
            visited.Add(url.Split('#')[0]);
            var current = await SettleAsync(null);
            for (var pageNo = 1; ; pageNo++)
            {
                var added = 0;
                foreach (var item in current.Items)
                    if (found.Count < BulkCollect.MaxItems && found.TryAdd(item.Id, item)) added++;
                Log($"一括 {Short(core.Source)} {pageNo}ページ目 +{added}件（計{found.Count}件） 次={Short(current.Next)}");
                progress(pageNo, found.Count);
                if ((pageNo > 1 && added == 0) || found.Count >= BulkCollect.MaxItems || pageNo >= BulkCollect.MaxPages || current.Next is null) break;
                await Task.Delay(1500, ct);
                if (current.Click)
                {
                    var before = string.Join(",", current.Items.Select(i => i.Id));
                    var clicked = await core.ExecuteScriptAsync(BulkCollect.ClickNextScript);
                    if (clicked != "true") break;
                    current = await SettleAsync(before);
                }
                else
                {
                    var next = current.Next.Split('#')[0];
                    if (!visited.Add(next) || !WebUrl.IsSameSite(next, siteUrl)) break;
                    await NavigateAsync(core, next, ct);
                    current = await SettleAsync(null);
                }
            }
            return new([.. found.Values]);
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>作品のサムネイル（作者の画面の作品欄でも使う）。</summary>
    public ThumbnailCache Thumbs => thumbs;

    /// <summary>見えないブラウザを使えるか（起動してブラウザの準備が済んだか）。</summary>
    public bool BrowserReady => environment != null;

    /// <summary>
    /// 作者のページを見えないブラウザで開き、作者のアイコンらしい画像の URL（<see cref="CreatorAvatar.FindScript"/>）と、
    /// プロフィールに載っているリンク（<see cref="CreatorLinks.FindScript"/>）を探す。
    /// 画像やプロフィールは後から描かれることがあるので、少しずつ待って何度か探す。
    /// </summary>
    public async Task<CreatorPageInfo> InspectCreatorPageAsync(string pageUrl, bool wantAvatar, bool wantLinks, CancellationToken ct)
    {
        string? avatar = null;
        var links = new List<string>();
        if (environment is null) return new(null, links);
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true; // 非表示だと画像を描かないサイトがあるため、画面の外に置いて表示しておく
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !WebUrl.IsSameSite(a.Uri, pageUrl)) a.Cancel = true; };
            // 別サイトの埋め込み枠（広告）は読み込まない。アイコンとプロフィールのリンクはページそのものにある
            core.FrameNavigationStarting += (_, a) => { if (!WebUrl.IsSameSite(a.Uri, pageUrl) && !a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) a.Cancel = true; };
            await NavigateAsync(core, pageUrl, ct);
            for (var i = 0; i < 8; i++)
            {
                await Task.Delay(1000, ct);
                if (wantAvatar && avatar is null
                    && JsonSerializer.Deserialize<string?>(await core.ExecuteScriptAsync(CreatorAvatar.FindScript)) is { Length: > 0 } url)
                    avatar = CreatorAvatar.Normalize(url);
                // リンクは、アイコンが描かれた（プロフィールが出た）あとに読む。アイコンが要らないときは少し待ってから
                if (wantLinks && (avatar != null || (!wantAvatar && i >= 2) || i == 7))
                {
                    links = JsonSerializer.Deserialize<List<string>>(await core.ExecuteScriptAsync(CreatorLinks.FindScript)) ?? [];
                    break;
                }
                if (!wantLinks && avatar != null) break;
            }
            Log($"作者のページ {Short(pageUrl)} → アイコン {(avatar is null ? "なし" : Short(avatar))}{(wantLinks ? $"・リンク {links.Count}件" : "")}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
        {
            Log($"作者のページ {Short(pageUrl)} 失敗：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            controller.Close();
        }
        return new(avatar, links);
    }

    /// <summary>同じサイトの中のリンクを全部返す（検索結果のページを読む）。</summary>
    const string SameSiteLinksScript = """
        (() => [...new Set([...document.querySelectorAll('a[href]')].map(a => a.href).filter(h => h.startsWith(location.origin)))])()
        """;

    /// <summary>
    /// 検索結果のページ（1 ページ目だけ。次のページへは送らない）を見えないブラウザで開き、ページの中の同じサイトへのリンクを返す
    /// （2026-11-22: 作者を足したときに hitomi.la・Rule34Video で探す。hitomi.la の検索結果はページのスクリプトが描くので、作者のページへのリンクが出るまで待つ）。
    /// </summary>
    public async Task<List<string>> ReadSearchResultLinksAsync(string searchUrl, CancellationToken ct)
    {
        var links = new List<string>();
        if (environment is null) return links;
        var controller = await environment.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true;
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !WebUrl.IsSameSite(a.Uri, searchUrl)) a.Cancel = true; };
            core.FrameNavigationStarting += (_, a) => { if (!WebUrl.IsSameSite(a.Uri, searchUrl) && !a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) a.Cancel = true; };
            await NavigateAsync(core, searchUrl, ct);
            var stable = 0;
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(1000, ct);
                var now = JsonSerializer.Deserialize<List<string>>(await core.ExecuteScriptAsync(SameSiteLinksScript)) ?? [];
                var users = now.Count(l => CreatorAccounts.Parse(l) is { Source: Sources.Hitomi or Sources.Rule34Video });
                // 作者のページへのリンクが出て、2 秒続けて数が変わらなくなったら読み終わり
                stable = users > 0 && now.Count == links.Count ? stable + 1 : 0;
                links = now;
                if (stable >= 2) break;
            }
            Log($"検索 {Short(searchUrl)} → リンク {links.Count}件");
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
        {
            Log($"検索 {Short(searchUrl)} 失敗：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            controller.Close();
        }
        return links;
    }

    /// <summary>「全部保存」で作品を集めている途中の仕事（ダウンロードの一覧の上に出す）。画面の側（UI のスレッド）で出し入れする。</summary>
    public System.Collections.ObjectModel.ObservableCollection<CollectTask> Collecting { get; } = [];

    /// <summary>アプリ内のブラウザ（サイトのタブと共通）に保存されている、その URL の cookie。</summary>
    async Task<List<NetscapeCookie>> GetCookiesAsync(string url)
    {
        var controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            var list = await controller.CoreWebView2.CookieManager.GetCookiesAsync(url);
            return list.Select(c => new NetscapeCookie(c.Domain, c.Path, c.IsSecure, c.IsHttpOnly,
                    c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds(), c.Name, c.Value))
                .DistinctBy(c => (c.Domain, c.Path, c.Name)).ToList();
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>「タイトル_jp.mp4」の jp。付いていなければファイル名。</summary>
    static string LanguageTag(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var i = name.LastIndexOf('_');
        return i >= 0 && name.Length - i - 1 is >= 2 and <= 3 ? name[(i + 1)..] : Path.GetFileName(path);
    }

    /// <param name="requeue">容量不足のとき、待機中に戻して一時停止する（保存ボタンから始めたもの。サイトのリンクを直接押したものは失敗にする）。</param>
    internal async Task TrackAsync(DownloadJob job, CoreWebView2DownloadOperation op, bool requeue = false)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (yielded, canceled) = (false, false);
        job.CancelDownload = () =>
        {
            if (op.State == CoreWebView2DownloadState.Completed) return;
            canceled = true;
            try { op.Cancel(); } catch (InvalidOperationException) { }
            if (yielded) done.TrySetResult(false); // 止めている間に取りやめると、状態は「中断」のままで知らせが来ない
        };
        op.BytesReceivedChanged += (_, _) =>
        {
            job.SetBytes(op.BytesReceived, (long)(op.TotalBytesToReceive ?? 0));
            RaiseProgress(job);
        };
        op.StateChanged += (_, _) =>
        {
            if (op.State == CoreWebView2DownloadState.Completed) done.TrySetResult(true);
            else if (op.State == CoreWebView2DownloadState.Interrupted && op.InterruptReason != CoreWebView2DownloadInterruptReason.UserPaused) done.TrySetResult(false);
        };
        if (op.State == CoreWebView2DownloadState.Completed) done.TrySetResult(true);
        else if (op.State == CoreWebView2DownloadState.Interrupted) done.TrySetResult(false);

        // 動画を開いている間は止めておく（SaveGate）
        void Yield()
        {
            if (done.Task.IsCompleted) return;
            try
            {
                if (SaveGate.IsHeld && !yielded && op.State == CoreWebView2DownloadState.InProgress)
                {
                    yielded = true;
                    op.Pause();
                }
                else if (!SaveGate.IsHeld && yielded)
                {
                    yielded = false;
                    if (op.State == CoreWebView2DownloadState.Interrupted) op.Resume();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { Log($"保存を止めて譲れない {job.Source}：{ex.Message}"); }
        }
        void OnGate() => dispatcher.BeginInvoke(Yield);
        SaveGate.Changed += OnGate;
        Yield();
        bool completed;
        try { completed = await done.Task; }
        finally { SaveGate.Changed -= OnGate; }
        if (completed)
        {
            job.SetBytes(op.BytesReceived, op.BytesReceived);
            var path = op.ResultFilePath;
            if (job.Path is { } target && target != path && BecomesPdf(job, target))
            {
                try { path = await FinishZipAsync(job, path, target); }
                catch (OperationCanceledException) { job.State = DownloadState.Canceled; }
                catch (Exception ex) when (PostPdf.IsFailure(ex)) { Fail(job, ex.Message, ex); }
                if (job.State != DownloadState.Downloading)
                {
                    job.CancelDownload = null;
                    Raise(job.Source, job.Id);
                    return;
                }
            }
            job.Path = path;
            job.State = DownloadState.Completed;
            if (job.Id.Length > 0) store.RecordSaved(job.Source, job.Id, job.Url, job.Title, path);
            job.CompletedAt = DateTimeOffset.Now;
            job.LogId = store.AddDownloadLog(job.Source, job.Id, job.Title, job.Url, path);
        }
        else if (canceled || op.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled || job.Cancellation.IsCancellationRequested)
            job.State = DownloadState.Canceled;
        else if (requeue && await StopIfOutOfSpaceAsync(job, op.InterruptReason == CoreWebView2DownloadInterruptReason.FileNoSpace))
        {
            // 容量不足：待機中に戻してこのサイトを一時停止した
        }
        else if (op.InterruptReason == CoreWebView2DownloadInterruptReason.FileNoSpace)
            Fail(job, "保存先の空き容量が足りません。空きを作ってから再試行してください。");
        else
            Fail(job, "ダウンロードが中断されました（" + op.InterruptReason + "）", retry: true);
        job.CancelDownload = null;
        Raise(job.Source, job.Id);
    }

    /// <summary>
    /// 作品のページに載っている作者（hitomi.la の作家・サークル、Rule34Video のモデル・投稿者）を作品の投稿者として記録し、
    /// フォルダに使う表示名を返す。分からなければ null。
    /// </summary>
    async Task<string?> RecordPageAuthorAsync(CoreWebView2 core, DownloadJob job)
    {
        if (job.Id.Length == 0 || BulkCollect.UserPattern(job.Source) is not { } pattern) return null;
        try
        {
            var json = await core.ExecuteScriptAsync(CreatorFolders.AuthorLinksScript(pattern));
            var links = JsonSerializer.Deserialize<List<PageLink>>(json) ?? [];
            var bulk = store.BulkAuthorOf(job.Source, job.Id);
            var (accounts, name) = CreatorFolders.PickAuthor(job.Source, links.Select(l => (l.Url ?? "", l.Text ?? "")), bulk);
            if (accounts.Count > 0)
                store.RecordItemAccounts(job.Source, accounts.Select(a => (job.Id, a.AccountId, (string?)job.Title, (string?)job.Url, (string?)null)));
            return CreatorFolders.LocalName(store, job.Source, accounts, name, bulk);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log($"作品のページの作者を読めない {job.Url}：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>作品の作者・タグ・投稿した日を覚える（保存したファイルがライブラリに入るときに付ける）。読めなくても、保存は続ける。</summary>
    async Task RecordPageInfoAsync(CoreWebView2 core, DownloadJob job)
    {
        if (job.Id.Length == 0) return;
        try
        {
            if (job.Source == Sources.Hitomi)
                await RecordHitomiInfoAsync(job);
            else if (PageInfo.Applies(job.Source))
                RememberInfo(job, PageInfo.Parse(await core.ExecuteScriptAsync(PageInfo.Script(job.Source))));
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or TimeoutException or System.Runtime.InteropServices.COMException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log($"作品のページのタグを読めない {job.Url}：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>hitomi.la の作品の記録を覚える。題名が出る前のページから保存を始めた作品（「| Hitomi.la」）は、記録の題名にする。</summary>
    internal async Task RecordHitomiInfoAsync(DownloadJob job)
    {
        if (await ReadHitomiAsync(job.Id, null, job.Cancellation.Token) is not { } gallery) return;
        if (FileNames.IsNameless(job.Title, job.Id) && gallery.Title is { } title) job.Title = title;
        RememberInfo(job, PageInfo.Of(gallery));
    }

    void RememberInfo(DownloadJob job, PageInfo? info)
    {
        if (job.Id.Length > 0 && info is { IsEmpty: false })
            store.RecordPageInfo(job.Source, job.Id, info);
    }

    sealed record PageLink([property: System.Text.Json.Serialization.JsonPropertyName("url")] string? Url,
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string? Text);

    internal static async Task NavigateAsync(CoreWebView2 core, string url, CancellationToken ct)
    {
        var results = System.Threading.Channels.Channel.CreateUnbounded<CoreWebView2NavigationCompletedEventArgs>();
        void Handler(object? s, CoreWebView2NavigationCompletedEventArgs e) => results.Writer.TryWrite(e);
        core.NavigationCompleted += Handler;
        try
        {
            core.Navigate(url);
            CoreWebView2NavigationCompletedEventArgs result;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(PageTimeout);
                try { result = await results.Reader.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException(); }
            }
            if (!result.IsSuccess && StatusCode(result) is 403 or 503)
            {
                // Cloudflare などの確認ページ（403・503）は、少し待つと自動で本来のページに移ることが多い
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(TimeSpan.FromSeconds(25));
                try { while (!result.IsSuccess) result = await results.Reader.ReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            if (!result.IsSuccess) throw new PageFailedException("作品ページを開けませんでした（" + NavigationError(result) + "）", StatusCode(result));
        }
        finally
        {
            core.NavigationCompleted -= Handler;
        }
    }

    /// <summary>ページを開けなかった。</summary>
    /// <param name="status">サイトの返した HTTP の番号（つながらなかったら 0）。</param>
    internal sealed class PageFailedException(string message, int status) : InvalidOperationException(message)
    {
        /// <summary>混み合っていると言われた（429・503）。</summary>
        public bool Busy => status is 429 or 503;

        /// <summary>そのページがない（404）。</summary>
        public bool Missing => status is 404;
    }

    /// <summary>
    /// ページを開けなかった理由。サイトがエラーのページを返したとき WebView2 は「Unknown」としか言わないので、HTTP の番号から説明する。
    /// </summary>
    static int StatusCode(CoreWebView2NavigationCompletedEventArgs e)
    {
        try { return e.HttpStatusCode; }
        catch (Exception ex) when (ex is InvalidCastException or NotImplementedException or System.Runtime.InteropServices.COMException) { return 0; }
    }

    static string NavigationError(CoreWebView2NavigationCompletedEventArgs e)
    {
        var code = StatusCode(e);
        return code switch
        {
            404 or 410 => $"HTTP {code}：作品が削除された可能性があります",
            403 => "HTTP 403：サイトに拒否されました。サイトのタブでその作品を開き、確認画面が出ればそれを済ませてから再試行してください",
            429 => "HTTP 429：アクセスが多すぎます。しばらく待ってから再試行してください",
            503 => "HTTP 503：サイトが一時的に応答できない状態です（混雑か確認画面）。サイトのタブでそのページが開けるか確かめてから再試行してください",
            >= 500 => $"HTTP {code}：サイト側のエラーです。しばらく待ってから再試行してください",
            >= 400 => $"HTTP {code}",
            _ => e.WebErrorStatus switch
            {
                CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.ConnectionReset
                    => "通信が切れました。再試行してください",
                CoreWebView2WebErrorStatus.Timeout => "サイトの応答がありません",
                CoreWebView2WebErrorStatus.HostNameNotResolved or CoreWebView2WebErrorStatus.CannotConnect => "サイトにつながりません",
                CoreWebView2WebErrorStatus.OperationCanceled => "ページの読み込みが途中で止まりました。再試行してください",
                var s => s.ToString(),
            },
        };
    }

    /// <summary>
    /// Rule34Video の作品ページから公式のダウンロードリンク（/get_file/ を含むリンク）を集め、最も高い解像度を選ぶ。
    /// プレビュー動画は除く。ログインしないと出ない画質は、アプリ内ブラウザでログインしておけば対象になる。
    /// </summary>
    static async Task<(string Href, int Quality)> FindRule34LinkAsync(CoreWebView2 core, CancellationToken ct)
    {
        const string script = """
            (() => [...document.querySelectorAll('a[href*="/get_file/"]')]
              .filter(a => !/_preview\.mp4/i.test(a.href))
              .map(a => { const t = (a.textContent || '').trim(); const m = (t + ' ' + a.href).match(/(\d{3,4})p/i);
                          return { href: a.href, q: m ? +m[1] : 0 }; }))()
            """;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var json = await core.ExecuteScriptAsync(script);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
            {
                var best = doc.RootElement.EnumerateArray()
                    .Select(e => (Href: e.GetProperty("href").GetString()!, Quality: e.GetProperty("q").GetInt32()))
                    .OrderByDescending(x => x.Quality).First();
                return best;
            }
            await Task.Delay(1000, ct);
        }
        throw new InvalidOperationException("ダウンロードリンクが見つかりません。ログインが必要な作品か、ページの構成が変わった可能性があります。");
    }

    /// <summary>hitomi.la の作品ページにある公式の Download ボタンを押す。</summary>
    static async Task ClickHitomiDownloadAsync(CoreWebView2 core, CancellationToken ct)
    {
        const string script = """
            (() => { const b = document.querySelector('#dl-button')
                       || [...document.querySelectorAll('a, button')].find(e => /^\s*download\s*$/i.test(e.textContent || ''));
                     if (!b) return false; b.click(); return true; })()
            """;
        for (int attempt = 0; attempt < 15; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (await core.ExecuteScriptAsync(script) == "true") return;
            await Task.Delay(1000, ct);
        }
        throw new InvalidOperationException("作品ページに Download ボタンが見つかりません。");
    }
}
