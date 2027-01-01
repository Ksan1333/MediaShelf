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

/// <summary>pixiv の作品の保存（画像・うごイラ）。</summary>
public sealed partial class DownloadService
{
    /// <summary>pixiv は短い間隔で続けると制限されることがあるので、少し長めに空ける。</summary>
    static readonly TimeSpan IntervalBetweenPixiv = TimeSpan.FromSeconds(4);

    /// <summary>
    /// pixiv の /ajax/… を読むための見えないブラウザを開く（pixiv の軽いページを開いておき、その中から cookie 付きで読む）。
    /// サイトの画面とログイン状態を共有するので、ログインが必要な作品も読める。使い終わったら Close する。
    /// </summary>
    Task<CoreWebView2Controller> OpenPixivAsync(CancellationToken ct) => OpenQuietAsync(Pixiv.BlankPage, Pixiv.Origin, ct);

    /// <summary>pixiv の作者のプロフィールのアイコンとリンク（作者を登録したときに、ほかのサイトのアカウントを探す）。読めなければ空。</summary>
    public async Task<CreatorPageInfo> ReadPixivProfileAsync(string userId, CancellationToken ct)
    {
        if (environment is null) return new(null, []);
        CoreWebView2Controller? controller = null;
        try
        {
            controller = await OpenPixivAsync(ct);
            var (avatar, links) = Pixiv.ParseUser(await PixivGetAsync(controller.CoreWebView2, Pixiv.UserApi(userId), ct));
            Log($"作者のページ pixiv users/{userId} → アイコン {(avatar is null ? "なし" : "あり")}・リンク {links.Count}件");
            return new(CreatorAvatar.Normalize(avatar), links);
        }
        catch (Exception ex) when (ex is HttpRequestException or PixivException or FormatException or JsonException or InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException)
        {
            Log($"作者のページ pixiv users/{userId} 失敗：{ex.GetType().Name} {ex.Message}");
            return new(null, []);
        }
        finally { controller?.Close(); }
    }

    /// <summary>サイトの中から API を読むために、軽いページを見えないブラウザで開く。使い終わったら Close する。</summary>
    async Task<CoreWebView2Controller> OpenQuietAsync(string page, string origin, CancellationToken ct)
    {
        var controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
        try
        {
            controller.IsVisible = true;
            controller.Bounds = new System.Drawing.Rectangle(0, 0, 1, 1);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            try { await NavigateAsync(core, page, ct); }
            // ページがエラー（404 など）でも、そのサイトのページの中にいれば API は読める
            catch (InvalidOperationException) when (core.Source.StartsWith(origin + "/", StringComparison.OrdinalIgnoreCase)) { }
            return controller;
        }
        catch
        {
            controller.Close();
            throw;
        }
    }

    /// <summary>
    /// pixiv の /ajax/… を、見えないブラウザの中から読む。サイトのエラーは JSON（error: true）で返るので、そのまま返して読む側で扱う。
    /// アクセスが多すぎると言われたら 429 の HttpRequestException にする。
    /// </summary>
    static async Task<string> PixivGetAsync(CoreWebView2 core, string path, CancellationToken ct)
    {
        string? value;
        try { value = await EvaluateAsync(core, Pixiv.FetchScript(path), ct); }
        catch (TimeoutException) { throw new HttpRequestException("pixiv の応答がありませんでした。"); }
        if (value is null) throw new HttpRequestException("pixiv から読めませんでした。");
        using var res = JsonDocument.Parse(value);
        var status = res.RootElement.GetProperty("status").GetInt32();
        var text = res.RootElement.GetProperty("text").GetString() ?? "";
        if (status == 429)
            throw new HttpRequestException("pixiv から一時的に制限されています（アクセスが多すぎます）。", null, System.Net.HttpStatusCode.TooManyRequests);
        if (status == 0) throw new HttpRequestException("pixiv に接続できませんでした（" + text + "）");
        if (status == 404) throw Pixiv.NotFound(text);
        if (text.TrimStart().StartsWith('{')) return text;
        throw new HttpRequestException(status switch
        {
            403 => "pixiv に拒否されました（403）。pixiv タブでページを開き、確認の画面が出ていれば済ませてから再試行してください。",
            404 => "見つかりませんでした（削除された可能性があります）。",
            >= 500 => $"pixiv 側のエラーです（{status}）。しばらく待ってから再試行してください。",
            _ => $"pixiv から読めませんでした（{status}）。",
        }, null, (System.Net.HttpStatusCode)status);
    }

