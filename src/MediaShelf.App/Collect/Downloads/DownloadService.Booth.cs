using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// BOOTH で買った商品の保存（ADR 0027）。ライブラリのページで読んだ商品（<see cref="Store.FindBooth"/>）だけを、アプリの中のブラウザーでログインした cookie で取る。
/// ファイルは 1 つずつ、間を 5 秒あける。途中で止めても、落とし終えたファイルの次から続ける。
/// </summary>
public sealed partial class DownloadService
{
    /// <summary>ページとファイルの間に空ける時間（テストで短くする）。</summary>
    internal TimeSpan BoothGap { get; set; } = Booth.Gap;

    /// <summary>ファイルを 1 つ取り、名前を返す（テストで差し替える）。</summary>
    internal Func<string, string, CancellationToken, Task<string>>? BoothFileGetter { get; set; }

    async Task RunBoothAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? partial = null, folder = null;
        try
        {
            var item = store.FindBooth(job.Id)
                ?? throw new InvalidOperationException("BOOTH のライブラリで読んだ商品ではありません。BOOTH の画面でライブラリを開いて、そこから保存してください。");
            job.Title = item.Title;
            if (job.Thumbnail is null && item.Thumb is { } picture) _ = LoadThumbnailAsync(job, picture);
            RecordBoothShops([item]);

            var guess = Booth.GuessKind(item);
            var home = CreatorFolders.BoothFolder(store, guess)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            // 途中まで落としてあれば、その続き
            var done = new Dictionary<string, string>();
            if (store.BoothProgressOf(job.Id) is { } before && await DiskAsync(() => Directory.Exists(before.Folder)))
            {
                folder = before.Folder;
                foreach (var (id, name) in before.Files)
                    if (await DiskAsync(() => Path.Exists(Path.Combine(before.Folder, name)))) done[id] = name;
            }
            folder ??= Path.Combine(home, await PickWorkFolderAsync(job, home, CreatorFolders.BoothWorkName(store, item)));
            await CreateFolderAsync(folder);

            using var client = BoothFileGetter is null ? await CreateCookieClientAsync("https://booth.pm", "https://accounts.booth.pm") : null;
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);
            var asked = false;
            for (var i = 0; i < item.Files.Count; i++)
            {
                var file = item.Files[i];
                if (done.ContainsKey(file.Id)) continue;
                if (asked) await Task.Delay(BoothGap, ct);
                asked = true;
                job.Detail = item.Files.Count > 1 ? $"{i + 1}/{item.Files.Count} をダウンロードしています…" : "ダウンロードしています…";
                RaiseProgress(job);
                var part = partial = Path.Combine(folder, $".{file.Id}.part");
                var url = Booth.FileUrl(file.Id);
                var name = await (BoothFileGetter is { } get ? get(url, part, ct) : DownloadBoothFileAsync(job, client!, url, part, i, item.Files.Count, ct));
                if (FileNames.Sanitize(Path.GetFileName(name)) is not { Length: > 0 } given) given = FileNames.Sanitize(Path.GetFileName(file.Name)) is { Length: > 0 } shown ? shown : file.Id;
                done[file.Id] = await DiskAsync(() =>
                {
                    var target = FileNames.Unique(Path.Combine(folder, given));
                    File.Move(part, target);
                    return Path.GetFileName(target);
                });
                partial = null;
                store.SetBoothProgress(job.Id, new(folder, done));
            }

            // 中身を見て、入れるメディアを決め直す（題名からの見込みと違うことがある）
            var kind = await DiskAsync(() => Booth.KindOf(item.Files.SelectMany(f => NamesIn(Path.Combine(folder, done[f.Id]))).ToList())) ?? guess;
            if (kind != guess && await MoveBoothFolderAsync(job, item, folder, kind) is { } moved)
            {
                folder = moved;
                store.SetBoothProgress(job.Id, new(folder, done));
            }

