using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// nhentai の作品の保存（2027-01-01 ユーザー希望）。作品の記録を API から読み、ページの絵を 1 枚ずつ集めて、hitomi.la と同じように 1 作品を 1 つの zip（設定で PDF）にする。
/// 集めた絵はデータの置き場所の tmp に置くので、途中で切れても、やり直しは続きから（取り消したら消す。使わないまま 7 日たったものも消す）。
/// </summary>
public sealed partial class DownloadService
{
    /// <summary>絵を 1 枚取るたびに空ける時間。</summary>
    internal TimeSpan NhentaiPageGap { get; set; } = TimeSpan.FromMilliseconds(150);

    internal TimeSpan NhentaiListGap { get; set; } = Nhentai.ListGap;

    /// <summary>API の答えを読む（テストで差し替える。null なら、見えないブラウザで開いた nhentai のページの中から読む）。</summary>
    internal Func<string, CancellationToken, Task<string>>? NhentaiApi { get; set; }

    /// <summary>絵を 1 枚取って path に書く（テストで差し替える）。</summary>
    internal Func<string, string, CancellationToken, Task>? NhentaiImageGetter { get; set; }

    (IReadOnlyList<string> Images, IReadOnlyList<string> Thumbs)? nhentaiServers;

    /// <summary>nhentai の API を読む間だけ開いておくページ。</summary>
    async Task<T> WithNhentaiAsync<T>(Func<Func<string, Task<string>>, Task<T>> body, CancellationToken ct)
    {
        if (NhentaiApi is { } api) return await body(path => api(path, ct));
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        var controller = await OpenQuietAsync(Nhentai.BlankPage, Nhentai.Origin, ct);
        try { return await body(path => NhentaiGetAsync(controller.CoreWebView2, path, ct)); }
        finally { controller.Close(); }
    }

    internal static async Task<string> NhentaiGetAsync(CoreWebView2 core, string path, CancellationToken ct)
    {
        string? value;
        try { value = await EvaluateAsync(core, Pixiv.FetchScript(path), ct); }
        catch (TimeoutException) { throw new HttpRequestException("nhentai の応答がありませんでした。"); }
        if (value is null) throw new HttpRequestException("nhentai から読めませんでした。");
        using var res = JsonDocument.Parse(value);
        var status = res.RootElement.GetProperty("status").GetInt32();
        var text = res.RootElement.GetProperty("text").GetString() ?? "";
        if (status == 200 && text.TrimStart() is ['{' or '[', ..]) return text;
        throw new HttpRequestException(status switch
        {
            0 => "nhentai に接続できませんでした（" + text + "）",
            404 => "見つかりませんでした（削除された可能性があります）。",
            429 => "nhentai が混み合っています（アクセスが多すぎます）。",
            >= 500 => $"nhentai 側のエラーです（{status}）。しばらく待ってから再試行してください。",
            // 200 で中身が JSON でないのも、確認の画面
            _ => $"nhentai に確認を求められました（{status}）。サイトの nhentai を開き、確認の画面が出ていれば済ませてから再試行してください。",
        }, null, status == 0 ? null : (HttpStatusCode)(status == 200 ? 403 : status));
    }

