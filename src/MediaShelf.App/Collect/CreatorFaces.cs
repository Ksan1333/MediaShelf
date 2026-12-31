using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 作者の丸いアイコン。作者のアカウントのページから取り出したアイコン（プロフィール画像）を出す。
/// まだない（取りに行く前・取れなかった）ときは、名前の頭文字を名前から決まる色の丸で出す。
/// </summary>
public class CreatorFace : INotifyPropertyChanged
{
    static readonly string[] Palette = ["#C8442F", "#2E4A62", "#8A6528", "#4F7A5A", "#7A4E8C", "#1F1B16", "#A33A5B", "#2F6FB5"];

    public CreatorFace(CreatorSummary c)
    {
        Creator = c;
        Initial = c.Name.Length > 0 ? System.Globalization.StringInfo.GetNextTextElement(c.Name) : "?"; // 絵文字で始まる名前もある
        Color = Palette[(int)((uint)StableHash(c.Name) % (uint)Palette.Length)];
    }

    public CreatorSummary Creator { get; }
    public string Initial { get; }
    /// <summary>名前から決まる丸の色（同じ人はいつも同じ色）。</summary>
    public string Color { get; }

    ImageSource? avatar;
    public ImageSource? Avatar
    {
        get => avatar;
        set
        {
            avatar = value;
            PropertyChanged?.Invoke(this, new(nameof(Avatar)));
            PropertyChanged?.Invoke(this, new(nameof(AvatarVisibility)));
            PropertyChanged?.Invoke(this, new(nameof(InitialVisibility)));
        }
    }
    public Visibility AvatarVisibility => avatar is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InitialVisibility => avatar is null ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    static int StableHash(string text)
    {
        unchecked
        {
            int h = 17;
            foreach (var ch in text) h = h * 31 + ch;
            return h;
        }
    }
}

/// <summary>X・pixiv のアカウントの「再読み込み」の結果（足したアカウントと、アイコンを取り直せたか、ほかの作者に登録してあったもの）。</summary>
public sealed record XReloadResult(List<AccountRef> Added, bool Avatar, List<TakenAccount>? Elsewhere = null);

/// <summary>作者のほかのサイトを調べた結果。</summary>
/// <param name="Elsewhere">プロフィールに載っていたのに、ほかの作者に登録してあったもの。</param>
public sealed record CreatorLookup(CreatorSummary Creator, List<AccountRef> Added, List<TakenAccount> Elsewhere)
{
    /// <summary>画面の下に出す文。</summary>
    public string Text => (Added.Count > 0 ? $"作者「{Creator.Name}」に {Names(Added)} のアカウントを足しました。"
            : Elsewhere.Count > 0 ? "" : $"作者「{Creator.Name}」のほかのサイトは見つかりませんでした。")
        + (Elsewhere is [var first, ..]
            ? $"「{Creator.Name}」のプロフィールの {Names(Elsewhere.Where(t => t.OwnerId == first.OwnerId).Select(t => t.Account))} は「{first.Owner}」に登録してあります。同じ人なら、作者のページで 1 人にまとめられます。" : "");

    /// <summary>「pixiv・fantia.jp」（同じサイトは 1 つ）。</summary>
    internal static string Names(IEnumerable<AccountRef> accounts) =>
        string.Join("・", accounts.Select(a => CreatorAccounts.SiteName(a.Source) is "Web" ? new Uri(a.Url).Host : CreatorAccounts.SiteName(a.Source)).Distinct());
}