            // zip は展開して消す。ファイルが 1 つだけなら作品のフォルダーにそのまま、いくつもあれば zip ごとのフォルダーに
            var kept = 0;
            foreach (var file in item.Files.Where(f => done[f.Id].EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            {
                var zip = Path.Combine(folder, done[file.Id]);
                if (!await DiskAsync(() => File.Exists(zip))) continue; // 前に展開したもの
                job.Detail = "展開しています…";
                job.Progress = -1;
                RaiseProgress(job);
                if (await DiskAsync(() => TryExtract(zip, item.Files.Count == 1, ct)) is not { } into) { kept++; continue; }
                done[file.Id] = into;
                store.SetBoothProgress(job.Id, new(folder, done));
            }

            job.Path = folder;
            job.Progress = 100;
            job.Detail = kept > 0 ? $"展開できない zip（{kept} 個）は、そのまま残しました" : null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.Booth, job.Id, job.Url, job.Title, folder);
            store.RemoveUnavailable(Sources.Booth, job.Id);
            store.SetBoothProgress(job.Id, null);
            job.LogId = store.AddDownloadLog(Sources.Booth, job.Id, job.Title, job.Url, folder);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (IOException ex) when (IsOutOfSpace(job, ex))
        {
            await StopIfOutOfSpaceAsync(job, diskFull: true);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            PauseSite(job, BoothBusy, Booth.BusyRest);
        }
        catch (BoothSignedOutException)
        {
            PauseSite(job, "BOOTH のログインが切れています。BOOTH の画面でログインしてから、再開してください");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException or TaskCanceledException or InvalidDataException or COMException)
        {
            Fail(job, ex is TaskCanceledException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            await DeletePartialAsync(partial);
            await RemoveEmptyWorkFolderAsync(job, folder);
        }
    }

    const string BoothBusy = "BOOTH が混み合っているため一時停止しました";

    /// <summary>落とす前の見込みの種類。</summary>
    string BoothKind(string id) => store.FindBooth(id) is { } item ? Booth.GuessKind(item) : Booth.Book;

    /// <summary>商品のショップを、作者のアカウントとして記録する（登録した作者とつながる）。</summary>
    internal void RecordBoothShops(IReadOnlyCollection<BoothItem> items) =>
        store.RecordItemAccounts(Sources.Booth, items.Where(i => i.ShopId is not null).Select(i => (i.Id, i.ShopId!, (string?)i.Title, (string?)Booth.ItemUrl(i.Id), i.Thumb)));

    /// <summary>中身の種類に合うメディアの方へ、作品のフォルダーを移す。同じ所・別のドライブ・移せないときは、そのまま（null）。</summary>
    async Task<string?> MoveBoothFolderAsync(DownloadJob job, BoothItem item, string folder, string kind)
    {
        if (EnsureFolder is { } ensure)
        {
            try { await ensure(Booth.SettingSource(kind)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
        }
        if (CreatorFolders.BoothFolder(store, kind) is not { } home || home.Equals(Path.GetDirectoryName(folder), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetPathRoot(home), Path.GetPathRoot(folder), StringComparison.OrdinalIgnoreCase)) return null;
        var to = Path.Combine(home, await PickWorkFolderAsync(job, home, CreatorFolders.BoothWorkName(store, item)));
        return await DiskAsync(() =>
        {
            try
            {
                Directory.CreateDirectory(home);
                if (Directory.Exists(to)) Directory.Delete(to); // 空のフォルダーだけが、同じ名前で使える
                Directory.Move(folder, to);
                return to;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        });
    }

    /// <summary>中身のファイルの名前（zip・展開したフォルダーなら、その中の）。</summary>
    static IEnumerable<string> NamesIn(string path)
    {
        if (Directory.Exists(path)) return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories);
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return [path];
        try
        {
            using var zip = ZipFile.OpenRead(path);
            return [.. zip.Entries.Select(e => e.FullName)];
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { return []; }
    }

    /// <summary>
    /// zip を展開して消し、中身を置いたフォルダーの名前（作品のフォルダーにそのまま置いたら「.」）を返す。
    /// パスワード付き・壊れたものは、展開しかけたものを片付けて、zip を残す（null）。
    /// </summary>
    /// <param name="here">作品のフォルダーにそのまま置く（そうでなければ、zip の名前のフォルダーに）。</param>
    static string? TryExtract(string zip, bool here, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(zip)!;
        var work = Path.Combine(folder, ".extracting"); // 途中で落ちて残っていれば、作り直す
        try
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            using (var archive = ZipFile.OpenRead(zip))
                if (archive.Entries.Count == 0 || archive.Entries.Any(e => e.IsEncrypted)) return null;
            Directory.CreateDirectory(work);
            ExtractShopZip(zip, work, ct);
            var into = ".";
            if (here)
                foreach (var entry in Directory.EnumerateFileSystemEntries(work).ToList())
                {
                    var to = Path.Combine(folder, Path.GetFileName(entry));
                    if (File.Exists(entry)) File.Move(entry, FileNames.Unique(to));
                    else Directory.Move(entry, UnusedFolder(to));
                }
            else
            {
                var to = UnusedFolder(Path.Combine(folder, Path.GetFileNameWithoutExtension(zip)));
                Directory.Move(work, to);
                into = Path.GetFileName(to);
            }
            File.Delete(zip);
            return into;
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { return null; }
        finally
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }

        static string UnusedFolder(string path)
        {
            var to = path;
            for (var n = 2; Path.Exists(to); n++) to = $"{path} ({n})";
            return to;
        }
    }

    async Task<string> DownloadBoothFileAsync(DownloadJob job, HttpClient client, string url, string path, int index, int files, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        var answered = response.RequestMessage?.RequestUri;
        // ログインが切れていると、ファイルの代わりにログインのページへ移される
        if (response.StatusCode == HttpStatusCode.Unauthorized || answered is not null && (answered.AbsolutePath.Contains("sign_in", StringComparison.OrdinalIgnoreCase)
                || answered.Host.Equals("accounts.booth.pm", StringComparison.OrdinalIgnoreCase) || answered.Host.EndsWith("pixiv.net", StringComparison.OrdinalIgnoreCase)))
            throw new BoothSignedOutException();
        ThrowIfFailed(response);
        if (response.Content.Headers.ContentType?.MediaType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("ファイルの代わりにページが返りました。BOOTH のライブラリで、このファイルをダウンロードできるか確かめてください。");
        var given = response.Content.Headers.ContentDisposition;
        var name = (given?.FileNameStar ?? given?.FileName)?.Trim('"') ?? "";
        var total = response.Content.Headers.ContentLength ?? 0;
        await ReceiveAsync(response, (from, token) =>
        {
            var again = new HttpRequestMessage(HttpMethod.Get, url);
            again.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, null);
            return client.SendAsync(again, HttpCompletionOption.ResponseHeadersRead, token);
        }, path, received => _ = dispatcher.BeginInvoke(() =>
        {
            var part = total > 0 ? Math.Min(1, received / (double)total) : 0;
            job.Progress = Math.Round((index + part) * 100.0 / files, 1);
            RaiseProgress(job);
        }), $"BOOTH {job.Id}", ct);
        return name;
    }

    /// <summary>
    /// 買った商品ともらったギフトの一覧を、ログインしたままの見えないブラウザーで全部のページ読む（ページの間は 5 秒あける）。読んだ商品は覚える。
    /// </summary>
    /// <param name="progress">読んだページ数と、見つけた商品の数。</param>
    internal async Task<IReadOnlyList<BoothItem>> CollectBoothAsync(Action<int, int> progress, CancellationToken ct)
    {
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        // 混み合って休んでいる間は、一覧も読みに行かない
        if (ResumesAt(Sources.Booth) is { } resume && resume > DateTimeOffset.Now) throw new InvalidOperationException(PauseReason(Sources.Booth));
        Log("一括 開始 BOOTH のライブラリ");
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
            PrepareBoothPage?.Invoke(core);

            var found = new Dictionary<string, BoothItem>();
            var read = 0;
            foreach (var list in new[] { Booth.Library, Booth.Gifts })
                for (var number = 1; number <= Booth.MaxPages; number++)
                {
                    if (read > 0) await Task.Delay(BoothGap, ct);
                    await NavigateAsync(core, Booth.PageUrl(list, number), ct);
                    if (!Booth.IsLibrary(core.Source)) throw new BoothSignedOutException();
                    var page = await SettleBoothAsync(core, ct);
                    var added = page.Items.Count(i => found.TryAdd(i.Id, i));
                    store.RecordBooth(page.Items);
                    progress(++read, found.Count);
                    Log($"一括 BOOTH {(list == Booth.Gifts ? "ギフト" : "購入")} {number}ページ目 +{added}件（計{found.Count}件）");
                    if (page.Next is null || page.Items.Count == 0) break;
                }
            RecordBoothShops([.. found.Values]);
            return [.. found.Values];
        }
        catch (PageFailedException ex) when (ex.Busy)
        {
            PauseSite(Sources.Booth, BoothBusy, Booth.BusyRest);
            throw new InvalidOperationException(PauseReason(Sources.Booth) ?? BoothBusy, ex);
        }
        finally
        {
            controller.Close();
        }
    }

    /// <summary>見えないブラウザーに、読む前にすること（テストで、架空のページを返す）。</summary>
    internal Action<CoreWebView2>? PrepareBoothPage { get; set; }

    /// <summary>並んでいる商品の数が落ち着くまで待って読む（商品がなければ 5 秒まで）。</summary>
    static async Task<BoothPage> SettleBoothAsync(CoreWebView2 core, CancellationToken ct)
    {
        BoothPage page = new([], null);
        var last = -1;
        for (var i = 0; i < 10; i++)
        {
            page = Booth.ParsePage(await core.ExecuteScriptAsync(Booth.PageScript)) ?? page;
            var count = page.Items.Sum(p => 1 + p.Files.Count);
            if (count > 0 && count == last) break;
            last = count;
            await Task.Delay(500, ct);
        }
        return page;
    }

    /// <summary>BOOTH のログインが切れている（ログインのページへ移された）。</summary>
    internal sealed class BoothSignedOutException() : InvalidOperationException("BOOTH にログインしていません。BOOTH の画面でログインしてから、もう一度押してください。");
}