    /// <summary>絵のサーバー（起動してから 1 度だけ読む。読めなければ、いつものサーバー）。</summary>
    async Task<(IReadOnlyList<string> Images, IReadOnlyList<string> Thumbs)> NhentaiServersAsync(Func<string, Task<string>> read)
    {
        if (nhentaiServers is { } known) return known;
        try
        {
            var found = Nhentai.ParseServers(await read(Nhentai.ConfigApi));
            if (found.Images.Count > 0)
                return (nhentaiServers = found.Thumbs.Count > 0 ? found : (found.Images, Nhentai.UsualServers.Thumbs)).Value;
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests })
        {
            Log($"nhentai の絵のサーバーを読めない：{ex.GetType().Name} {ex.Message}");
        }
        return Nhentai.UsualServers;
    }

    async Task RunNhentaiAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        var work = Path.Combine(dataFolder, "tmp", "nhentai-" + job.Id);
        string? staged = null;
        var keepsPages = false;
        try
        {
            if (FileNames.ResolveFolder(store, job.Source) is null && !AsksPath(job))
                throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            job.Detail = "作品の情報を読み込んでいます…";
            var (gallery, servers) = await WithNhentaiAsync(async read => (Nhentai.ParseGallery(await read(Nhentai.GalleryApi(job.Id)), job.Id), await NhentaiServersAsync(read)), ct);
            job.Title = gallery.Title;
            if (job.Thumbnail is null && gallery.Cover is { } cover) _ = LoadThumbnailAsync(job, $"{servers.Thumbs[0]}/{cover}");
            // 作家とサークルを記録する（作者に登録すると「作者別」でつながる）
            RememberInfo(job, PageInfo.Of(gallery));
            var bulk = store.BulkAuthorOf(job.Source, job.Id);
            var (accounts, author) = CreatorFolders.PickAuthor(job.Source, gallery.Authors, bulk);
            var learned = LearnNames(gallery);
            author = CreatorFolders.LocalName(store, job.Source, accounts, author, bulk);
            if (accounts.Count > 0)
                store.RecordItemAccounts(job.Source, accounts.Select(a => (job.Id, a.AccountId, (string?)job.Title, (string?)job.Url, (string?)null)));
            if (StopIfOftenDeleted(job, pageRead: true)) return;

            if (await ChooseTargetAsync(job, ".zip", null, author) is not { } target) throw new OperationCanceledException();
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);
            await DiskAsync(() => OpenWorkFolder(work));
            var count = gallery.Images.Count;
            for (var i = 0; i < count; i++)
            {
                var file = Path.Combine(work, Nhentai.PageName(i, count, gallery.Images[i]));
                if (await FileExistsAsync(file)) continue;
                job.Detail = $"{i + 1}/{count} ページ";
                job.Progress = i * 100.0 / count;
                RaiseProgress(job);
                await GetNhentaiPageAsync(job, servers.Images, gallery.Images[i], file, i, count, ct);
                await Task.Delay(NhentaiPageGap, ct);
            }

            // 絵がそろってから、できあがりの名前とは別の名前の zip を作り、終わったら名前を変える
            staged = await ArrivingAsync(job, target);
            if (staged == target) staged = PostPdf.Staged(target, job.Id);
            var zip = staged;
            await DiskAsync(() => ZipPages(work, zip));
            string saved;
            if (BecomesPdf(job, target)) saved = await FinishZipAsync(job, zip, target);
            else
            {
                saved = await DiskAsync(() => FileNames.Unique(target));
                await MoveFileAsync(zip, saved);
                job.Detail = null;
            }
            staged = null;
            Complete(job, saved, job.Detail ?? $"{count}ページ");
            if (learned) AuthorNamed?.Invoke(); // 前に英字の名前のフォルダーへ保存した作品も、同じフォルダーにする
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
            keepsPages = job.PauseRequested; // 一時停止は、再開したら続きから
        }
        catch (OperationCanceledException)
        {
            job.State = DownloadState.Canceled; // 保存先を選ぶ窓でやめた
        }
        catch (IOException ex) when (IsOutOfSpace(job, ex))
        {
            await StopIfOutOfSpaceAsync(job, diskFull: true);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            keepsPages = true;
            PauseSite(job, "nhentai から一時的に制限されたため一時停止しました", BusyWait);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // 確認の画面は、利用者がサイトの画面で済ませるまで通らないので、続けて頼まない
            keepsPages = true;
            Fail(job, ex.Message, retry: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException
                                   or JsonException or FormatException or TaskCanceledException or TimeoutException or System.Runtime.InteropServices.COMException)
        {
            Fail(job, ex is TaskCanceledException or TimeoutException ? "時間内に応答がありませんでした。" : ex.Message, ex);
            keepsPages = true;
        }
        finally
        {
            await DeletePartialAsync(staged);
            if (!keepsPages) await DiskAsync(() => DeleteWorkFolder(work));
        }
    }

    /// <summary>集めた絵を置くフォルダーを作る。ほかの作品の、7 日使っていないものは片付ける。</summary>
    static void OpenWorkFolder(string work)
    {
        var tmp = Directory.CreateDirectory(Path.GetDirectoryName(work)!);
        foreach (var old in tmp.EnumerateDirectories("nhentai-*").Where(d => d.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-7) && d.FullName != work).ToList())
            DeleteWorkFolder(old.FullName);
        Directory.CreateDirectory(work);
    }

    static void DeleteWorkFolder(string work)
    {
        try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>ページの絵を 1 枚取る。1 つのサーバーで取れなければ、次のサーバーで。</summary>
    async Task GetNhentaiPageAsync(DownloadJob job, IReadOnlyList<string> servers, string path, string file, int index, int count, CancellationToken ct)
    {
        var part = file + ".part";
        for (var attempt = 0; ; attempt++)
        {
            var url = $"{servers[(int)((long.Parse(job.Id) + attempt) % servers.Count)]}/{path}";
            try
            {
                if (NhentaiImageGetter is { } getter) await getter(url, part, ct);
                else await DownloadFileAsync(job, url, Nhentai.Origin + "/", part, index, count, ct);
                break;
            }
            catch (HttpRequestException ex) when (ex.StatusCode != HttpStatusCode.TooManyRequests && attempt < Math.Min(2, servers.Count - 1))
            {
                Log($"nhentai {job.Id} の {index + 1} ページ目を取れない（{Short(url)}）：{ex.Message}");
            }
        }
        await MoveFileAsync(part, file);
    }

    /// <summary>集めた絵を、名前の順に zip へ入れる（絵はもう縮めてあるので、そのまま入れる）。</summary>
    static void ZipPages(string folder, string zip)
    {
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => !f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
            archive.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.NoCompression);
    }

    /// <summary>作家・サークルの作品を、API の一覧からまとめて読む。language の作品だけにする（null ならすべて）。</summary>
    async Task<Collected> CollectNhentaiAsync(string account, string? language, Action<int, int> progress, CancellationToken ct)
    {
        Log($"一括 開始 nhentai {account}");
        return await WithNhentaiAsync(async read =>
        {
            if (Nhentai.ParseTag(await read(Nhentai.TagApi(account))) is not { } tag)
                throw new FormatException("nhentai の作者を読めませんでした（サイトの作りが変わった可能性があります）。");
            var thumbs = (await NhentaiServersAsync(read)).Thumbs[0];
            var (found, others, pages) = (new Dictionary<string, CollectedItem>(), 0, 1);
            for (var page = 1; page <= Math.Min(pages, BulkCollect.MaxPages) && found.Count < BulkCollect.MaxItems; page++)
            {
                await Task.Delay(NhentaiListGap, ct);
                var list = Nhentai.ParseWorks(await read(Nhentai.WorksApi(tag, page)), language);
                pages = list.Pages;
                others += list.OtherLanguages;
                foreach (var w in list.Works.Take(BulkCollect.MaxItems - found.Count))
                    found.TryAdd(w.Id, new(w.Id, Nhentai.GalleryUrl(w.Id), w.Title, w.Thumb is { } path ? $"{thumbs}/{path}" : null, Pages: w.Pages));
                progress(page, found.Count);
            }
            Log($"一括 nhentai {account} 計{found.Count}件（ほかの言語 {others}件）");
            return new Collected([.. found.Values], others > 0 ? $"ほかの言語の {others:N0} 件は入れていません。言語は、一覧の上の「言語」で選べます" : null);
        }, ct);
    }

    /// <summary>nhentai の作者の日本語の名前が、新しく分かったとき。</summary>
    internal event Action? AuthorNamed;

    bool LearnNames(NhentaiGallery gallery) => gallery.LocalNames.Count(n => store.RememberLocalName(n.AccountId, n.Name)) > 0;

    /// <summary>
    /// 保存した作品の記録を読み直して、作者の日本語の名前を覚える。作者が同じ作品は 1 つだけ読む。つながらなければ、そこでやめる（残りは次に開いたとき）。
    /// </summary>
    internal async Task LearnNhentaiNamesAsync(IReadOnlyList<(string Id, IReadOnlyList<AccountRef> Accounts)> works, CancellationToken ct = default)
    {
        bool IsKnown((string Id, IReadOnlyList<AccountRef> Accounts) w) => CreatorFolders.LocalName(store, Sources.Nhentai, w.Accounts, null, store.BulkAuthorOf(Sources.Nhentai, w.Id)) is not null;
        var left = works.Where(w => !IsKnown(w) && store.GetSetting(NameAskedKey + w.Id) is null).ToList();
        if (left.Count == 0 || environment is null && NhentaiApi is null) return;
        try
        {
            await WithNhentaiAsync(async read =>
            {
                foreach (var work in left)
                {
                    if (IsKnown(work)) continue; // ほかの作品で分かった
                    await Task.Delay(NhentaiNameGap, ct);
                    try { LearnNames(Nhentai.ParseGallery(await read(Nhentai.GalleryApi(work.Id)), work.Id)); }
                    catch (Exception ex) when (ex is FormatException or JsonException or HttpRequestException { StatusCode: HttpStatusCode.NotFound }) { } // 消えた作品
                    store.SetSetting(NameAskedKey + work.Id, "1"); // 題名に名前のない作品を、開くたびに読まない
                }
                return true;
            }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TimeoutException or OperationCanceledException or System.Runtime.InteropServices.COMException)
        {
            Log($"nhentai の作者の名前を読めない：{ex.GetType().Name} {ex.Message}");
        }
    }

    const string NameAskedKey = "nhentai_name_asked_";

    internal TimeSpan NhentaiNameGap { get; set; } = Nhentai.Gap;

    /// <summary>作品のページ数を、1 つのブラウザで続けて読む（もう持っているものと比べるため）。読めなかったものは入れない。</summary>
    internal async Task<IReadOnlyDictionary<string, int>> ReadNhentaiPagesAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ids.Count == 0 || environment is null && NhentaiApi is null) return found;
        try
        {
            await WithNhentaiAsync(async read =>
            {
                foreach (var id in ids)
                    found[id] = Nhentai.ParseGallery(await read(Nhentai.GalleryApi(id)), id).Images.Count;
                return true;
            }, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or FormatException or JsonException or TimeoutException or System.Runtime.InteropServices.COMException)
        {
            Log($"nhentai のページ数を読めない：{ex.GetType().Name} {ex.Message}");
        }
        return found;
    }
}