    /// <summary>ページの中で、文字列の Promise を返すスクリプトを動かして、その文字列を読む。読めなければ null。</summary>
    static async Task<string?> EvaluateAsync(CoreWebView2 core, string script, CancellationToken ct)
    {
        var args = JsonSerializer.Serialize(new { expression = script, awaitPromise = true, returnByValue = true });
        using var doc = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args).WaitAsync(PageTimeout, ct));
        return doc.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>
    /// pixiv の作品を保存する。作品の情報と全ページの原寸画像の URL を /ajax/… から読み、画像は Referer を付けて1枚ずつ取る。
    /// 保存先は「保存先\作者名\yyyymmdd-タイトル_p番号.拡張子」。うごイラはコマ画像から作った GIF。
    /// 同じ名前のファイルがあれば「yyyymmdd-タイトル (2)_p0.jpg」のように番号を付ける。
    /// </summary>
    async Task RunPixivAsync(DownloadJob job)
    {
        var ct = job.Cancellation.Token;
        string? partial = null;
        CoreWebView2Controller? controller = null;
        var loggedIn = false;
        try
        {
            var baseFolder = CreatorFolders.TmpRoot(store, Sources.Pixiv)
                ?? throw new InvalidOperationException("保存先が未設定です。サイトの画面の「保存先を選ぶ」か「設定」で指定してください。");
            job.Detail = "作品の情報を読み込んでいます…";
            loggedIn = Pixiv.IsLoggedIn(await GetCookiesAsync(Pixiv.Origin));
            controller = await OpenPixivAsync(ct);
            var core = controller.CoreWebView2;
            var illust = Pixiv.ParseIllust(await PixivGetAsync(core, Pixiv.IllustApi(job.Id), ct), job.Id);
            job.Title = illust.Title;
            if (job.Thumbnail is null && illust.ThumbnailUrl != null) _ = LoadThumbnailAsync(job, illust.ThumbnailUrl);
            // 投稿者を記録する（作者に登録すると「作者」の画面でつながる）
            store.RecordItemAccounts(Sources.Pixiv, [(job.Id, illust.UserId, (string?)illust.Title, (string?)job.Url, illust.ThumbnailUrl)]);
            RememberInfo(job, PageInfo.Of(illust));
            if (StopIfOftenDeleted(job, pageRead: true)) return;
            // うごイラは GIF にするので ffmpeg が要る（読みに行く前に確かめる）
            var ffmpeg = store.GetSetting(SettingKeys.FfmpegPath) is { } fp && File.Exists(fp) ? fp : null;
            if (illust.Type == 2 && ffmpeg is null)
                throw new InvalidOperationException("うごイラを GIF にするには ffmpeg が必要です。設定の「集める」の「yt-dlp と ffmpeg を自動で入手」で入手してから再試行してください。");
            PixivUgoira? ugoira = null;
            List<string> urls;
            if (illust.Type == 2)
            {
                ugoira = Pixiv.ParseUgoira(await PixivGetAsync(core, Pixiv.UgoiraApi(job.Id), ct));
                urls = ugoira is null ? [] : [ugoira.ZipUrl];
            }
            else urls = Pixiv.ParsePages(await PixivGetAsync(core, Pixiv.PagesApi(job.Id), ct));
            controller.Close();
            controller = null;
            if (urls.Count == 0)
                throw new PixivException(loggedIn ? "この作品の画像を読めませんでした（見る権限がない可能性があります）。"
                    : "ログインが必要な作品です。pixiv タブでログインしてから再試行してください。", unavailable: false);

            // 登録した作者なら「保存先\作者名」、ほかは「保存先\@tmp\pixiv の作者名」
            var folder = CreatorFolders.FolderOf(store, Sources.Pixiv, job.Id, illust.UserName) ?? Path.Combine(baseFolder, Pixiv.CreatorFolder(illust));
            await CreateFolderAsync(folder);
            job.State = DownloadState.Downloading;
            Raise(job.Source, job.Id);

            var pages = urls; // 名前を選ぶのは裏で行うので、あとで入れ替える urls を直接渡さない
            var fileBase = await PickBaseAsync(job, folder, Pixiv.BaseName(illust, job.Id), b => ugoira != null
                ? [Pixiv.FileName(illust, b, 0, 1, ugoira.ZipUrl)] : pages.Select((u, i) => Pixiv.FileName(illust, b, i, pages.Count, u)));
            int existed = 0;
            string? first = null;
            if (ugoira != null)
            {
                var target = Path.Combine(folder, Pixiv.FileName(illust, fileBase, 0, 1, ugoira.ZipUrl));
                first = target;
                if (await FileExistsAsync(target)) existed = 1;
                else
                {
                    var part = target + ".part";
                    partial = part;
                    await SaveUgoiraGifAsync(job, ugoira, ffmpeg!, part, ct);
                    await MoveFileAsync(part, target);
                    partial = null;
                }
                urls = [];
            }
            for (var i = 0; i < urls.Count; i++)
            {
                var target = Path.Combine(folder, Pixiv.FileName(illust, fileBase, i, urls.Count, urls[i]));
                first ??= target;
                if (await FileExistsAsync(target)) { existed++; continue; }
                job.Detail = urls.Count > 1 ? $"{i + 1}/{urls.Count}：{Path.GetFileName(target)}" : null;
                job.Progress = i * 100.0 / urls.Count;
                RaiseProgress(job);
                var part = target + ".part";
                partial = part;
                await DownloadFileAsync(job, urls[i], Pixiv.Referer, part, i, urls.Count, ct);
                await MoveFileAsync(part, target);
                partial = null;
            }

            var notes = new List<string>();
            if (ugoira != null) notes.Add($"うごイラ（{ugoira.Frames.Count}コマの GIF）");
            else if (urls.Count > 1) notes.Add($"{urls.Count}枚");
            if (existed > 0) notes.Add($"前回保存した{existed}件は飛ばしました");
            job.Path = first;
            job.Progress = 100;
            job.Detail = notes.Count > 0 ? string.Join("・", notes) : null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Completed;
            store.RecordSaved(Sources.Pixiv, job.Id, job.Url, job.Title, first);
            store.RemoveUnavailable(Sources.Pixiv, job.Id);
            job.LogId = store.AddDownloadLog(Sources.Pixiv, job.Id, job.Title, job.Url, first);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            job.State = DownloadState.Canceled;
        }
        catch (IOException ex) when (IsOutOfSpace(job, ex))
        {
            await StopIfOutOfSpaceAsync(job, diskFull: true); // 容量不足：待機中に戻してこのサイトを一時停止する
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            // 制限されている間は、続けても失敗するだけなので pixiv の保存を一時停止する（時間をおいて自動で再開）
            PauseSite(job, "pixiv から一時的に制限されたため一時停止しました", BusyWait);
        }
        catch (PixivException ex) when (ex.Unavailable && !loggedIn)
        {
            // ログインしていないと、R-18 などの作品も「見つからない」と言われることがある
            Fail(job, ex.Message + "（ログインが必要な作品かもしれません。pixiv タブでログインしてから再試行してください）");
        }
        catch (PixivException ex) when (ex.Unavailable)
        {
            // 削除済みなど、何度やっても取れないもの：完了扱いにして別に管理する
            store.RecordUnavailable(Sources.Pixiv, job.Id, job.Title, job.Url, job.Folder, ex.Message);
            job.Error = ex.Message;
            job.Detail = null;
            job.CompletedAt = DateTimeOffset.Now;
            job.State = DownloadState.Unavailable;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException
                                   or JsonException or FormatException or TaskCanceledException or TimeoutException or PixivException
                                   or System.Runtime.InteropServices.COMException)
        {
            Fail(job, ex is TaskCanceledException or TimeoutException ? "時間内に応答がありませんでした。" : ex.Message, ex);
        }
        finally
        {
            controller?.Close();
            await DeletePartialAsync(partial);
        }
    }

    /// <summary>
    /// うごイラを GIF にして output に書く。コマ画像の zip をデータフォルダの tmp に取って展開し、
    /// ffmpeg でコマ全体から色（パレット）を作ってから、コマごとの表示時間どおりに GIF にする。作業用のファイルは最後に消す。
    /// </summary>
    async Task SaveUgoiraGifAsync(DownloadJob job, PixivUgoira ugoira, string ffmpeg, string output, CancellationToken ct)
    {
        var work = Path.Combine(dataFolder, "tmp", "ugoira-" + job.Id);
        try
        {
            await DiskAsync(() =>
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
                Directory.CreateDirectory(work);
            });
            var zip = Path.Combine(work, "frames.zip");
            job.Detail = $"コマ画像を取得しています（{ugoira.Frames.Count}コマ）…";
            await DownloadFileAsync(job, ugoira.ZipUrl, Pixiv.Referer, zip, 0, 1, ct);
            var frames = Path.Combine(work, "frames");
            var missing = await DiskAsync(() =>
            {
                System.IO.Compression.ZipFile.ExtractToDirectory(zip, frames);
                return ugoira.Frames.FirstOrDefault(f => !File.Exists(Path.Combine(frames, f.File)));
            });
            ct.ThrowIfCancellationRequested();
            if (missing != null) throw new InvalidOperationException($"うごイラのコマ画像（{missing.File}）が zip の中にありませんでした。");
            var list = Path.Combine(frames, "frames.ffconcat");
            await File.WriteAllTextAsync(list, Pixiv.ConcatList(ugoira.Frames), ct);

            job.Detail = $"GIF に変換しています（{ugoira.Frames.Count}コマ）…";
            job.Progress = -1; // 変換中は進み具合が分からないので流れる表示にする
            RaiseProgress(job);
            var palette = Path.Combine(work, "palette.png");
            await RunFfmpegAsync(job, ffmpeg, Pixiv.PaletteArguments(list, palette), ct);
            await RunFfmpegAsync(job, ffmpeg, Pixiv.GifArguments(list, palette, output), ct);
            if (!await DiskAsync(() => File.Exists(output) && new FileInfo(output).Length > 0)) throw new InvalidOperationException("GIF を作れませんでした。");
        }
        catch (InvalidDataException)
        {
            throw new InvalidOperationException("うごイラのコマ画像の zip を開けませんでした。再試行してください。");
        }
        finally
        {
            await DiskAsync(() =>
            {
                try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            });
        }
    }

    /// <summary>ffmpeg を窓を出さずに動かす。キャンセルやアプリの終了で止める。失敗したらエラーの最後の行で例外にする。</summary>
    async Task RunFfmpegAsync(DownloadJob job, string ffmpeg, IEnumerable<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg を起動できませんでした。");
        lock (processes) processes.Add(process);
        job.CancelDownload = () => { try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { } };
        try
        {
            if (ct.IsCancellationRequested) job.CancelDownload();
            var error = (await process.StandardError.ReadToEndAsync(CancellationToken.None)).Trim();
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                var last = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
                if (last != null && DiskSpace.IsDiskFullMessage(last)) throw new IOException(last);
                throw new InvalidOperationException("GIF への変換に失敗しました（ffmpeg：" + (last ?? $"終了コード {process.ExitCode}") + "）");
            }
        }
        finally
        {
            job.CancelDownload = null;
            lock (processes) processes.Remove(process);
        }
    }

    /// <summary>
    /// pixiv の作者の作品（イラスト・マンガ）を集める。作品IDの一覧を /ajax/user/…/profile/all から一度に読み、
    /// タイトルとサムネイルを作品一覧のページと同じ数ずつ読む（読めなくても作品は集める）。
    /// </summary>
    async Task<Collected> CollectPixivAsync(string userId, Action<int, int> progress, CancellationToken ct)
    {
        Log($"一括 開始 pixiv users/{userId}");
        if (environment is null) throw new InvalidOperationException("ブラウザの準備ができていません。");
        var controller = await OpenPixivAsync(ct);
        try
        {
            var core = controller.CoreWebView2;
            var ids = Pixiv.ParseProfileAll(await PixivGetAsync(core, Pixiv.ProfileAllApi(userId), ct));
            if (ids.Count > BulkCollect.MaxItems) ids = ids.Take(BulkCollect.MaxItems).ToList();
            var items = new List<CollectedItem>();
            var batch = 0;
            foreach (var chunk in ids.Chunk(Pixiv.BatchSize))
            {
                batch++;
                if (batch > 1) await Task.Delay(1000, ct);
                Dictionary<string, PixivWork> works;
                try { works = Pixiv.ParseWorks(await PixivGetAsync(core, Pixiv.WorksApi(userId, chunk), ct)); }
                catch (Exception ex) when (ex is PixivException or FormatException or JsonException
                                           || ex is HttpRequestException { StatusCode: not System.Net.HttpStatusCode.TooManyRequests })
                {
                    Log($"一括 pixiv タイトルを読めない：{ex.Message}");
                    works = [];
                }
                foreach (var id in chunk)
                {
                    var w = works.GetValueOrDefault(id);
                    items.Add(new(id, Pixiv.ArtworkUrl(id), w?.Title is { Length: > 0 } t ? t : null, w?.ThumbnailUrl));
                }
                progress(batch, items.Count);
            }
            Log($"一括 pixiv users/{userId} 計{items.Count}件");
            return new(items);
        }
        finally
        {
            controller.Close();
        }
    }
}