/// <summary>
/// 作者の情報を自動で集める。まだ調べていない作者を 1 人ずつ、見えないブラウザで調べる。
/// <list type="number">
/// <item>X・pixiv のプロフィール（自己紹介・ウェブサイト欄）のリンクと、そこから行けるリンク集（lit.link など）に載っている、
/// 作者のほかのサイトのアカウント（pixiv・FANBOX・Fantia など）を足す。ほかの作者に登録してあって足せなかったものは、覚えて作者のページに出す。</item>
/// <item>Pawchive の作者の一覧から、この作者のページを探して足す（pixiv・FANBOX・Patreon のアカウントか、名前が同じ作者）。</item>
/// <item>アカウントのページからアイコン（プロフィール画像）を取り出し、データフォルダの creators に「作者の ID.img」で保存する。</item>
/// </list>
/// 調べたこと（見つからなかったときも）は記録し、アカウントを変えるか「アイコンを取り直す」まで調べ直さない。
/// 利用者が作者から外したアカウントは、もう足さない。
/// </summary>
public sealed class CreatorAutoFill(string dataFolder, Store store, DownloadService downloads, PawchiveDirectory pawchive)
{
    const long MaxBytes = 5 << 20;
    static readonly HttpClient http = CreateClient();
    static readonly HttpClient shortener = CreateShortener();

    readonly string folder = Path.Combine(dataFolder, "creators");
    readonly Dictionary<long, ImageSource> cache = [];
    readonly Dictionary<long, List<WeakReference<CreatorFace>>> faces = [];
    readonly Queue<long> queue = new();
    readonly HashSet<long> queued = [];
    bool running;

    /// <summary>作者のほかのサイトを調べ終わったとき。</summary>
    public event Action<CreatorLookup>? LookedUp;

