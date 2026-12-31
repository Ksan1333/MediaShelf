using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>X と Misskey の投稿の、画像と動画の保存（1 つずつと、作者の投稿をまとめて）。</summary>
public sealed partial class DownloadService
{
    /// <summary>X のページを下へ送る間隔（短い間隔で続けると、アカウントを制限されることがある）。</summary>
    static readonly TimeSpan IntervalOnX = TimeSpan.FromSeconds(3);

    /// <summary>下へ送っても続きが来ないとき、終わりとみなすまでの回数。</summary>
    const int QuietOnX = 3;

    /// <summary>X の作者は、1 人ずつ集める（同時に何人も集めると、それだけ早く制限される）。</summary>
    static readonly SemaphoreSlim oneOnX = new(1, 1);

    // ───────────── 投稿を保存する ─────────────

    /// <summary>
    /// 投稿の画像と動画を、1 つずつ取って保存する。保存先は「保存先\作者名（登録した作者の名前か、サイトの表示名）\yyyymmdd-投稿ID_番号.拡張子」。
    /// 前に途中まで保存したものは飛ばす。
    /// </summary>
    async Task SavePostAsync(DownloadJob job, SitePost post, CancellationToken ct)
    {
        string? partial = null;
        try
        {
            store.RecordItemAccounts(post.Source, [(post.Id, post.Account, (string?)post.Title, (string?)post.Url, post.Thumb)]);
            job.Title = post.Title;
            if (StopIfOftenDeleted(job, pageRead: true)) return;
            if (job.Thumbnail is null && post.Thumb is not null) _ = LoadThumbnailAsync(job, post.Thumb);
            var folder = CreatorFolders.FolderOf(store, post.Source, post.Id, post.Name)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            await CreateFolderAsync(folder);
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);
            var (existed, count) = (0, post.Files.Count);
            string? first = null;
            for (var i = 0; i < count; i++)
            {
                var target = Path.Combine(folder, post.FileName(i));
                first ??= target;
                if (await FileExistsAsync(target)) { existed++; continue; }
                job.Detail = count > 1 ? $"{i + 1}/{count}：{Path.GetFileName(target)}" : null;
                job.Progress = i * 100.0 / count;
                RaiseProgress(job);
                partial = target + ".part";
                await DownloadPostFileAsync(job, post.Files[i].Url, partial, i, count, ct);
                await MoveFileAsync(partial, target);
                partial = null;
            }
            var videos = post.Files.Count(f => f.IsVideo);
            var notes = new List<string>();
            if (count > 1) notes.Add(videos == 0 ? $"{count}枚" : videos == count ? $"動画{count}本" : $"画像{count - videos}枚・動画{videos}本");
            if (existed > 0) notes.Add($"前回保存した{existed}件は飛ばしました");
            job.Path = first;
            job.Progress = 100;
            job.Detail = notes.Count > 0 ? string.Join("・", notes) : null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(job.Source, job.Id, job.Url, job.Title, first);
            store.RemoveUnavailable(job.Source, job.Id);
            store.ForgetPost(job.Source, job.Id);
            job.LogId = store.AddDownloadLog(job.Source, job.Id, job.Title, job.Url, first);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (IOException ex) when (IsOutOfSpace(job, ex))
        {
            await StopIfOutOfSpaceAsync(job, diskFull: true);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            PauseSite(job, $"{Sources.DisplayName(job.Source)} から一時的に制限されたため一時停止しました", BusyWait);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException or TaskCanceledException or TimeoutException)
        {
            Fail(job, ex is TaskCanceledException or TimeoutException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            await DeletePartialAsync(partial);
        }
    }

    /// <summary>投稿の画像・動画を 1 つ取る（テストで差し替える）。</summary>
    internal Func<string, string, CancellationToken, Task>? PostFileGetter { get; init; }

    /// <summary>1 つ取る。X の画像で元の大きさのものがなければ、次に大きいものを取る。</summary>
    async Task DownloadPostFileAsync(DownloadJob job, string url, string path, int index, int count, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await (PostFileGetter is { } get ? get(url, path, ct) : DownloadFileAsync(job, url, null, path, index, count, ct));
                return;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden && XPosts.Smaller(url) is { } smaller)
            {
                Log($"{job.Source} {job.Id}：元の大きさの画像がないので、次に大きいものを取ります（{(int)ex.StatusCode!}）");
                url = smaller;
            }
        }
    }

    // ───────────── X ─────────────

    /// <summary>
    /// X の投稿を、読んである（まとめて集めた）か、画像の投稿なら、yt-dlp を使わずに保存する。保存した（失敗・中止も含めて決着した）ら true。
    /// 元より小さい動画しか分かっていないときは、もっと大きいものを取れる yt-dlp に任せる。
    /// </summary>
    /// <param name="read">読んでいなければ、投稿のページを開いて読む。</param>
    async Task<bool> SaveXPostAsync(DownloadJob job, bool read)
    {
        var ct = job.Cancellation.Token;
        var post = store.FindPost(Sources.X, job.Id);
        job.IsLight = post is not null;
        if (post is null && read)
        {
            job.Detail = "投稿を読み込んでいます…";
            RaiseProgress(job);
            try { post = await ReadXPostAsync(job.Id, job.Url, ct); }
            catch (Exception) when (ct.IsCancellationRequested) { job.State = DownloadState.Canceled; return true; }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
            {
                Log($"X の投稿を読めない {job.Id}：{ex.GetType().Name} {ex.Message}");
            }
        }
        if (post is null || post.Files.All(f => f.IsVideo) && post.Files.Any(f => f.IsReduced) && store.GetSetting(SettingKeys.YtDlpPath) is { } exe && File.Exists(exe)) return false;
        await SavePostAsync(job, post, ct);
        return true;
    }

    /// <summary>投稿のページを見えないブラウザで開いて読む。読めなければ、出ている絵から画像だけを読む。どちらもだめなら null。</summary>
    async Task<SitePost?> ReadXPostAsync(string id, string url, CancellationToken ct)
    {
        using var page = await XReader.OpenAsync(environment!, hostWindow, XDownload.StatusUrl(id), ct);
        if (await page.WaitAsync(() => page.Find(id) is not null || page.IsLimited || page.AsksLogin, TimeSpan.FromSeconds(12), ct) && page.Find(id) is { } post) return post;
        if (page.IsLimited) throw new InvalidOperationException("X から一時的に制限されています");
        var found = JsonSerializer.Deserialize<string>(await page.Core.ExecuteScriptAsync(ComikeBrowser.FindTweet.Replace("%ID%", id)));
        if (string.IsNullOrEmpty(found)) return null;
        using var doc = JsonDocument.Parse(found);
        var files = doc.RootElement.GetProperty("photos").EnumerateArray().Select(p => XPosts.Original(p.GetProperty("src").GetString() ?? "")).OfType<PostFile>().ToList();
        var user = doc.RootElement.GetProperty("user").GetString() is { Length: > 0 } u ? u : CreatorAccounts.AccountOfItem(Sources.X, id, url);
        return files.Count == 0 || user is null ? null
            : new(Sources.X, id, $"https://x.com/{user}/status/{id}", user.ToLowerInvariant(), user, doc.RootElement.GetProperty("text").GetString() ?? "", XPosts.TimeOf(id), files);
    }

    /// <summary>
    /// X の作者の投稿（画像か動画のあるもの）を集める。本人の「メディア」のページを見えないブラウザで開き、ゆっくり下へ送りながら、ページが読んだ投稿を覚える。
    /// アクセスが多すぎると言われたら、そこまでで止める。
    /// </summary>
    async Task<Collected> CollectXAsync(string account, Action<int, int> progress, CancellationToken ct)
    {
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        await oneOnX.WaitAsync(ct);
        try { return await CollectXInTurnAsync(environment, account, progress, ct); }
        finally { oneOnX.Release(); }
    }

    async Task<Collected> CollectXInTurnAsync(CoreWebView2Environment environment, string account, Action<int, int> progress, CancellationToken ct)
    {
        Log($"一括 開始 X @{account}");
        using var page = await XReader.OpenAsync(environment, hostWindow, XPosts.MediaPage(account), ct);
        var links = new Dictionary<string, (string Url, string? Thumb)>();
        List<SitePost> Mine() => [.. page.Posts.Where(p => p.Account == account).Take(BulkCollect.MaxItems)];
        var (quiet, seen, answers) = (0, 0, 0);
        for (var round = 1; ; round++)
        {
            var (before, limit) = (answers, TimeSpan.FromSeconds(round == 1 ? 25 : 10));
            await page.WaitAsync(() => page.Answers > before || page.IsLimited || page.AsksLogin, limit, ct);
            if (round == 1 && page.Posts.Count == 0 && !page.IsLimited && !page.AsksLogin && await page.PassNoticeAsync())
                await page.WaitAsync(() => page.Posts.Count > 0 || page.IsLimited, limit, ct);
            answers = page.Answers;
            if (page.Posts.Count == 0)
                foreach (var (id, url, thumb) in await page.ReadLinksAsync(account)) links.TryAdd(id, (url, thumb)); // 返事の形が変わって読めないとき
            var count = Math.Max(Mine().Count, links.Count);
            quiet = count > seen ? 0 : quiet + 1;
            seen = count;
            progress(round, count);
            if (page.AsksLogin && count == 0) throw new InvalidOperationException("X にログインしていないので読めません。サイトの X でログインしてから、もう一度試してください。");
            if (page.IsLimited && count == 0) throw new InvalidOperationException("X から一時的に制限されています。15 分ほどおいてから、もう一度試してください。");
            if (page.IsLimited || quiet >= QuietOnX || count >= BulkCollect.MaxItems || round >= BulkCollect.MaxPages * 2) break;
            await Task.Delay(IntervalOnX + TimeSpan.FromMilliseconds(Random.Shared.Next(1500)), ct);
            await page.ScrollDownAsync();
        }
        var posts = Mine();
        store.RecordPosts(posts);
        Log($"一括 X @{account} 計{Math.Max(posts.Count, links.Count)}件（返事 {answers}{(page.IsLimited ? "・制限された" : "")}{(posts.Count == 0 && links.Count > 0 ? "・絵のリンクから" : "")}）");
        return new(posts.Count > 0
                ? [.. posts.Select(p => new CollectedItem(p.Id, p.Url + (p.Files[0].IsVideo ? "" : "/photo/1"), p.Title, p.Thumb))]
                : [.. links.Select(l => new CollectedItem(l.Key, l.Value.Url, null, l.Value.Thumb))],
            page.IsLimited ? "X から一時的に制限されたので、ここまでで止めました。残りは、時間をおいてもう一度「全部保存」を押すと続けられます" : CountOf(posts));
    }

    static string? CountOf(IReadOnlyCollection<SitePost> posts) =>
        posts.Count == 0 ? null : (posts.Sum(p => p.Files.Count(f => !f.IsVideo)), posts.Sum(p => p.Files.Count(f => f.IsVideo))) is var (pictures, videos)
            ? string.Join("・", new[] { pictures > 0 ? $"画像 {pictures:N0}枚" : "", videos > 0 ? $"動画 {videos:N0}本" : "" }.Where(t => t.Length > 0)) : null;

    // ───────────── Misskey ─────────────

    /// <summary>そのサーバーが Misskey（と、同じ API の仲間）か。つながらなければ false。</summary>
    internal static async Task<bool> IsMisskeyAsync(string host)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { return Misskey.IsMisskey(await GetTextAsync(Misskey.NodeInfoUrl(host), limit.Token)); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { return false; }
    }

    /// <summary>API を、見えないブラウザで開いたサーバーのページの中から読む（ログインしていれば、その人として）。</summary>
    static async Task<string> MisskeyGetAsync(CoreWebView2Controller page, (string Path, object Body) api, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(await EvaluateAsync(page.CoreWebView2, Misskey.FetchScript(api.Path, api.Body), ct)
            ?? throw new HttpRequestException("Misskey から読めませんでした。"));
        var (status, text) = (doc.RootElement.GetProperty("status").GetInt32(), doc.RootElement.GetProperty("text").GetString() ?? "");
        if (status == 200) return text;
        if (status == 429) throw new HttpRequestException("Misskey から一時的に制限されています（アクセスが多すぎます）。", null, HttpStatusCode.TooManyRequests);
        throw Misskey.Failure(status, text, doc.RootElement.GetProperty("signedIn").GetBoolean());
    }

    /// <summary>Misskey のノートの画像と動画を保存する。</summary>
    async Task RunMisskeyAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        CoreWebView2Controller? page = null;
        try
        {
            var post = store.FindPost(Sources.Misskey, job.Id);
            if (post is null)
            {
                job.Detail = "ノートを読み込んでいます…";
                var (note, host) = Misskey.Split(job.Id);
                page = await OpenQuietAsync(Misskey.BlankPage(host), $"https://{host}", ct);
                post = Misskey.ParseNotes(await MisskeyGetAsync(page, Misskey.NoteApi(note), ct), host).Posts.FirstOrDefault()
                    ?? throw new MisskeyException("このノートには、保存できる画像も動画もありません。", unavailable: true);
            }
            await SavePostAsync(job, post, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            PauseSite(job, "Misskey から一時的に制限されたため一時停止しました", BusyWait);
        }
        catch (MisskeyException ex) when (ex.Unavailable)
        {
            store.RecordUnavailable(job.Source, job.Id, job.Title, job.Url, job.Folder, ex.Message);
            job.Error = ex.Message;
            job.Detail = null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Unavailable;
        }
        catch (Exception ex) when (ex is MisskeyException or HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException or TimeoutException
                                   or System.Runtime.InteropServices.COMException)
        {
            Fail(job, ex is TaskCanceledException or TimeoutException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            page?.Close();
        }
    }

    /// <summary>Misskey の作者のノート（画像か動画のあるもの。リノートは除く）を、API から新しい順に集める。</summary>
    async Task<Collected> CollectMisskeyAsync(Misskey.UserPage user, Action<int, int> progress, CancellationToken ct)
    {
        Log($"一括 開始 Misskey {user.AccountId}");
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        var posts = new Dictionary<string, SitePost>();
        var (hidden, limited) = (0, false);
        var page = await OpenQuietAsync(Misskey.BlankPage(user.Host), $"https://{user.Host}", ct);
        try
        {
            var (id, _) = Misskey.ParseUser(await MisskeyGetAsync(page, Misskey.UserApi(user), ct));
            string? until = null;
            for (var batch = 1; ; batch++)
            {
                string json;
                try { json = await MisskeyGetAsync(page, Misskey.NotesApi(id, until), ct); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests && posts.Count > 0) { limited = true; break; }
                var (found, last, unseen) = Misskey.ParseNotes(json, user.Host);
                foreach (var post in found.Where(p => p.Account == user.AccountId)) posts.TryAdd(post.Id, post);
                hidden += unseen;
                progress(batch, posts.Count);
                // 見られないノートを除いた分だけ短く返ることがあるので、空になるまで読む
                if (last is null || last == until || posts.Count >= BulkCollect.MaxItems || batch >= BulkCollect.MaxPages) break;
                until = last;
                await Task.Delay(1500, ct);
            }
        }
        finally
        {
            page.Close();
        }
        if (posts.Count == 0 && hidden > 0) throw new MisskeyException("ログインしないと見られないノートです。Misskey の画面でログインしてから再試行してください。");
        var list = posts.Values.Take(BulkCollect.MaxItems).ToList();
        store.RecordPosts(list);
        Log($"一括 Misskey {user.AccountId} 計{list.Count}件（見られない {hidden}）");
        return new([.. list.Select(p => new CollectedItem(p.Id, p.Url, p.Title, p.Thumb))],
            limited ? "サーバーから一時的に制限されたので、ここまでで止めました。残りは、時間をおいてもう一度「全部保存」を押すと続けられます" : CountOf(list));
    }
}