    /// <summary>ブラウザを起動する（登録したとき・読み直すとき。サイトの画面をまだ開いていなくても調べられるように）。</summary>
    public Func<Task>? StartBrowser { get; set; }

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) MediaShelf/1.0");
        return c;
    }

    static HttpClient CreateShortener()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return c;
    }

    string PathFor(long id) => Path.Combine(folder, $"{id}.img");

    /// <summary>保存してあるアイコンを出し、まだ調べていない作者なら調べる順番に入れる。</summary>
    public void Apply(CreatorFace face)
    {
        var c = face.Creator;
        if (!faces.TryGetValue(c.Id, out var list)) faces[c.Id] = list = [];
        list.RemoveAll(w => !w.TryGetTarget(out _));
        list.Add(new(face));
        if (cache.TryGetValue(c.Id, out var image)) face.Avatar = image;
        else DecodeLater(c.Id);
        if (!c.LinksChecked || (!c.AvatarChecked && c.Accounts.Count > 0)) Enqueue(c.Id);
    }

    /// <summary>保存してあるアイコンを、裏で width の幅で読む（作者のページの大きい顔。なければ null）。</summary>
    public Task<ImageSource?> DecodeAsync(long id, int width)
    {
        var path = PathFor(id);
        return Task.Run(() => Decode(path, width));
    }

    /// <summary>アイコンのファイルが保存してあるか（読み終わる前でも分かる。「アイコンなし」の絞り込み用）。</summary>
    public bool HasAvatar(long id) => cache.ContainsKey(id) || File.Exists(PathFor(id));

    // 読む順番（画面のスレッドだけで触る）
    readonly HashSet<long> decoding = [];
    readonly List<long> decodeQueue = [];
    bool decodeRunning;

    /// <summary>
    /// 保存してあるアイコンを裏で読み、読めたら出す。読むまでは頭文字の丸
    /// （2026-11-12 ユーザー指摘「作者別ページを開くと重い」: 作者 200 人超のアイコンを、画面を出す前にまとめて読んで 1 秒以上止まっていた）。
    /// 読むのは裏のスレッド 1 本で順に（1 枚ずつ別のスレッドで同時に読むと、235 枚で 2 分かかった）。
    /// </summary>
    void DecodeLater(long id)
    {
        if (!decoding.Add(id)) return;
        decodeQueue.Add(id);
        if (!decodeRunning) _ = DecodeQueuedAsync(System.Windows.Threading.Dispatcher.CurrentDispatcher);
    }

    async Task DecodeQueuedAsync(System.Windows.Threading.Dispatcher dispatcher)
    {
        decodeRunning = true;
        try
        {
            while (decodeQueue.Count > 0)
            {
                var batch = decodeQueue.Select(id => (Id: id, Path: PathFor(id))).ToList();
                decodeQueue.Clear();
                await Task.Run(() =>
                {
                    foreach (var (id, path) in batch)
                    {
                        var image = Decode(path, 96);
                        dispatcher.BeginInvoke(() => Decoded(id, image));
                    }
                });
            }
        }
        finally { decodeRunning = false; }
    }

    void Decoded(long id, ImageSource? image)
    {
        decoding.Remove(id);
        // 読んでいる間に取り直したアイコン（cache に入っている）のほうを使う
        if (image is null || cache.ContainsKey(id)) return;
        cache[id] = image;
        if (faces.TryGetValue(id, out var list))
            foreach (var w in list) if (w.TryGetTarget(out var f) && f.Avatar is null) f.Avatar = image;
    }

    /// <summary>アイコンを取り直す（いまのアイコンは取れるまでそのまま出す）。</summary>
    public void Refetch(CreatorSummary c)
    {
        store.ResetCreatorAvatar(c.Id);
        startsBrowser = true;
        if (c.Accounts.Count > 0) Enqueue(c.Id);
    }

    /// <summary>
    /// X・pixiv のアカウントの「再読み込み」。そのプロフィールのリンクからアカウントを足し直し（すでにあるものは足さない）、
    /// アイコンも取り直して上書きする（そこで取れなければほかのアカウントのページから）。ほかの作者を調べている途中なら、その後に調べる。
    /// </summary>
    public Task<XReloadResult> Reload(CreatorSummary c, AccountRef account)
    {
        if (reloads.TryGetValue(c.Id, out var pending)) return pending.Done.Task;
        var request = new XReload(account, new TaskCompletionSource<XReloadResult>());
        reloads[c.Id] = request;
        startsBrowser = true;
        Enqueue(c.Id);
        return request.Done.Task;
    }

    sealed record XReload(AccountRef Account, TaskCompletionSource<XReloadResult> Done);
    readonly Dictionary<long, XReload> reloads = [];

    /// <summary>頼まれて調べる作者（調べ終わったら、見つからなかったときも知らせる）。</summary>
    readonly HashSet<long> asked = [];
    /// <summary>次に調べるとき、ブラウザがまだなら起動する（一覧に出ただけの作者のためには起動しない）。</summary>
    bool startsBrowser;

    /// <summary>
    /// 登録した作者のほかのサイトを、すぐに調べる。前は、作者別の一覧に出るまで調べなかった
    /// （2026-12-31 ユーザー指摘「作者を登録したときに、自動で関連サイトが登録されない」: 即売会から登録した 34 人は、翌日に作者別を開いてから調べていた）。
    /// </summary>
    /// <param name="ask">1 人を自分で登録した・足した（前に調べていても調べ、結果をいつも知らせる）。</param>
    public void LookUp(IEnumerable<long> ids, bool ask = false)
    {
        foreach (var id in ids)
        {
            if (ask) asked.Add(id);
            startsBrowser = true;
            Enqueue(id);
        }
    }

    /// <summary>登録したあと、調べる前に閉じた作者を調べる（ブラウザが使えるようになったとき）。</summary>
    public async Task LookUpMissedAsync()
    {
        var missed = await Task.Run(() => store.GetCreators().Where(c => !c.LinksChecked).Select(c => c.Id).ToList());
        foreach (var id in missed) Enqueue(id);
    }

    /// <summary>作者を削除したとき、保存したアイコンも消す。</summary>
    public void Forget(long id)
    {
        cache.Remove(id);
        faces.Remove(id);
        try { File.Delete(PathFor(id)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void Enqueue(long id)
    {
        if (!queued.Add(id)) return;
        queue.Enqueue(id);
        if (!running) _ = PumpAsync();
    }

    /// <summary>ブラウザの準備を待つ上限と、確かめる間隔。</summary>
    internal static readonly TimeSpan BrowserWaitLimit = TimeSpan.FromMinutes(3), BrowserWaitStep = TimeSpan.FromSeconds(2);

    async Task PumpAsync()
    {
        running = true;
        try
        {
            // 起動直後はブラウザの準備ができていないので待つ。
            // 2026-11-19: 待つのは BrowserWaitLimit まで（前は上限がなく、ブラウザが用意できないと 2 秒ごとに起き続けた）。
            // 間に合わなければ今回はやめ、頼まれていたものを忘れる（ブラウザが使えるようになったら、調べていない作者から調べ直す）
            var waited = TimeSpan.Zero;
            while (!downloads.BrowserReady)
            {
                if (startsBrowser)
                {
                    startsBrowser = false;
                    if (StartBrowser is { } start) await start();
                    if (downloads.BrowserReady) break;
                }
                if (waited >= BrowserWaitLimit)
                {
                    downloads.Log("作者の自動調べ: ブラウザの準備ができないので、今回はやめた");
                    queue.Clear();
                    queued.Clear();
                    asked.Clear();
                    foreach (var pending in reloads.Values)
                        pending.Done.TrySetResult(new([], false));
                    reloads.Clear();
                    return;
                }
                await Task.Delay(BrowserWaitStep);
                waited += BrowserWaitStep;
            }
            startsBrowser = false;
            while (queue.TryDequeue(out var id))
            {
                try { await ProcessAsync(id); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    downloads.Log($"作者 {id} の自動調べで失敗：{ex.GetType().Name} {ex.Message}");
                }
                finally { queued.Remove(id); asked.Remove(id); }
                // 調べている途中に「再読み込み」が押されたら、もう一度調べる
                if (reloads.ContainsKey(id)) Enqueue(id);
                await Task.Delay(1500); // サイトに続けてアクセスしないよう、少し間をあける
            }
        }
        finally { running = false; }
    }

    async Task ProcessAsync(long id)
    {
        if (store.GetCreators().FirstOrDefault(x => x.Id == id) is not { } c)
        {
            if (reloads.Remove(id, out var gone)) gone.Done.TrySetResult(new([], false));
            return;
        }
        var wantAvatar = !c.AvatarChecked;
        string? avatarUrl = null, avatarPage = null;
        var inspected = new HashSet<string>();

        // 「再読み込み」を押した X のアカウントがあれば、そのプロフィールだけを調べ直し、アイコンも取り直す（上書き）
        if (reloads.Remove(id, out var reload))
        {
            var result = new XReloadResult([], false);
            try
            {
                var links = await ReadProfilesAsync([reload.Account], true);
                var (found, paw) = await AddLinkedAccountsAsync(c, links);
                if (found.Added.Count > 0) c = store.GetCreators().FirstOrDefault(x => x.Id == id) ?? c;
                if (paw) store.MarkCreatorLinksChecked(c.Id);
                var image = await FetchAvatarAsync(c, avatarUrl, avatarPage, inspected);
                result = new XReloadResult(found.Added, image != null, found.Elsewhere);
                if (found.Added.Count > 0 || found.Elsewhere.Count > 0) LookedUp?.Invoke(found);
            }
            finally { reload.Done.TrySetResult(result); }
            return;
        }

        var isAsked = asked.Contains(id);
        if (!c.LinksChecked || isAsked)
        {
            var links = await ReadProfilesAsync(c.Accounts, wantAvatar);
            var (found, paw) = await AddLinkedAccountsAsync(c, links);
            if (found.Added.Count > 0) c = store.GetCreators().FirstOrDefault(x => x.Id == id) ?? c;
            // Pawchive の一覧が取れなかったときは、次に起動したときにもう一度調べる
            if (paw) store.MarkCreatorLinksChecked(c.Id);
            if (isAsked || found.Added.Count > 0 || found.Elsewhere.Count > 0) LookedUp?.Invoke(found);
        }

        if (wantAvatar && c.Accounts.Count > 0) await FetchAvatarAsync(c, avatarUrl, avatarPage, inspected);

        // プロフィールのリンクを読む。アイコンも、いっしょに見つける
        Task<List<string>> ReadProfilesAsync(IEnumerable<AccountRef> accounts, bool avatar)
        {
            var isFirst = true;
            return CreatorProfiles.ReadAsync(accounts, async at =>
            {
                if (!isFirst) await Task.Delay(1500);
                isFirst = false;
                var info = at.Source == Sources.Pixiv
                    ? await downloads.ReadPixivProfileAsync(at.AccountId, CancellationToken.None)
                    : await downloads.InspectCreatorPageAsync(at.Url, avatar && avatarUrl is null, wantLinks: true, CancellationToken.None);
                if (at.Source == Sources.X || info.Avatar != null) inspected.Add(at.Url);
                if (avatarUrl is null && info.Avatar != null) (avatarUrl, avatarPage) = (info.Avatar, at.Url);
                return info.Links;
            }, ExpandAsync, a => store.IsOthersAccount(id, a));
        }
    }

    /// <summary>
    /// プロフィールのリンクと、そこから行けるリンク集・Pawchive の一覧から作者のアカウントを探して足す
    /// （すでにある・利用者が外した・ほかの作者のアカウントは足さない）。見つけたものと、Pawchive の一覧を見られたかを返す。
    /// </summary>
    async Task<(CreatorLookup Found, bool Pawchive)> AddLinkedAccountsAsync(CreatorSummary c, IEnumerable<string> links)
    {
        var found = new List<AccountRef>();
        var hubs = c.Accounts.Where(a => CreatorLinks.IsLinkHub(a.Url)).Select(a => a.Url).ToList();
        foreach (var url in links)
        {
            // プロフィールのリンクは全部足す（別の X のアカウント・リンク集そのものも）
            if (CreatorLinks.IsLinkHub(url)) hubs.Add(url);
            if (CreatorLinks.ToProfileAccount(url) is { } a) found.Add(a);
        }
        // リンク集は、載っているリンクのうち作者のページと分かるものを足す（多くても 3 つまで）
        foreach (var hub in hubs.Distinct().Take(3))
        {
            var info = await downloads.InspectCreatorPageAsync(hub, wantAvatar: false, wantLinks: true, CancellationToken.None);
            foreach (var link in info.Links.Distinct())
                if (await ExpandAsync(link) is { } url && CreatorLinks.ToAccount(url) is { } a) found.Add(a);
        }
        var elsewhere = store.NoteElsewhere(c.Id, found); // 本人のプロフィールに載っていたものだけ（名前で探したものは、同じ名前の別の人かもしれない）
        var paw = await pawchive.GetAsync(fresh: true);
        if (paw != null) found.AddRange(paw.Find(c.Name, c.Accounts.Concat(found)));
        // hitomi.la・Rule34Video を名前で検索し、検索結果の 1 ページ目に名前が同じ作者のページがあれば足す（2026-11-22 ユーザー希望）。
        // 見つけたアカウントの名前も探す名前に入れるので、X のユーザー名などで見つかったものから、もう一方のサイトも探せる
        var known = c with { Accounts = [.. c.Accounts, .. found] };
        foreach (var page in CreatorSiteSearch.PagesFor(known))
        {
            if (found.Exists(f => f.Source == page.Source)) continue; // 先の名前で見つかった
            var matched = CreatorSiteSearch.Match(page.Source, await downloads.ReadSearchResultLinksAsync(page.Url, CancellationToken.None), page.Term);
            found.AddRange(matched);
            downloads.Log($"作者「{c.Name}」を {CreatorAccounts.SiteName(page.Source)} で「{page.Term}」と探した → {(matched.Count == 0 ? "なし" : string.Join("・", matched.Select(m => m.Url)))}");
        }
        var added = store.AddFoundCreatorAccounts(c.Id, found);
        if (added.Count > 0)
        {
            downloads.Log($"作者「{c.Name}」に {string.Join("・", added.Select(a => a.Url))} を足した");
        }
        if (elsewhere.Count > 0)
            downloads.Log($"作者「{c.Name}」のプロフィールの {string.Join("・", elsewhere.Select(t => t.Account.Url))} は、ほかの作者に登録してある");
        return (new(c, added, elsewhere), paw != null);
    }

    /// <summary>
    /// 見つけてあるアイコン（なければアカウントのページを順に見て探したもの）を保存して出す。
    /// 取れなかったときは、いまのアイコンをそのまま残す。
    /// </summary>
    async Task<ImageSource?> FetchAvatarAsync(CreatorSummary c, string? avatarUrl, string? avatarPage, HashSet<string> inspected)
    {
        ImageSource? image = null;
        if (avatarUrl != null) image = await SaveAsync(c.Id, avatarUrl, avatarPage!);
        foreach (var account in c.Accounts)
        {
            if (image != null) break;
            if (inspected.Contains(account.Url)) continue;
            // hitomi.la・nhentai の作者のページにはアイコンがなく、広告が強いので開かない（2026-11-13 アーティストの設定中に広告のタブが出た）
            if (account.Source is Sources.Hitomi or Sources.Nhentai) continue;
            var info = await downloads.InspectCreatorPageAsync(account.Url, wantAvatar: true, wantLinks: false, CancellationToken.None);
            if (info.Avatar is { } url) image = await SaveAsync(c.Id, url, account.Url);
        }
        store.MarkCreatorAvatarChecked(c.Id);
        if (image != null)
        {
            cache[c.Id] = image;
            if (faces.TryGetValue(c.Id, out var list))
                foreach (var w in list) if (w.TryGetTarget(out var f)) f.Avatar = image;
        }
        return image;
    }

    /// <summary>
    /// 短縮 URL（t.co・x.gd・bit.ly など）を元の URL に戻す。t.co の先がさらに短縮 URL のこともあるので、5 回までたどる。
    /// 短縮 URL でなければそのまま。戻せなければ null。
    /// </summary>
    static async Task<string?> ExpandAsync(string url)
    {
        for (var hop = 0; hop < 5 && CreatorLinks.IsShortened(url); hop++)
        {
            try
            {
                using var response = await shortener.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                if (response.Headers.Location is not { } location) return null;
                url = (location.IsAbsoluteUri ? location : new Uri(new Uri(url), location)).AbsoluteUri;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or UriFormatException)
            {
                return null;
            }
        }
        return CreatorLinks.IsShortened(url) ? null : url;
    }

    /// <summary>画像を取得して、読める画像なら保存する。</summary>
    async Task<ImageSource?> SaveAsync(long id, string url, string referer)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (Uri.TryCreate(referer, UriKind.Absolute, out var r)) request.Headers.Referrer = r;
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1)); // 中身が届かなくなったものもやめる
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (bytes.Length == 0 || bytes.Length > MaxBytes) return null;
            Directory.CreateDirectory(folder);
            var path = PathFor(id);
            var tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes);
            if (Decode(tmp, 96) is not { } image) { File.Delete(tmp); downloads.Log($"作者のアイコン {url} は読めない形式"); return null; }
            File.Move(tmp, path, overwrite: true);
            return image;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            downloads.Log($"作者のアイコン {url} 取得失敗：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    /// <summary>ファイルをロックせずに読み込む。読めない形式なら null。</summary>
    public static ImageSource? Decode(string path, int width)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // 同じ場所に取り直したら、新しいほうを出す
            image.DecodePixelWidth = width;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// アカウントのサイトのアイコン（作者の画面のアカウント欄に出す）。保存してあるもの（サイドバーのサイトと共通）を使い、
/// なければ favicon を 1 回だけ取りに行って保存する（取れなかったサイトは、次に起動するまで取りに行かない）。
/// </summary>
public sealed class SiteIconLoader(SiteIcons icons)
{
    readonly Dictionary<string, ImageSource?> cache = [];
    readonly Dictionary<string, List<Action<ImageSource?>>> waiting = [];

    public void Load(AccountRef account, Action<ImageSource?> set)
    {
        var key = CreatorAccounts.IconKey(account);
        if (cache.TryGetValue(key, out var known)) { set(known); return; }
        if (waiting.TryGetValue(key, out var list)) { list.Add(set); return; }
        if (icons.Load(key) is { } image) { cache[key] = image; set(image); return; }
        if (CreatorAccounts.IconUrl(account) is not { } url) { cache[key] = null; return; }
        waiting[key] = [set];
        _ = DownloadAsync(key, url);
    }

    async Task DownloadAsync(string key, string url)
    {
        var image = await icons.DownloadAsync(key, url);
        cache[key] = image;
        if (waiting.Remove(key, out var list))
            foreach (var set in list) set(image);
    }
}
